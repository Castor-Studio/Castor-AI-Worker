namespace Castor.AI.Worker.Strategies.Paintball;

public enum PaintballCameraRole
{
    Wide,
    TeamA,
    TeamB,
}

public readonly record struct PaintballDecision(
    string CameraId,
    string SceneId,
    string Reason,
    IReadOnlyDictionary<string, double> Scores);

/// <summary>
/// C# parity port of Python <c>PaintballDirectorStateMachine</c>:
/// Breakout split-screen (0..5s) -> wide overview -> dynamic Team A / Team B cuts
/// weighted by Snake &gt; Bunker intensity with min-hold anti-ping-pong.
/// </summary>
public sealed class PaintballDirector(
    IReadOnlyDictionary<PaintballCameraRole, string> roleCameras,
    PaintballOptions options)
{
    public const string SplitBreakoutSceneId = "split_breakout";

    private string? _currentCameraId;
    private string _currentSceneId = string.Empty;
    private double _lastSwitchS = -1e9;

    public string? FocusCameraId => _currentCameraId;
    public string LastReason { get; private set; } = "Waiting for frames";

    public void OnAir(string cameraId) => _currentCameraId = cameraId;

    public PaintballDecision? Decide(
        double elapsedS,
        double snakeIntensity,
        double bunkerIntensity,
        IReadOnlyDictionary<PaintballCameraRole, double> activity)
    {
        if (roleCameras.Count == 0)
        {
            return null;
        }

        var wideId = roleCameras.TryGetValue(PaintballCameraRole.Wide, out var wId)
            ? wId
            : roleCameras.Values.First();

        // 1. Breakout (0..breakoutDurationS): request split_breakout scene if side cams exist.
        if (elapsedS <= options.BreakoutDurationS)
        {
            var hasBothSides = roleCameras.ContainsKey(PaintballCameraRole.TeamA) &&
                               roleCameras.ContainsKey(PaintballCameraRole.TeamB);
            var sceneId = hasBothSides ? SplitBreakoutSceneId : string.Empty;
            var reason = hasBothSides
                ? "Breakout: split view of both teams leaving bases"
                : "Breakout: wide overview";

            if (_currentCameraId == wideId && _currentSceneId == sceneId)
            {
                return null;
            }

            _currentCameraId = wideId;
            _currentSceneId = sceneId;
            _lastSwitchS = elapsedS;
            LastReason = reason;
            return new PaintballDecision(wideId, sceneId, reason, new Dictionary<string, double> { [wideId] = 1.0 });
        }

        // 2. Score cameras with Snake > Bunker priority.
        var zoneBoost = snakeIntensity * options.SnakeWeight + bunkerIntensity * options.BunkerWeight;
        var actWide = activity.GetValueOrDefault(PaintballCameraRole.Wide, 0.5);
        var actA = activity.GetValueOrDefault(PaintballCameraRole.TeamA, 0.0);
        var actB = activity.GetValueOrDefault(PaintballCameraRole.TeamB, 0.0);

        var scoreWide = Math.Max(0.45, actWide);
        var scoreA = roleCameras.ContainsKey(PaintballCameraRole.TeamA) ? actA * (1.0 + 0.5 * zoneBoost) : 0.0;
        var scoreB = roleCameras.ContainsKey(PaintballCameraRole.TeamB) ? actB * (1.0 + 0.5 * zoneBoost) : 0.0;

        var scores = new Dictionary<string, double> { [wideId] = Math.Round(scoreWide, 3) };
        if (roleCameras.TryGetValue(PaintballCameraRole.TeamA, out var camA))
        {
            scores[camA] = Math.Round(scoreA, 3);
        }
        if (roleCameras.TryGetValue(PaintballCameraRole.TeamB, out var camB))
        {
            scores[camB] = Math.Round(scoreB, 3);
        }

        string targetId;
        string targetReason;
        if (roleCameras.TryGetValue(PaintballCameraRole.TeamA, out var idA) &&
            scoreA > scoreB + options.SideSwitchMargin &&
            scoreA > scoreWide)
        {
            targetId = idA;
            targetReason = "Snake/Bunker action on Team A side";
        }
        else if (roleCameras.TryGetValue(PaintballCameraRole.TeamB, out var idB) &&
                 scoreB > scoreA + options.SideSwitchMargin &&
                 scoreB > scoreWide)
        {
            targetId = idB;
            targetReason = "Snake/Bunker action on Team B side";
        }
        else
        {
            targetId = wideId;
            targetReason = (elapsedS - options.BreakoutDurationS) < 3.0
                ? "Post-breakout wide overview"
                : "Balanced field action: wide overview";
        }

        // 3. Anti-ping-pong min-hold governor (allow immediate exit from split_breakout).
        var leavingSplit = _currentSceneId == SplitBreakoutSceneId;
        if (!leavingSplit &&
            _currentCameraId is not null &&
            targetId != _currentCameraId &&
            (elapsedS - _lastSwitchS) < options.MinHoldS)
        {
            return null;
        }

        if (!leavingSplit && targetId == _currentCameraId)
        {
            return null;
        }

        _currentCameraId = targetId;
        _currentSceneId = string.Empty;
        _lastSwitchS = elapsedS;
        LastReason = targetReason;
        return new PaintballDecision(targetId, string.Empty, targetReason, scores);
    }
}
