using Castor.AI.Worker.Strategies;
using Castor.AI.Worker.Strategies.Paintball;
using Xunit;

namespace Castor.AI.Worker.Tests.Paintball;

public sealed class PaintballDirectorTests
{
    private static readonly Dictionary<PaintballCameraRole, string> ThreeCameras = new()
    {
        [PaintballCameraRole.Wide] = "cam-wide",
        [PaintballCameraRole.TeamA] = "cam-team-a",
        [PaintballCameraRole.TeamB] = "cam-team-b",
    };

    [Fact]
    public void StrategyCatalog_RecognizesPaintballDomain()
    {
        Assert.True(StrategyCatalog.IsKnown(PaintballStrategy.Domain));
        var caps = PaintballStrategy.Describe("worker-pb");
        Assert.Equal("paintball", caps.Domain);
        Assert.Contains(caps.Metrics, m => m.Key == PaintballStrategy.SnakeIntensityMetric);
        Assert.Contains(caps.CameraFlags, f => f.Key == PaintballStrategy.SnakeFlag);
    }

    [Fact]
    public void BreakoutUsesSplitScene_ThenTransitionsToWide()
    {
        var director = new PaintballDirector(ThreeCameras, new PaintballOptions { BreakoutDurationS = 5.0, MinHoldS = 2.5 });

        var breakout = director.Decide(1.0, 0.0, 0.0, new Dictionary<PaintballCameraRole, double>());
        Assert.NotNull(breakout);
        Assert.Equal("cam-wide", breakout.Value.CameraId);
        Assert.Equal(PaintballDirector.SplitBreakoutSceneId, breakout.Value.SceneId);

        var postBreakout = director.Decide(5.5, 0.0, 0.0, new Dictionary<PaintballCameraRole, double>());
        Assert.NotNull(postBreakout);
        Assert.Equal("cam-wide", postBreakout.Value.CameraId);
        Assert.Equal(string.Empty, postBreakout.Value.SceneId);
    }

    [Fact]
    public void SnakeActionSwitchesToTeamSide_AndRespectsMinHold()
    {
        var director = new PaintballDirector(ThreeCameras, new PaintballOptions { BreakoutDurationS = 5.0, MinHoldS = 2.5 });
        director.Decide(6.0, 0.0, 0.0, new Dictionary<PaintballCameraRole, double>());

        var snakeA = director.Decide(
            9.0,
            snakeIntensity: 0.85,
            bunkerIntensity: 0.1,
            new Dictionary<PaintballCameraRole, double>
            {
                [PaintballCameraRole.Wide] = 0.5,
                [PaintballCameraRole.TeamA] = 0.9,
                [PaintballCameraRole.TeamB] = 0.2,
            });
        Assert.NotNull(snakeA);
        Assert.Equal("cam-team-a", snakeA.Value.CameraId);

        // Immediate spike on Team B at 9.5s must be suppressed by MinHoldS=2.5s
        var suppressed = director.Decide(
            9.5,
            snakeIntensity: 0.85,
            bunkerIntensity: 0.1,
            new Dictionary<PaintballCameraRole, double>
            {
                [PaintballCameraRole.Wide] = 0.5,
                [PaintballCameraRole.TeamA] = 0.1,
                [PaintballCameraRole.TeamB] = 0.95,
            });
        Assert.Null(suppressed);
    }

    [Fact]
    public void FixedFrameAnalyzer_IgnoresStaticBunkersAndDetectsSnakeMotion()
    {
        const int w = 160;
        const int h = 90;
        var stride = w * 4;
        var bg = new byte[h * stride];
        // Fill green grass + red static bunker
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var idx = y * stride + x * 4;
                bg[idx] = 40;
                bg[idx + 1] = 120;
                bg[idx + 2] = 40;
                bg[idx + 3] = 255;
            }
        }

        var analyzer = new FixedFrameAnalyzer(bleachersMaxY: 0.10, diffThreshold: 35);
        analyzer.Analyze(bg, w, h, stride);

        // Identical frame with static bunker -> 0 activity
        var idle = analyzer.Analyze(bg, w, h, stride);
        Assert.Equal(0.0, idle.Activity);
        Assert.Equal(0.0, idle.SnakeIntensity);

        // Draw a dark player crawling inside the Snake corridor (y >= 0.68 * 90 = 61)
        var frameWithSnakePlayer = (byte[])bg.Clone();
        for (var y = 66; y < 84; y++)
        {
            for (var x = 50; x < 90; x++)
            {
                var idx = y * stride + x * 4;
                frameWithSnakePlayer[idx] = 15;
                frameWithSnakePlayer[idx + 1] = 15;
                frameWithSnakePlayer[idx + 2] = 20;
            }
        }

        var active = analyzer.Analyze(frameWithSnakePlayer, w, h, stride);
        Assert.True(active.Activity > 0.2);
        Assert.True(active.SnakeIntensity > 0.4);
    }
}
