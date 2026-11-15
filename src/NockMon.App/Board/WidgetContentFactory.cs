using Microsoft.UI.Xaml;
using NockMon.Core.Layout;
using NockMon.Monitoring;
using NockMon.Widgets;

namespace NockMon.Board;

public static class WidgetContentFactory
{
    public static UIElement Create(WidgetConfig config, MonitorService monitor) => config switch
    {
        ProcessTableWidgetConfig table => new ProcessTableWidget(table, monitor),
        ChartWidgetConfig chart => new ChartWidget(chart, monitor),
        ValueWidgetConfig value => new ValueWidget(value, monitor),
        CpuGridWidgetConfig grid => new CpuGridWidget(grid, monitor),
        PoolTagTableWidgetConfig pool => new PoolTagTableWidget(pool, monitor),
        ValueListWidgetConfig list => new ValueListWidget(list, monitor),
        DriverTableWidgetConfig drivers => new DriverTableWidget(drivers, monitor),
        ProcessEventsWidgetConfig events => new ProcessEventsWidget(events, monitor),
        ObjectTypesWidgetConfig objects => new ObjectTypesWidget(objects, monitor),
        GpuEnginesWidgetConfig engines => new GpuEnginesWidget(engines, monitor),
        FolderWidgetConfig folder => new FolderWidget(folder, monitor),
        DriveSpaceWidgetConfig drive => new DriveSpaceWidget(drive, monitor),
        StackWidgetConfig stack => new StackWidget(stack, item => Create(item, monitor)),
        PluginWidgetConfig plugin => new Plugins.PluginWidgetView(plugin),
        _ => throw new ArgumentException($"Unknown widget {config.GetType().Name}.", nameof(config)),
    };
}
