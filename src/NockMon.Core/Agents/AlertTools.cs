using System.ComponentModel;
using System.Reflection;
using ModelContextProtocol.Server;
using NockMon.Core.Alerts;
using NockMon.Core.Metrics;
using NockMon.Core.Sampling;

namespace NockMon.Core.Agents;

/// <summary>The app's alerts, as the agent tools see them. UI thread.</summary>
public interface IAlertHost
{
    /// <summary>A copy of the alerts.</summary>
    AlertBook Book { get; }

    IReadOnlyList<AlertStatus> Status();

    IReadOnlyList<AlertLogEntry> Log { get; }

    /// <summary>Agents may change alerts (the same switch as layout changes).</summary>
    bool AllowChanges { get; }

    /// <summary>Saves the alerts changed by <paramref name="client"/>, shown to the user with an undo; null when done, else why not.</summary>
    string? Save(AlertBook book, string client, string change);
}

public sealed record AlertSeriesInfo(string Metric, string? Target, string Name);

public sealed record AlertInfo(
    Guid Id, string Name, bool Enabled, AlertSeriesInfo Metric, AlertSeriesInfo? PercentOf, string Condition, double Threshold,
    string Unit, int ForSeconds, double? Hysteresis, int RepeatMinutes, bool NotifyResolved, string Severity, IReadOnlyList<string> Channels,
    string State, double? Value, string? Since, string Mode, int? WindowMinutes, int? HorizonMinutes);

public sealed record AlertEventInfo(string Time, string Name, string Kind, string Severity, string Message);

public sealed record AlertChange(string Message, AlertInfo? Alert);

/// <summary>
/// The MCP tools for alerts: conditions on a metric the user is notified of. Changes apply at once (the user sees them in
/// NockMon, with an undo) and need the user's permission for agent changes.
/// </summary>
public sealed class AlertTools(SamplingEngine engine, IAlertHost host, IUiDispatcher ui)
{
    public const string Instructions = """
        Alerts: conditions on any metric NockMon samples, checked after each sample, for the whole machine. The value is the
        metric's latest sample, or that sample as a percentage of another metric (percentOf: "less than 10 % free on C:" is
        the volume's free space as a percentage of its capacity). Thresholds are in the metric's agent unit (MB, logical
        CPUs, °C…), or in % with percentOf. mode "Average" compares the average over windowMinutes (sustained load, not
        spikes); mode "Projected" where the trend of windowMinutes puts the value horizonMinutes ahead ("C: full within 3
        hours": free space, Below, threshold 0, mode Projected, horizonMinutes 180). A windowed alert has no value until the
        history covers 80 % of its window (about an hour of history by default). A process metric is the sum over the
        matching processes: 0 when none runs. Delivered in NockMon, as a Windows notification and/or a sound. list_alerts shows
        them with their state; get_alert_events what fired.
        """;

    private static readonly string[] AllChannels = Enum.GetNames<AlertChannel>();

    public IEnumerable<McpServerTool> CreateTools() => typeof(AlertTools)
        .GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
        .Where(m => m.GetCustomAttribute<McpServerToolAttribute>() is not null)
        .Select(m => McpServerTool.Create(m, this, new McpServerToolCreateOptions { SerializerOptions = AgentJson.Options }));

    [McpServerTool(Name = "list_alerts", Title = "Alerts", ReadOnly = true, OpenWorld = false)]
    [Description("Every alert with its condition and delivery, its state now (Normal, Pending: condition true but not held long enough yet, " +
                 "Firing) and its latest value.")]
    public Task<IReadOnlyList<AlertInfo>> ListAlerts() => ui.InvokeAsync(() =>
    {
        var status = host.Status().ToDictionary(s => s.Id);
        return (IReadOnlyList<AlertInfo>)host.Book.Alerts.Select(a => Info(a, status.GetValueOrDefault(a.Id))).ToList();
    });

    [McpServerTool(Name = "get_alert_events", Title = "Alert events", ReadOnly = true, OpenWorld = false)]
    [Description("The alerts delivered, newest first (fired, repeated, resolved), with their message.")]
    public Task<IReadOnlyList<AlertEventInfo>> GetAlertEvents([Description("How many, newest first (1-200).")] int count = 50) =>
        ui.InvokeAsync(() => (IReadOnlyList<AlertEventInfo>)host.Log.Take(Math.Clamp(count, 1, 200))
            .Select(e => new AlertEventInfo(AgentUnits.DateTime(e.Time), e.Name, e.Kind.ToString(), e.Severity.ToString(), e.Message))
            .ToList());

