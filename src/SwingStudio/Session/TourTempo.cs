using System.Globalization;

namespace SwingStudio.Session;

public sealed record TourTempoPreset(string Key, int BackFrames, int DownFrames, double TargetRatio)
{
    private const double MsPer30FpsFrame = 1000d / 30d;

    public double BackMs => BackFrames * MsPer30FpsFrame;

    public double DownMs => DownFrames * MsPer30FpsFrame;

    public double TotalMs => BackMs + DownMs;

    public string DisplayLabel => $"{Key} ({TargetRatio:0}:1)";

    public override string ToString() => DisplayLabel;
}

public sealed record TourTempoMeasurement(double StartMs, double TopMs, double ImpactMs)
{
    public double BackswingMs => TopMs - StartMs;

    public double DownswingMs => ImpactMs - TopMs;

    public double BackFrames30 => BackswingMs * 30d / 1000d;

    public double DownFrames30 => DownswingMs * 30d / 1000d;

    public double Ratio => DownswingMs > 0 ? BackswingMs / DownswingMs : 0;

    public string ShortSummary => string.Create(
        CultureInfo.InvariantCulture,
        $"{BackFrames30:0.0} / {DownFrames30:0.0}  •  {Ratio:0.0}:1");

    public string RatioOnly => string.Create(CultureInfo.InvariantCulture, $"{Ratio:0.0}:1");

    public string MillisecondDetail => string.Create(
        CultureInfo.InvariantCulture,
        $"{BackswingMs:0} / {DownswingMs:0} ms");
}

public static class TourTempo
{
    public static IReadOnlyList<TourTempoPreset> Presets { get; } =
    [
        new("18/6", 18, 6, 3),
        new("21/7", 21, 7, 3),
        new("24/8", 24, 8, 3),
        new("27/9", 27, 9, 3),
        new("30/10", 30, 10, 3),
        new("14/7", 14, 7, 2),
        new("16/8", 16, 8, 2),
        new("18/9", 18, 9, 2),
        new("20/10", 20, 10, 2),
        new("22/11", 22, 11, 2),
        new("24/12", 24, 12, 2)
    ];

    public static TourTempoPreset DefaultPreset => Presets[2]; // 24/8 (3:1)

    public static TourTempoPreset Find(string? key) =>
        Presets.FirstOrDefault(preset => string.Equals(preset.Key, key, StringComparison.OrdinalIgnoreCase))
        ?? DefaultPreset;

    public static TourTempoMeasurement? Measure(double? startMs, double? topMs, double? impactMs)
    {
        if (startMs is not double start || topMs is not double top || impactMs is not double impact)
        {
            return null;
        }

        if (top <= start + 1 || impact <= top + 1)
        {
            return null;
        }

        return new TourTempoMeasurement(start, top, impact);
    }

    public static (double StartMs, double TopMs, double ImpactMs) ProjectBackwards(double impactMs, TourTempoPreset preset)
    {
        var topMs = impactMs - preset.DownMs;
        var startMs = topMs - preset.BackMs;
        return (startMs, topMs, impactMs);
    }

    public static double IdealStartMs(double topMs, double impactMs, TourTempoPreset preset)
    {
        var downswingMs = Math.Max(30, impactMs - topMs);
        return topMs - downswingMs * preset.TargetRatio;
    }
}
