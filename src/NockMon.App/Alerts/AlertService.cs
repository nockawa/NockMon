using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using NockMon.Core.Alerts;
using NockMon.Core.Persistence;
using NockMon.Monitoring;
using NockMon.Shell;

namespace NockMon.Alerts;

/// <summary>
/// The machine's alerts at run time: loads and saves them, evaluates them after each sample (<see cref="AlertMonitor"/>)
/// and delivers what fires on the UI thread, through the rule's channels: the in-app message and log, a Windows
/// notification (the tray balloon), a sound. A misconfigured rule cannot flood the desktop: beyond
/// <see cref="MaxNotificationsPerMinute"/>, alerts still go to the log, silently.
/// </summary>
internal sealed partial class AlertService : Core.Agents.IAlertHost, IDisposable
{
    public const int MaxNotificationsPerMinute = 10;

    private readonly MonitorService _monitor;
    private readonly DispatcherQueue _dispatcher;
    private readonly TrayIcon _tray;
    private readonly AlertStore _store = new(AppPaths.Alerts);
    private readonly AlertMonitor _alerts;
    private readonly Queue<DateTime> _recent = new();
    private AlertBook _book;

    private readonly Func<bool> _agentChanges;

    /// <param name="agentChanges">Whether the user allows agents to make changes.</param>
    public AlertService(MonitorService monitor, DispatcherQueue dispatcher, TrayIcon tray, Func<bool> agentChanges)
    {
        _agentChanges = agentChanges;
        _monitor = monitor;
        _dispatcher = dispatcher;
        _tray = tray;
        _book = _store.Load();
        Log = new AlertLog(AppPaths.AlertLog);
        Log.Load();
        _alerts = new AlertMonitor(monitor.Engine, new AlertEngine());
        _alerts.Alerts.SetRules(_book.Alerts);
        _alerts.Raised += events => _dispatcher.TryEnqueue(() =>
        {
            if (_disposed)
                return; // Queued before the window closed: the tray is gone.
            Log.AddRange(events.Select(Entry).ToList()); // One write for the batch.
            foreach (var e in events)
                Deliver(e, test: false);
        });
    }

    public AlertLog Log { get; }

    IReadOnlyList<AlertLogEntry> Core.Agents.IAlertHost.Log => Log.Entries;

    bool Core.Agents.IAlertHost.AllowChanges => _agentChanges();

    /// <summary>An agent changed the alerts: who, what, the alerts before and after it (serialized), for an undo. UI thread.</summary>
    public event Action<string, string, AlertBook, string>? AgentChanged;

    string? Core.Agents.IAlertHost.Save(AlertBook book, string client, string change)
    {
        var before = Book;
        if (Save(book) is { } error)
            return error;
        AgentChanged?.Invoke(client, change, before, AlertStore.Serialize(_book));
        return null;
    }

    /// <summary>Restores <paramref name="before"/> only if the alerts are still <paramref name="after"/> (an agent's change, undone).</summary>
    /// <returns>Null when restored; else why not.</returns>
    public string? Undo(AlertBook before, string after) =>
        AlertStore.Serialize(_book) == after ? Save(before) : "The alerts changed since: undo them in the Alerts dialog.";

    /// <summary>An alert for the in-app channel: shown on the board (UI thread).</summary>
    public event Action<AlertLogEntry>? InAppRaised;

    /// <summary>The user clicked an alert's Windows notification.</summary>
    public event Action? NotificationClicked;

    /// <summary>The rules changed (saved): the series they read must be sampled.</summary>
    public event Action? RulesChanged;

    /// <summary>A copy of the rules, for editing.</summary>
    public AlertBook Book => AlertStore.Clone(_book);

    /// <summary>The series the enabled rules read (process patterns, GPU engines and folders to sample).</summary>
    public IEnumerable<Core.Metrics.SeriesRef> Series => _book.Series();

    public IReadOnlyList<AlertStatus> Status() => _alerts.Alerts.Status();

    /// <summary>Cheap (no lock, no allocation): polled by the toolbar every tick.</summary>
    public int FiringCount => _alerts.Alerts.FiringCount;

    /// <summary>Saves and applies <paramref name="book"/>; null when done, else why not (the file could not be written).</summary>
    public string? Save(AlertBook book)
    {
        book = AlertStore.Repair(AlertStore.Clone(book));
        try
        {
            _store.Save(book);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return $"Cannot save the alerts: {e.Message}";
        }
        _book = book;
        _alerts.Alerts.SetRules(book.Alerts);
        RulesChanged?.Invoke();
        return null;
    }

    /// <summary>Delivers a sample of <paramref name="rule"/> through its channels (the Test button), with its current value if known.</summary>
    public void Test(AlertRule rule)
    {
        var value = _monitor.Engine.Read((rule, engine: _alerts.Alerts),
            static (s, _, history) => s.rule.Check() is null ? s.engine.Value(history, s.rule) : double.NaN);
        Deliver(new AlertEvent(rule, AlertEventKind.Fired, value, DateTime.UtcNow), test: true); // No value yet (window not covered): "–".
    }

