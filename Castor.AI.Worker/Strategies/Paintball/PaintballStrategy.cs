using System.Diagnostics;
using Castor.AI.Contracts.Media;
using Castor.AI.Contracts.V1;

namespace Castor.AI.Worker.Strategies.Paintball;

/// <summary>
/// Paintball (Xball 5v5) worker strategy, parity port of Castor-AI <c>castostudio_ai_paintball</c>.
/// Runs zero-dependency fixed-camera foreground analysis on BGRA8 frames and drives multi-cam
/// switching (Breakout Split -> Wide -> Snake/Bunker side cuts).
/// </summary>
public sealed class PaintballStrategy : IDomainStrategy
{
    public const string Domain = "paintball";

    private const uint VideoWidth = 640;
    private const uint VideoHeight = 360;
    private const double VideoFps = 15;

    // Session-scope WorkerStats keys (aligned with PARITY_CSHARP_PYTHON.md).
    public const string RoundElapsedMetric = "round_elapsed_s";
    public const string SnakeIntensityMetric = "snake_intensity";
    public const string BunkerIntensityMetric = "bunker_intensity";
    public const string IsBreakoutMetric = "is_breakout";

    // Camera-scope WorkerStats keys & flags.
    public const string ActivityMetric = "activity";
    public const string DetectMsMetric = "detect_ms";
    public const string BreakoutFlag = "breakout_active";
    public const string SnakeFlag = "snake_action";
    public const string BunkerFlag = "bunker_action";
    public const string FocusFlag = "focus";

    private readonly Dictionary<string, CameraState> _cameras = [];
    private PaintballOptions _options = new();
    private PaintballDirector? _director;
    private double _lastElapsedS;
    private double _lastSnakeIntensity;
    private double _lastBunkerIntensity;
    private long _framesSkipped;
    private long _statsTimestamp = Stopwatch.GetTimestamp();

    public static WorkerCapabilities Describe(string workerId) => new()
    {
        WorkerId = workerId,
        Domain = Domain,
        Version = "0.1.0",
        RequiredInputs = { InputKind.Video },
        OptionalInputs = { InputKind.Payload },
        Transports = { TransportKind.SharedMemory },
        MaxCameras = 3,
        PreferredVideo = new VideoFormat
        {
            Width = VideoWidth,
            Height = VideoHeight,
            PixelFormat = PixelFormat.Bgra8,
            Fps = VideoFps,
        },
        Metrics =
        {
            SessionMetric(RoundElapsedMetric, "Round elapsed", "s", 0, 300),
            SessionMetric(SnakeIntensityMetric, "Snake intensity", "", 0, 1),
            SessionMetric(BunkerIntensityMetric, "Bunker intensity", "", 0, 1),
            SessionMetric(IsBreakoutMetric, "Breakout active", "", 0, 1),
            CameraMetric(ActivityMetric, "Camera activity", "", 0, 1),
            CameraMetric(DetectMsMetric, "Analysis time", "ms", 0, 50),
        },
        CameraFlags =
        {
            Flag(BreakoutFlag, "BREAKOUT", "Breakout split-screen window (0..5s)"),
            Flag(SnakeFlag, "SNAKE", "High activity detected in the Snake corridor"),
            Flag(BunkerFlag, "BUNKER", "High activity detected at center bunkers"),
            Flag(FocusFlag, "FOCUS", "Current camera selected by PaintballDirector"),
        },
    };

