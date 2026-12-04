namespace Castor.AI.Worker.Strategies.Paintball;

public readonly record struct FrameActivity(
    double Activity,
    double SnakeIntensity,
    double BunkerIntensity,
    double ForegroundRatio);

/// <summary>
/// Zero-dependency BGRA8 fixed-camera foreground analyzer.
/// Uses an adaptive background model so static inflatable bunkers produce zero
/// foreground signal while moving/crawling players register in Snake &amp; Bunker zones.
/// </summary>
public sealed class FixedFrameAnalyzer(double bleachersMaxY = 0.095, int diffThreshold = 42)
{
    private byte[]? _background;
    private int _frameCount;

    public FrameActivity Analyze(ReadOnlySpan<byte> bgra, int width, int height, int stride)
    {
        var needed = width * height * 3;
        if (_background is null || _background.Length != needed)
        {
            _background = new byte[needed];
            CopyRgb(bgra, _background, width, height, stride);
            _frameCount = 1;
            return new FrameActivity(0, 0, 0, 0);
        }

        _frameCount++;
        var topCut = Math.Clamp((int)(bleachersMaxY * height), 0, height);
        var snakeStartY = (int)(0.68 * height);
        var bunkerMinY = (int)(0.30 * height);
        var bunkerMinX = (int)(0.35 * width);
        var bunkerMaxX = (int)(0.65 * width);

        long totalPixels = 0;
        long fgPixels = 0;
        long snakeTotal = 0;
        long snakeFg = 0;
        long bunkerTotal = 0;
        long bunkerFg = 0;

        // Sample every 2nd pixel in X and Y for <1ms latency on 640x360 BGRA8.
        var adaptBg = _frameCount <= 30 || _frameCount % 5 == 0;
        for (var y = topCut; y < height; y += 2)
        {
            var rowOffset = y * stride;
            var bgRowOffset = y * width * 3;
            var inSnake = y >= snakeStartY;
            var inBunkerY = y >= bunkerMinY && y < snakeStartY;

            for (var x = 0; x < width; x += 2)
            {
                var px = rowOffset + x * 4;
                var bgIdx = bgRowOffset + x * 3;
                if (px + 2 >= bgra.Length || bgIdx + 2 >= _background.Length)
                {
                    continue;
                }

                var b = bgra[px];
                var g = bgra[px + 1];
                var r = bgra[px + 2];

                var db = Math.Abs(b - _background[bgIdx]);
                var dg = Math.Abs(g - _background[bgIdx + 1]);
                var dr = Math.Abs(r - _background[bgIdx + 2]);
                var maxDiff = Math.Max(dr, Math.Max(dg, db));

                totalPixels++;
                var isFg = maxDiff > diffThreshold;
                if (isFg)
                {
                    fgPixels++;
                }

                if (inSnake)
                {
                    snakeTotal++;
                    if (isFg) snakeFg++;
                }
                else if (inBunkerY && x >= bunkerMinX && x <= bunkerMaxX)
                {
                    bunkerTotal++;
                    if (isFg) bunkerFg++;
                }

                if (adaptBg && !isFg)
                {
                    // Slow drift adaptation to handle sunlight changes without absorbing players.
                    _background[bgIdx] = (byte)((_background[bgIdx] * 15 + b) >> 4);
                    _background[bgIdx + 1] = (byte)((_background[bgIdx + 1] * 15 + g) >> 4);
                    _background[bgIdx + 2] = (byte)((_background[bgIdx + 2] * 15 + r) >> 4);
                }
            }
        }

        var fgRatio = totalPixels > 0 ? (double)fgPixels / totalPixels : 0.0;
        var snakeRatio = snakeTotal > 0 ? (double)snakeFg / snakeTotal : 0.0;
        var bunkerRatio = bunkerTotal > 0 ? (double)bunkerFg / bunkerTotal : 0.0;

        // Scale sparse foreground ratios (players occupy ~1-6% of wide field) into [0..1].
        var activity = Math.Clamp(fgRatio * 18.0, 0.0, 1.0);
        var snakeIntensity = Math.Clamp(snakeRatio * 22.0, 0.0, 1.0);
        var bunkerIntensity = Math.Clamp(bunkerRatio * 20.0, 0.0, 1.0);

        return new FrameActivity(activity, snakeIntensity, bunkerIntensity, fgRatio);
    }

    private static void CopyRgb(ReadOnlySpan<byte> bgra, byte[] dst, int width, int height, int stride)
    {
        for (var y = 0; y < height; y++)
        {
            var rowOffset = y * stride;
            var dstRow = y * width * 3;
            for (var x = 0; x < width; x++)
            {
                var px = rowOffset + x * 4;
                var d = dstRow + x * 3;
                if (px + 2 >= bgra.Length || d + 2 >= dst.Length)
                {
                    break;
                }
                dst[d] = bgra[px];
                dst[d + 1] = bgra[px + 1];
                dst[d + 2] = bgra[px + 2];
            }
        }
    }
}
