using NockMon.Core.Gpu;
using NockMon.Core.Metrics;

namespace NockMon.Core.Layout;

public static class LayoutPatterns
{
    // All pages, shown or not: hidden tabs keep their history complete.

    /// <summary>Process name patterns used by a layout's charts, values and value lists (to be sampled at the fast rate).</summary>
    public static IEnumerable<string> Watched(LayoutDocument layout) => Watched(Series(layout));

    /// <summary>Process name patterns of <paramref name="series"/> (alerts too: their processes need a history).</summary>
    public static IEnumerable<string> Watched(IEnumerable<SeriesRef> series) => series
        .OfType<ProcessSeries>()
        .Select(s => s.Pattern)
        .Distinct(StringComparer.Ordinal);

    /// <summary>
    /// GPU engines a layout needs polled (each ~0.3 ms per sample): engine series, utilization of adapters without NVML
    /// (busiest engine: all of them), and GPU engine widgets.
    /// </summary>
    public static IEnumerable<(string Adapter, string Pattern)> GpuEngines(LayoutDocument layout, IReadOnlyList<GpuAdapterInfo> adapters)
    {
        var result = GpuEngines(Series(layout), adapters);
        foreach (var widget in StackWidgetConfig.Leaves(layout.AllWidgets).OfType<GpuEnginesWidgetConfig>())
        {
            var adapter = widget.Adapter ?? adapters.FirstOrDefault()?.Name;
            if (adapter is not null)
                result.Add((adapter, widget.EnginePattern));
        }
        return result;
    }

    /// <summary>GPU engines <paramref name="all"/> need polled.</summary>
    public static HashSet<(string Adapter, string Pattern)> GpuEngines(IEnumerable<SeriesRef> all, IReadOnlyList<GpuAdapterInfo> adapters)
    {
        var result = new HashSet<(string, string)>();
        foreach (var series in all.OfType<GpuSeries>())
        {
            if (series.Metric == GpuMetric.Engine)
                result.Add((series.Adapter, series.Engine ?? "*"));
            else if (series.Metric == GpuMetric.Utilization && adapters.FirstOrDefault(a => a.Name == series.Adapter) is { HasNvml: false })
                result.Add((series.Adapter, "*"));
        }
        return result;
    }

    /// <summary>
    /// Folders a layout needs scanned: folder widgets (their interval and change watching) and folder series of charts,
    /// values and value lists (every <see cref="FolderWidgetConfig.DefaultScanSeconds"/>, no watching). The scanner merges
    /// requests for the same scope.
    /// </summary>
    public static IEnumerable<Folders.FolderRequest> Folders(LayoutDocument layout)
    {
        foreach (var widget in StackWidgetConfig.Leaves(layout.AllWidgets).OfType<FolderWidgetConfig>())
            yield return new(widget.Scope, TimeSpan.FromSeconds(widget.ScanSeconds), widget.WatchChanges);
        foreach (var request in Folders(Series(layout)))
            yield return request;
    }

    /// <summary>Folders <paramref name="series"/> need scanned (every <see cref="FolderWidgetConfig.DefaultScanSeconds"/>).</summary>
    public static IEnumerable<Folders.FolderRequest> Folders(IEnumerable<SeriesRef> series) => series
        .OfType<FolderSeries>()
        .Select(s => new Folders.FolderRequest(s.Scope, TimeSpan.FromSeconds(FolderWidgetConfig.DefaultScanSeconds), false));

    private static IEnumerable<SeriesRef> Series(LayoutDocument layout) => StackWidgetConfig.Leaves(layout.AllWidgets).SelectMany(w => w switch
    {
        ChartWidgetConfig c => c.Series.Select(s => s.Source),
        ValueWidgetConfig v => [v.Source],
        ValueListWidgetConfig l => l.Items,
        _ => [],
    });
}