    public void Start(SessionStart start, SessionMedia media, Action<string> log)
    {
        _options = PaintballOptions.FromParams(start.Params);
        var roleMap = new Dictionary<PaintballCameraRole, string>();

        for (var i = 0; i < start.Cameras.Count; i++)
        {
            var cam = start.Cameras[i];
            if (!media.Video.TryGetValue(cam.CameraId, out var reader))
            {
                throw new InvalidOperationException($"Paintball needs video on every camera: none for '{cam.CameraId}'");
            }

            if (reader.PixelFormat != PixelFormat.Bgra8)
            {
                throw new InvalidOperationException($"Camera '{cam.CameraId}': {reader.PixelFormat} video, BGRA8 expected");
            }

            var role = ResolveRole(cam, i);
            roleMap[role] = cam.CameraId;
            _cameras[cam.CameraId] = new CameraState(
                cam,
                role,
                reader,
                new FixedFrameAnalyzer(_options.BleachersMaxY, _options.DiffThreshold));
        }

        _director = new PaintballDirector(roleMap, _options);
        log($"Paintball config: {_options}");
        log($"Cameras: {string.Join(", ", _cameras.Values.Select(c => $"{c.Label}({c.Role})={c.Reader.Width}x{c.Reader.Height}"))}");
    }

    public void OnPayload(PayloadEvent payload)
    {
        // Future: manual round reset / buzzer override payloads.
    }

    public void OnAir(CameraOnAir onAir) => _director?.OnAir(onAir.CameraId);

    public SceneDecision? Evaluate(long nowUs)
    {
        if (_director is null)
        {
            return null;
        }

        var fresh = _cameras.Values.Where(c => c.Reader.LatestSeq > c.Seq).ToList();
        if (fresh.Count == 0)
        {
            return null;
        }

        long newestPts = 0;
        var analysed = false;
        foreach (var camera in fresh)
        {
            if (!camera.Reader.TryReadLatest(camera.Seq, camera.Buffer, out var frame))
            {
                continue;
            }

            if (camera.Seq > 0 && frame.Seq > camera.Seq + 1)
            {
                _framesSkipped += (long)(frame.Seq - camera.Seq - 1);
            }

            camera.Seq = frame.Seq;
            camera.PtsUs = frame.PtsUs;

            var started = Stopwatch.GetTimestamp();
            camera.LastActivity = camera.Analyzer.Analyze(camera.Buffer, camera.Reader.Width, camera.Reader.Height, camera.Reader.Stride);
            camera.DetectMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            camera.Analysed++;
            newestPts = Math.Max(newestPts, frame.PtsUs);
            analysed = true;
        }

        if (!analysed)
        {
            return null;
        }

        var elapsedS = nowUs / 1_000_000.0;
        _lastElapsedS = elapsedS;

        var activityByRole = new Dictionary<PaintballCameraRole, double>();
        double snakeIntensity = 0;
        double bunkerIntensity = 0;

        foreach (var cam in _cameras.Values)
        {
            activityByRole[cam.Role] = cam.LastActivity.Activity;
            if (cam.Role == PaintballCameraRole.Wide)
            {
                snakeIntensity = cam.LastActivity.SnakeIntensity;
                bunkerIntensity = cam.LastActivity.BunkerIntensity;
            }
        }

        _lastSnakeIntensity = snakeIntensity;
        _lastBunkerIntensity = bunkerIntensity;

        if (_director.Decide(elapsedS, snakeIntensity, bunkerIntensity, activityByRole) is not { } pick)
        {
            return null;
        }

        var decision = new SceneDecision
        {
            DecisionId = Guid.NewGuid().ToString("N")[..8],
            SourcePtsUs = newestPts,
            CameraId = pick.CameraId,
            SceneId = pick.SceneId,
            Confidence = _options.DefaultConfidence,
            Transition = new Transition { Kind = Transition.Types.Kind.Cut },
            MinHoldMs = _options.MinHoldMs,
            Reason = pick.Reason,
        };

        foreach (var (camId, score) in pick.Scores)
        {
            decision.Scores.Add(new CameraScore { CameraId = camId, Score = (float)score });
        }

        return decision;
    }

