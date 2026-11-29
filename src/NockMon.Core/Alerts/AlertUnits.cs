using NockMon.Core.Metrics;

namespace NockMon.Core.Alerts;

/// <summary>A unit a threshold can be entered in: the base value is the entered one times <see cref="Factor"/>.</summary>
public readonly record struct ThresholdUnit(string Label, double Factor);

/// <summary>The units offered to enter a threshold, the most natural first, as the widgets display the metric.</summary>
public static class AlertUnits
{
    private const double KiB = 1024, MiB = KiB * 1024, GiB = MiB * 1024, TiB = GiB * 1024;

    public static IReadOnlyList<ThresholdUnit> For(MetricUnit unit, CpuScale scale, int logicalProcessors) => unit switch
    {
        MetricUnit.Bytes => [new("GiB", GiB), new("MiB", MiB), new("TiB", TiB)],
        MetricUnit.BytesPerSecond => [new("MiB/s", MiB), new("KiB/s", KiB), new("GiB/s", GiB)],
        MetricUnit.Cpu => scale == CpuScale.Machine
            ? [new("% of total", Math.Max(1, logicalProcessors) / 100.0), new("logical CPUs", 1)]
            : [new("logical CPUs", 1), new("% of total", Math.Max(1, logicalProcessors) / 100.0)],
        MetricUnit.Percent => [new("%", 1)],
        MetricUnit.Celsius => [new("°C", 1)],
        MetricUnit.Milliseconds => [new("ms", 1)],
        MetricUnit.Megahertz => [new("MHz", 1)],
        MetricUnit.Watts => [new("W", 1)],
        MetricUnit.Volts => [new("V", 1)],
        MetricUnit.Amperes => [new("A", 1)],
        MetricUnit.Rpm => [new("RPM", 1)],
        MetricUnit.PerSecond => [new("/s", 1)],
        _ => [new("", 1)],
    };

    /// <summary>The unit the value reads best in (largest factor not above it), for showing a stored threshold.</summary>
    public static ThresholdUnit Best(IReadOnlyList<ThresholdUnit> units, double value)
    {
        if (units.Count == 1 || value == 0)
            return units[0];
        var fitting = units.Where(u => Math.Abs(value) >= u.Factor).OrderByDescending(u => u.Factor).FirstOrDefault();
        return fitting.Label is null ? units.OrderBy(u => u.Factor).First() : fitting;
    }
}
