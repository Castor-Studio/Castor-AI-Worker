using System.Globalization;

namespace Castor.AI.Worker.Strategies.Paintball;

public sealed record PaintballOptions
{
    public double BreakoutDurationS { get; init; } = 5.0;
    public double MinHoldS { get; init; } = 2.5;
    public double SideSwitchMargin { get; init; } = 0.20;
    public double SnakeWeight { get; init; } = 1.5;
    public double BunkerWeight { get; init; } = 1.1;
    public double BleachersMaxY { get; init; } = 0.095;
    public int DiffThreshold { get; init; } = 42;
    public float DefaultConfidence { get; init; } = 0.92f;

    public uint MinHoldMs => (uint)Math.Max(0, Math.Round(MinHoldS * 1000.0));

    public static PaintballOptions FromParams(IDictionary<string, string> parameters)
    {
        double ReadDouble(string key, double fallback) =>
            parameters.TryGetValue(key, out var raw) &&
            double.TryParse(raw, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : fallback;

        int ReadInt(string key, int fallback) =>
            parameters.TryGetValue(key, out var raw) &&
            int.TryParse(raw, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : fallback;

        return new PaintballOptions
        {
            BreakoutDurationS = ReadDouble("breakout_duration_s", 5.0),
            MinHoldS = ReadDouble("min_hold_s", 2.5),
            SideSwitchMargin = ReadDouble("side_switch_margin", 0.20),
            SnakeWeight = ReadDouble("snake_weight", 1.5),
            BunkerWeight = ReadDouble("bunker_weight", 1.1),
            BleachersMaxY = ReadDouble("bleachers_max_y", 0.095),
            DiffThreshold = ReadInt("diff_threshold", 42),
            DefaultConfidence = (float)ReadDouble("default_confidence", 0.92),
        };
    }

    public override string ToString() =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"breakout={BreakoutDurationS:0.0}s minHold={MinHoldS:0.0}s bleachersY={BleachersMaxY:0.000} diff={DiffThreshold}");
}