    [McpServerTool(Name = "add_alert", Title = "Add an alert", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("Adds an alert, enabled at once. Example, less than 10 % free on C: metric \"plugin.NockMon/volumes/C:/free\", " +
                 "percentOf \"plugin.NockMon/volumes/C:/total\", condition \"Below\", threshold 10. list_metrics gives the metric ids.")]
    public Task<AlertChange> AddAlert(
        McpServer server,
        [Description("Metric id (list_metrics), e.g. \"system.PhysicalAvailable\".")] string metric,
        [Description("\"Above\" or \"Below\".")] string condition,
        [Description("Threshold in the metric's agent unit (MB, logical CPUs, °C…), or in % (0-100) with percentOf.")] double threshold,
        [Description("Short name shown in notifications; omit for the metric's name.")] string? name = null,
        [Description("The metric's target when it takes one (process name pattern, core index, GPU adapter, object type, folder).")] string? target = null,
        [Description("Metric id the value is a percentage of, e.g. \"system.PhysicalTotal\" for physical memory.")] string? percentOf = null,
        [Description("percentOf's target, when it takes one.")] string? percentOfTarget = null,
        [Description("Seconds the condition must hold before firing; omit for the default (0 for disk space, drive temperatures and folders, 10 otherwise).")] int? forSeconds = null,
        [Description("How far back past the threshold the value must come to clear (threshold's unit); omit for 5 % of the threshold.")] double? hysteresis = null,
        [Description("Notify again every N minutes while firing; 0 = once.")] int repeatMinutes = 0,
        [Description("Also notify when the value is back to normal.")] bool notifyResolved = false,
        [Description("\"Info\", \"Warning\" or \"Critical\".")] string severity = "Warning",
        [Description("Any of \"InApp\", \"Windows\" (notification), \"Sound\"; omit for InApp and Windows.")] string[]? channels = null,
        [Description("\"Latest\" (default), \"Average\" over windowMinutes, or \"Projected\": the trend of windowMinutes read horizonMinutes ahead.")] string mode = "Latest",
        [Description("Average or trend window in minutes; omit for 5 (Average) or 30 (Projected).")] int? windowMinutes = null,
        [Description("Projected: minutes ahead; omit for 60.")] int? horizonMinutes = null) =>
        ui.InvokeAsync(() =>
        {
            var rule = Build(new AlertRule(), metric, target, percentOf, percentOfTarget, condition, threshold, name, forSeconds, hysteresis,
                repeatMinutes, notifyResolved, severity, channels, mode, windowMinutes, horizonMinutes);
            return Change(server, book => book.Alerts.Add(rule), rule.Id, $"added the alert '{Title(rule)}'");
        });

    [McpServerTool(Name = "update_alert", Title = "Change an alert", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Replaces an alert's settings (same parameters as add_alert, all given again), and enables or disables it.")]
    public Task<AlertChange> UpdateAlert(
        McpServer server,
        [Description("Alert id (list_alerts).")] Guid id,
        [Description("Metric id (list_metrics).")] string metric,
        [Description("\"Above\" or \"Below\".")] string condition,
        [Description("Threshold in the metric's agent unit, or in % with percentOf.")] double threshold,
        [Description("Enabled or not.")] bool enabled = true,
        string? name = null, string? target = null, string? percentOf = null, string? percentOfTarget = null, int? forSeconds = null,
        double? hysteresis = null, int repeatMinutes = 0, bool notifyResolved = false, string severity = "Warning", string[]? channels = null,
        string mode = "Latest", int? windowMinutes = null, int? horizonMinutes = null) =>
        ui.InvokeAsync(() =>
        {
            var existing = host.Book.Alerts.FirstOrDefault(a => a.Id == id) ?? throw new AgentException($"No alert {id} (list_alerts).");
            var rule = Build(new AlertRule { Id = id }, metric, target, percentOf, percentOfTarget, condition, threshold, name, forSeconds,
                hysteresis, repeatMinutes, notifyResolved, severity, channels, mode, windowMinutes, horizonMinutes);
            rule.Enabled = enabled;
            return Change(server, book => book.Alerts[book.Alerts.FindIndex(a => a.Id == id)] = rule, id, $"changed the alert '{Title(existing)}'");
        });

    [McpServerTool(Name = "remove_alert", Title = "Remove an alert", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
    [Description("Deletes an alert.")]
    public Task<AlertChange> RemoveAlert(McpServer server, [Description("Alert id (list_alerts).")] Guid id) => ui.InvokeAsync(() =>
    {
        var existing = host.Book.Alerts.FirstOrDefault(a => a.Id == id) ?? throw new AgentException($"No alert {id} (list_alerts).");
        return Change(server, book => book.Alerts.RemoveAll(a => a.Id == id), null, $"removed the alert '{Title(existing)}'");
    });

    private AlertChange Change(McpServer server, Action<AlertBook> change, Guid? id, string what)
    {
        if (!host.AllowChanges)
            throw new AgentException("The user has not allowed agents to make changes (NockMon, AI agents button: allow changes).");
        var book = host.Book;
        change(book);
        var client = AgentPipeServer.DisplayName(server);
        if (host.Save(book, client, what) is { } error)
            throw new AgentException(error);
        var saved = id is { } i ? host.Book.Alerts.FirstOrDefault(a => a.Id == i) : null;
        return new AlertChange($"Done: {what}. The user sees it in NockMon (Alerts) and can undo it.",
            saved is null ? null : Info(saved, host.Status().FirstOrDefault(s => s.Id == saved.Id)));
    }

    private AlertRule Build(AlertRule rule, string metric, string? target, string? percentOf, string? percentOfTarget, string condition,
        double threshold, string? name, int? forSeconds, double? hysteresis, int repeatMinutes, bool notifyResolved, string severity,
        string[]? channels, string mode, int? windowMinutes, int? horizonMinutes)
    {
        var adapters = engine.GpuAdapters.Select(a => a.Name).ToList();
        rule.Source = MetricIds.ToSeries(metric, target, adapters, engine.LogicalProcessorCount, engine.Folders.Scopes);
        rule.Reference = string.IsNullOrWhiteSpace(percentOf)
            ? null
            : MetricIds.ToSeries(percentOf, percentOfTarget, adapters, engine.LogicalProcessorCount, engine.Folders.Scopes);
        rule.Condition = Enum.TryParse<AlertCondition>(condition, ignoreCase: true, out var c) && Enum.IsDefined(c)
            ? c
            : throw new AgentException("condition must be \"Above\" or \"Below\".");
        var unit = rule.Reference is null ? rule.Source.Unit : MetricUnit.Percent;
        rule.Threshold = AgentUnits.FromAgent(unit, threshold);
        rule.Hysteresis = hysteresis is { } h ? AgentUnits.FromAgent(unit, h) : null;
        rule.Name = name?.Trim() ?? "";
        rule.ForSeconds = forSeconds ?? AlertRule.DefaultHoldSeconds(rule.Source);
        rule.RepeatMinutes = repeatMinutes;
        rule.NotifyResolved = notifyResolved;
        rule.Severity = Enum.TryParse<AlertSeverity>(severity, ignoreCase: true, out var s) && Enum.IsDefined(s)
            ? s
            : throw new AgentException("severity must be \"Info\", \"Warning\" or \"Critical\".");
        rule.Channels = channels is null
            ? [AlertChannel.InApp, AlertChannel.Windows]
            : channels.Select(n => Enum.TryParse<AlertChannel>(n, ignoreCase: true, out var ch) && Enum.IsDefined(ch)
                ? ch
                : throw new AgentException($"Unknown channel '{n}': {string.Join(", ", AllChannels)}.")).Distinct().ToList();
        rule.Mode = Enum.TryParse<AlertValueMode>(mode, ignoreCase: true, out var m) && Enum.IsDefined(m)
            ? m
            : throw new AgentException("mode must be \"Latest\", \"Average\" or \"Projected\".");
        rule.WindowMinutes = rule.Mode == AlertValueMode.Latest ? null : windowMinutes;
        rule.HorizonMinutes = horizonMinutes ?? AlertRule.DefaultHorizonMinutes;
        if (rule.Channels.Count == 0)
            throw new AgentException($"At least one channel: {string.Join(", ", AllChannels)}.");
        if (rule.Check() is { } problem)
            throw new AgentException(problem);
        return rule;
    }

    private static string Title(AlertRule rule) => string.IsNullOrWhiteSpace(rule.Name) ? rule.Source?.DefaultLabel ?? "alert" : rule.Name;

    private static AlertInfo Info(AlertRule rule, AlertStatus status)
    {
        var unit = rule.Reference is null && rule.Source is not null ? rule.Source.Unit : MetricUnit.Percent;
        double ToAgent(double v) => rule.Reference is null ? AgentUnits.Convert(unit, v) : AgentUnits.Round(v);
        // Settings exact: an agent writes them back with update_alert, and a rounded threshold would reset the alert.
        double Exact(double v) => AgentUnits.ToAgentExact(unit, v);
        return new AlertInfo(
            rule.Id, Title(rule), rule.Enabled, Series(rule.Source), rule.Reference is null ? null : Series(rule.Reference),
            rule.Condition.ToString(), Exact(rule.Threshold), rule.Reference is null ? AgentUnits.Label(unit) : "%", rule.ForSeconds,
            rule.Hysteresis is { } h ? Exact(h) : null, rule.RepeatMinutes, rule.NotifyResolved, rule.Severity.ToString(),
            rule.Channels.Select(c => c.ToString()).ToList(),
            status.Id == rule.Id ? status.State.ToString() : AlertState.Normal.ToString(),
            status.Id == rule.Id && !double.IsNaN(status.Value) ? ToAgent(status.Value) : null,
            status.Since is { } since ? AgentUnits.DateTime(since) : null,
            rule.Mode.ToString(), rule.Mode == AlertValueMode.Latest ? null : rule.EffectiveWindowMinutes,
            rule.Mode == AlertValueMode.Projected ? rule.HorizonMinutes : null);
    }

    private static AlertSeriesInfo Series(SeriesRef? series)
    {
        var (id, target) = MetricIds.FromSeries(series);
        return new AlertSeriesInfo(id, target, series?.DefaultLabel ?? "");
    }
}
