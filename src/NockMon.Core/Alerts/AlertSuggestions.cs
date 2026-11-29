using NockMon.Core.Metrics;
using NockMon.Core.Sampling;

namespace NockMon.Core.Alerts;

/// <summary>
/// A starting point for an alert on a series (the "Create alert…" shortcuts): space and memory as a percentage of their
/// total, below 10 % free; anything else above its current value, rounded up.
/// </summary>
public static class AlertSuggestions
{
    public static AlertRule For(SeriesRef series, double latest)
    {
        var rule = new AlertRule { Source = series, ForSeconds = AlertRule.DefaultHoldSeconds(series) };
        switch (series)
        {
            case PluginSeries p when IsVolumes(p) && Drive(p.Metric) is { } drive:
                rule.Source = Volume(DriveSpaceSource.FreeId(drive));
                rule.Reference = Volume(DriveSpaceSource.TotalId(drive));
                rule.Condition = AlertCondition.Below;
                rule.Threshold = 10;
                rule.Name = $"{drive} low on space";
                break;
            case SystemSeries { Metric: SystemMetric.PhysicalAvailable or SystemMetric.PhysicalUsed or SystemMetric.MemoryFree }:
                rule.Source = new SystemSeries(SystemMetric.PhysicalAvailable);
                rule.Reference = new SystemSeries(SystemMetric.PhysicalTotal);
                rule.Condition = AlertCondition.Below;
                rule.Threshold = 10;
                rule.Name = "Low physical memory";
                break;
            case SystemSeries { Metric: SystemMetric.CommitTotal or SystemMetric.CommitLimit }:
                rule.Source = new SystemSeries(SystemMetric.CommitTotal);
                rule.Reference = new SystemSeries(SystemMetric.CommitLimit);
                rule.Condition = AlertCondition.Above;
                rule.Threshold = 90;
                rule.Name = "Commit charge near its limit";
                break;
            default:
                rule.Condition = AlertCondition.Above;
                rule.Threshold = double.IsFinite(latest) && latest > 0 ? RoundUp(latest) : 0;
                break;
        }
        return rule;

        static PluginSeries Volume(string metric) => new(DriveSpaceSource.PluginId, DriveSpaceSource.SourceId, metric);
    }

    private static bool IsVolumes(PluginSeries p) =>
        string.Equals(p.Plugin, DriveSpaceSource.PluginId, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(p.Source, DriveSpaceSource.SourceId, StringComparison.OrdinalIgnoreCase);

    /// <summary>"C:/free" → "C:".</summary>
    private static string? Drive(string metric) => metric.IndexOf('/') is > 0 and var slash ? DriveSpaceSource.NormalizeDrive(metric[..slash]) : null;

    /// <summary>Up to two significant digits: 37.2 → 38, 0.43 → 0.43, 12 345 → 13 000.</summary>
    internal static double RoundUp(double value)
    {
        var magnitude = Math.Pow(10, Math.Floor(Math.Log10(value)) - 1);
        return Math.Ceiling(value / magnitude - 1e-9) * magnitude;
    }
}