    public void FillStats(WorkerStats stats)
    {
        var elapsed = Stopwatch.GetElapsedTime(_statsTimestamp).TotalSeconds;
        _statsTimestamp = Stopwatch.GetTimestamp();

        var isBreakout = _lastElapsedS <= _options.BreakoutDurationS;
        stats.FramesDropped = (ulong)_framesSkipped;
        stats.Metrics[RoundElapsedMetric] = _lastElapsedS;
        stats.Metrics[SnakeIntensityMetric] = _lastSnakeIntensity;
        stats.Metrics[BunkerIntensityMetric] = _lastBunkerIntensity;
        stats.Metrics[IsBreakoutMetric] = isBreakout ? 1.0 : 0.0;

        foreach (var camera in _cameras.Values)
        {
            stats.FramesTorn += (ulong)camera.Reader.FramesTorn;
            stats.FpsPerCamera[camera.Id] = elapsed > 0 ? (float)(camera.Analysed / elapsed) : 0;
            camera.Analysed = 0;

            var cameraStats = new CameraStats();
            cameraStats.Metrics[ActivityMetric] = camera.LastActivity.Activity;
            cameraStats.Metrics[DetectMsMetric] = camera.DetectMs;

            if (isBreakout)
            {
                cameraStats.Flags.Add(BreakoutFlag);
            }
            if (camera.LastActivity.SnakeIntensity >= 0.5)
            {
                cameraStats.Flags.Add(SnakeFlag);
            }
            if (camera.LastActivity.BunkerIntensity >= 0.4)
            {
                cameraStats.Flags.Add(BunkerFlag);
            }
            if (_director?.FocusCameraId == camera.Id)
            {
                cameraStats.Flags.Add(FocusFlag);
            }

            stats.Cameras[camera.Id] = cameraStats;
        }

        if (_director is not null)
        {
            var focus = _director.FocusCameraId is { } id && _cameras.TryGetValue(id, out var cam) ? cam.Label : "-";
            stats.Detail = $"focus={focus} | snake={_lastSnakeIntensity:0.00} bunker={_lastBunkerIntensity:0.00} | {_director.LastReason}";
        }
    }

    public void Dispose()
    {
    }

    private static PaintballCameraRole ResolveRole(CameraDescriptor cam, int index)
    {
        var hint = $"{cam.Role} {cam.Label} {cam.CameraId}".ToLowerInvariant();
        if (hint.Contains("wide") || hint.Contains("large"))
            return PaintballCameraRole.Wide;
        if (hint.Contains("team_a") || hint.Contains("team-a") || hint.Contains("left"))
            return PaintballCameraRole.TeamA;
        if (hint.Contains("team_b") || hint.Contains("team-b") || hint.Contains("right"))
            return PaintballCameraRole.TeamB;

        return index switch
        {
            0 => PaintballCameraRole.Wide,
            1 => PaintballCameraRole.TeamA,
            _ => PaintballCameraRole.TeamB,
        };
    }

    private static MetricDescriptor SessionMetric(string key, string label, string unit, double min, double max) =>
        new() { Key = key, Label = label, Unit = unit, Min = min, Max = max, Scope = MetricDescriptor.Types.Scope.Session };

    private static MetricDescriptor CameraMetric(string key, string label, string unit, double min, double max) =>
        new() { Key = key, Label = label, Unit = unit, Min = min, Max = max, Scope = MetricDescriptor.Types.Scope.Camera };

    private static FlagDescriptor Flag(string key, string label, string description) =>
        new() { Key = key, Label = label, Description = description };

    private sealed class CameraState(
        CameraDescriptor camera,
        PaintballCameraRole role,
        VideoRingReader reader,
        FixedFrameAnalyzer analyzer)
    {
        public string Id { get; } = camera.CameraId;
        public string Label { get; } = camera.Label.Length > 0 ? camera.Label : camera.CameraId;
        public PaintballCameraRole Role { get; } = role;
        public VideoRingReader Reader { get; } = reader;
        public FixedFrameAnalyzer Analyzer { get; } = analyzer;
        public byte[] Buffer { get; } = new byte[reader.FrameSize];
        public ulong Seq { get; set; }
        public long PtsUs { get; set; }
        public FrameActivity LastActivity { get; set; }
        public double DetectMs { get; set; }
        public long Analysed { get; set; }
    }
}