    private void Deliver(AlertEvent e, bool test)
    {
        var rule = e.Rule;
        var entry = Entry(e);
        var (title, message) = (entry.Name + (test ? " (test)" : ""), entry.Message);

        // The budget is for what interrupts the user: notifications and sounds (in-app messages are free).
        var sound = rule.Channels.Contains(AlertChannel.Sound) && e.Kind != AlertEventKind.Resolved && (test || SoundAllowed(rule.Severity));
        var interrupts = rule.Channels.Contains(AlertChannel.Windows) || sound; // A muted sound costs nothing.
        var throttled = false;
        if (interrupts)
        {
            var now = DateTime.UtcNow;
            while (_recent.Count > 0 && now - _recent.Peek() > TimeSpan.FromMinutes(1))
                _recent.Dequeue();
            throttled = _recent.Count >= MaxNotificationsPerMinute;
            if (!throttled)
                _recent.Enqueue(now);
        }

        foreach (var channel in rule.Channels.Distinct())
        {
            try
            {
                switch (channel)
                {
                    case AlertChannel.InApp:
                        InAppRaised?.Invoke(entry);
                        break;
                    case AlertChannel.Windows when !throttled:
                        _tray.ShowBalloon(title, message, rule.Severity switch
                        {
                            AlertSeverity.Critical => TrayIcon.BalloonIcon.Error,
                            AlertSeverity.Warning => TrayIcon.BalloonIcon.Warning,
                            _ => TrayIcon.BalloonIcon.Info,
                        }, TrayIcon.BalloonOptions.NoSound, () => NotificationClicked?.Invoke());
                        break;
                    case AlertChannel.Sound when !throttled && sound:
                        PlaySoundW(rule.Severity switch
                        {
                            AlertSeverity.Critical => "SystemHand",
                            AlertSeverity.Warning => "SystemExclamation",
                            _ => "SystemAsterisk",
                        }, 0, SND_ALIAS | SND_ASYNC | SND_NODEFAULT);
                        break;
                }
            }
            catch (Exception ex)
            {
                // A channel failing must neither stop the others nor the app.
                System.Diagnostics.Debug.WriteLine($"Alert channel {channel} failed: {ex.Message}");
            }
        }
    }

    private AlertLogEntry Entry(AlertEvent e) => new(e.Time, e.Rule.Id, Title(e.Rule), e.Kind, e.Rule.Severity, Message(e));

    private bool _disposed;

    public static string Title(AlertRule rule) => string.IsNullOrWhiteSpace(rule.Name) ? Describe(rule.Source) : rule.Name.Trim();

    private static string Describe(Core.Metrics.SeriesRef? series) => series switch
    {
        null => "Alert",
        Core.Metrics.ProcessSeries p => $"{p.Pattern} {p.Info.ShortName}",
        _ => series.DefaultLabel,
    };

    /// <summary>"C: free space is 2.4 % (below 3 %)", "Physical memory used is 52.1 GB (above 50.0 GB)".</summary>
    public string Message(AlertEvent e) => Message(e.Rule, e.Kind, e.Value);

    public string Message(AlertRule rule, AlertEventKind kind, double value)
    {
        var what = Describe(rule.Source) + (rule.Reference is null ? "" : $" ({Describe(rule.Reference)} %)");
        var now = FormatValue(rule, value);
        var verb = rule.Mode switch
        {
            AlertValueMode.Average => $"averaged {now} over {Minutes(rule.EffectiveWindowMinutes)}",
            AlertValueMode.Projected => $"is heading for {now} in {Minutes(rule.HorizonMinutes)}",
            _ => $"is {now}",
        };
        return kind == AlertEventKind.Resolved
            ? rule.Mode == AlertValueMode.Projected ? $"{what} is no longer heading past the threshold ({now} in {Minutes(rule.HorizonMinutes)})."
                : $"{what} is back to {now}."
            : $"{what} {verb} ({(rule.Condition == AlertCondition.Above ? "above" : "below")} {FormatValue(rule, rule.Threshold)}).";
    }

    /// <summary>"45 min", "3 h", "1 h 30 min".</summary>
    public static string Minutes(int minutes) => minutes switch
    {
        < 60 => $"{minutes} min",
        _ when minutes % 60 == 0 => $"{minutes / 60} h",
        _ => $"{minutes / 60} h {minutes % 60} min",
    };

    public string FormatValue(AlertRule rule, double value)
    {
        if (double.IsNaN(value))
            return "–";
        if (rule.Reference is not null)
            return value.ToString(Math.Abs(value) < 10 ? "0.0" : "0", CultureInfo.CurrentCulture) + " %";
        return rule.Source is null ? value.ToString(CultureInfo.CurrentCulture) : _monitor.Format(value, rule.Source.Unit);
    }

    public void Dispose()
    {
        _disposed = true;
        _alerts.Dispose();
    }

    /// <summary>
    /// No sound over a full-screen game or app or a presentation (Windows holds its own notifications then; ours is played
    /// directly, so it asks), nor in the quiet hour after a first sign-in: a critical alert still sounds. Do not disturb is not
    /// reported by this API: our sound plays then (the notification itself is held by Windows).
    /// </summary>
    private static bool SoundAllowed(AlertSeverity severity)
    {
        if (severity == AlertSeverity.Critical)
            return true;
        return SHQueryUserNotificationState(out var state) != 0 || state is not (QUNS_BUSY or QUNS_RUNNING_D3D_FULL_SCREEN or QUNS_PRESENTATION_MODE or QUNS_QUIET_TIME);
    }

    private const int QUNS_BUSY = 2, QUNS_RUNNING_D3D_FULL_SCREEN = 3, QUNS_PRESENTATION_MODE = 4, QUNS_QUIET_TIME = 6;

    [LibraryImport("shell32.dll")]
    private static partial int SHQueryUserNotificationState(out int state);

    private const uint SND_ASYNC = 0x1, SND_NODEFAULT = 0x2, SND_ALIAS = 0x10000;

    [LibraryImport("winmm.dll", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PlaySoundW(string sound, nint module, uint flags);
}
