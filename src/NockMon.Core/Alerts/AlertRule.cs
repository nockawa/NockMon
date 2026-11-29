using NockMon.Core.Metrics;

namespace NockMon.Core.Alerts;

public enum AlertCondition
{
    Above,
    Below,
}

public enum AlertSeverity
{
    Info,
    Warning,
    Critical,
}

/// <summary>What value of the series the condition compares.</summary>
public enum AlertValueMode
{
    /// <summary>The latest sample.</summary>
    Latest,

    /// <summary>The average over the last <see cref="AlertRule.WindowMinutes"/>: sustained load, not spikes.</summary>
    Average,

    /// <summary>
    /// Where the trend of the last <see cref="AlertRule.WindowMinutes"/> (linear fit) puts the value in
    /// <see cref="AlertRule.HorizonMinutes"/>: "C: full within 3 hours" before it is.
    /// </summary>
    Projected,
}

/// <summary>How an alert reaches the user.</summary>
public enum AlertChannel
{
    /// <summary>Message on the board and an entry in the alerts log.</summary>
    InApp,

    /// <summary>Windows notification (the tray icon's balloon, shown as a toast).</summary>
    Windows,

    Sound,
}

/// <summary>
/// A condition on one series, global to the machine (not to a layout). The value compared is the series' latest sample, its
/// average or its projected trend (<see cref="Mode"/>), each sample taken as a percentage of <see cref="Reference"/>'s when
/// set ("less than 3 % of C: free"). For a process series, the sum over
/// the processes matching its name pattern.
/// </summary>
public sealed class AlertRule
{
    /// <summary>Hold time of fast sources: a spike shorter than this does not fire.</summary>
    public const int FastHoldSeconds = 10;

    /// <summary>Hysteresis when none is set: this fraction of the threshold.</summary>
    public const double DefaultHysteresisFraction = 0.05;

    public const int DefaultAverageMinutes = 5, DefaultTrendMinutes = 30, DefaultHorizonMinutes = 60;

    /// <summary>Longest window and horizon: a day (the history holds less; a window longer than it never has a value).</summary>
    public const int MaxMinutes = 24 * 60;

    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;

    public SeriesRef? Source { get; set; }

    /// <summary>When set, the value is <see cref="Source"/> as a percentage of this series (0..100).</summary>
    public SeriesRef? Reference { get; set; }

    public AlertCondition Condition { get; set; } = AlertCondition.Above;

    public AlertValueMode Mode { get; set; } = AlertValueMode.Latest;

    /// <summary>Averaging or trend window (<see cref="Mode"/> Average, Projected); null = the mode's default.</summary>
    public int? WindowMinutes { get; set; }

    /// <summary>How far ahead a projection looks (<see cref="Mode"/> Projected).</summary>
    public int HorizonMinutes { get; set; } = DefaultHorizonMinutes;

    /// <summary>In the source's base unit (bytes, °C, logical CPUs…), or a percentage with <see cref="Reference"/>.</summary>
    public double Threshold { get; set; }

    /// <summary>How long the condition must hold before the alert fires.</summary>
    public int ForSeconds { get; set; } = FastHoldSeconds;

    /// <summary>
    /// The alert clears once the value is this far back past the threshold (no flapping on a noisy value); null =
    /// <see cref="DefaultHysteresisFraction"/> of the threshold.
    /// </summary>
    public double? Hysteresis { get; set; }

    /// <summary>Notify again every so many minutes while it keeps firing; 0 = once per episode.</summary>
    public int RepeatMinutes { get; set; }

    /// <summary>Also notify when the value comes back.</summary>
    public bool NotifyResolved { get; set; }

    public AlertSeverity Severity { get; set; } = AlertSeverity.Warning;
    public List<AlertChannel> Channels { get; set; } = [AlertChannel.InApp, AlertChannel.Windows];

    /// <summary>The window in use: <see cref="WindowMinutes"/>, else the mode's default; 0 for <see cref="AlertValueMode.Latest"/>.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int EffectiveWindowMinutes => Mode switch
    {
        AlertValueMode.Latest => 0,
        _ => WindowMinutes ?? (Mode == AlertValueMode.Average ? DefaultAverageMinutes : DefaultTrendMinutes),
    };

    [System.Text.Json.Serialization.JsonIgnore] public double EffectiveHysteresis => Math.Abs(Hysteresis ?? Threshold * DefaultHysteresisFraction);

    /// <summary>
    /// Default hold time for a series: none for slow sources, whose single reading already spans seconds to minutes
    /// (volumes, drive temperatures, folders); <see cref="FastHoldSeconds"/> otherwise.
    /// </summary>
    public static int DefaultHoldSeconds(SeriesRef? series) => series switch
    {
        FolderSeries => 0,
        PluginSeries p when string.Equals(p.Plugin, Sampling.DriveSpaceSource.PluginId, StringComparison.OrdinalIgnoreCase)
                            && (string.Equals(p.Source, Sampling.DriveSpaceSource.SourceId, StringComparison.OrdinalIgnoreCase)
                                || string.Equals(p.Source, Sampling.DriveTemperatureSource.SourceId, StringComparison.OrdinalIgnoreCase)) => 0,
        _ => FastHoldSeconds,
    };

    /// <summary>Null when the rule can be evaluated, else why not.</summary>
    public string? Check()
    {
        if (Source is null)
            return "No metric chosen.";
        if (Source is ProcessSeries { Pattern: var pattern } && string.IsNullOrWhiteSpace(pattern))
            return "A process alert needs a process name.";
        if (!double.IsFinite(Threshold))
            return "The threshold must be a number.";
        if (Reference is not null && Threshold is < 0 or > 100)
            return "A percentage threshold must be between 0 and 100.";
        if (ForSeconds < 0 || RepeatMinutes < 0 || Hysteresis is < 0)
            return "Durations and hysteresis cannot be negative.";
        if (!Enum.IsDefined(Mode))
            return "Unknown value mode.";
        if (Mode != AlertValueMode.Latest && EffectiveWindowMinutes is < 1 or > MaxMinutes)
            return $"The window must be between 1 and {MaxMinutes} minutes.";
        if (Mode == AlertValueMode.Projected && HorizonMinutes is < 1 or > MaxMinutes)
            return $"The projection must look between 1 and {MaxMinutes} minutes ahead.";
        if (Channels is not { Count: > 0 })
            return "Choose at least one way to be alerted.";
        return null;
    }
}

/// <summary>Every alert of the machine, as stored in alerts.json.</summary>
public sealed class AlertBook
{
    public const int CurrentVersion = 1;

    public int Version { get; set; } = CurrentVersion;
    public List<AlertRule> Alerts { get; set; } = [];

    /// <summary>The series the enabled alerts read: their process patterns, GPU engines and folders must be sampled.</summary>
    public IEnumerable<SeriesRef> Series() => Alerts
        .Where(a => a.Enabled)
        .SelectMany(a => a.Reference is null ? [a.Source] : new[] { a.Source, a.Reference })
        .OfType<SeriesRef>();
}
