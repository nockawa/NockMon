using NockMon.Sdk;
using ServiceStatus.NockMon.Status;

namespace ServiceStatus.NockMon;

/// <summary>
/// The watched services in the background, for the whole session: their states as NockMon metrics ("History" ticked in a
/// widget's settings), so NockMon keeps their history, charts and value widgets can show them, AI agents can read them;
/// and notifications when they change ("Notify"). Value: 0 operational, 1 maintenance, 2 degraded, 3 partial outage,
/// 4 major outage; unknown is missing.
/// </summary>
public sealed class StatusMetricPlugin : IMetricPlugin
{
    public string Id => "status";

    public string DisplayName => "Service status";

    public void Start(IPluginContext context) => Background.Start(context.DataDirectory, context.Host);

    public IReadOnlyList<PluginMetric> Metrics => Background.Metrics;

    public bool TryRead(IReadOnlyList<PluginMetric> metrics, Span<double> values) => Background.TryRead(metrics, values);

    public void Dispose() => Background.Stop();
}

/// <summary>
/// Behind <see cref="StatusMetricPlugin"/>: subscribes the poller to the watched services, and every 10 seconds turns their
/// snapshots into metric values (read on NockMon's sampling thread: a lock and a copy) and notifications.
/// </summary>
internal static class Background
{
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(10);
    private static readonly Lock Gate = new();
    private static readonly Dictionary<string, Reported> LastReported = new(StringComparer.OrdinalIgnoreCase);
    private static string? _dataDirectory;
    private static IHostServices? _host;
    private static IDisposable? _subscription;
    private static CancellationTokenSource? _loop;
    private static (CatalogEntry Entry, Watched Watched)[] _watched = [];
    private static (CatalogEntry Entry, StatusFilter Filter)[] _recorded = [];
    private static IReadOnlyList<PluginMetric> _metrics = [];
    private static double[] _values = [];

    public static IReadOnlyList<PluginMetric> Metrics => _metrics;

    public static void Start(string dataDirectory, IHostServices host)
    {
        _dataDirectory = dataDirectory;
        _host = host;
        StatusWidgetPlugin.Host ??= host;
        Apply(Watchlist.Load(dataDirectory));
        _loop = new CancellationTokenSource();
        var token = _loop.Token;
        _ = Task.Run(() => LoopAsync(token));
    }

    /// <summary>From a widget's settings: saves the watchlist and, the background running, applies it at once.</summary>
    public static void Configure(string dataDirectory, IReadOnlyList<Watched> watched)
    {
        Watchlist.Save(dataDirectory, watched);
        if (_dataDirectory is not null)
            Apply(watched);
    }

    public static void Stop()
    {
        lock (Gate)
        {
            _loop?.Cancel();
            _loop = null;
            _subscription?.Dispose();
            _subscription = null;
            _dataDirectory = null;
        }
    }

    public static bool TryRead(IReadOnlyList<PluginMetric> metrics, Span<double> values)
    {
        lock (Gate)
        {
            if (!ReferenceEquals(metrics, _metrics))
                return false;
            _values.AsSpan(0, Math.Min(values.Length, _values.Length)).CopyTo(values);
            return true;
        }
    }

    private static async Task LoopAsync(CancellationToken cancel)
    {
        using var timer = new PeriodicTimer(Tick);
        do
        {
            Evaluate();
        }
        while (await Next(timer, cancel));

        static async Task<bool> Next(PeriodicTimer timer, CancellationToken cancel)
        {
            try
            {
                return await timer.WaitForNextTickAsync(cancel);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }
    }

    private static void Evaluate()
    {
        var now = DateTimeOffset.UtcNow;
        var notices = new List<Notice>();
        lock (Gate)
        {
            for (var i = 0; i < _recorded.Length; i++)
                _values[i] = Watchlist.Value(State(_recorded[i].Entry, _recorded[i].Filter, now).Severity);
            foreach (var (entry, watched) in _watched.Where(w => w.Watched.Notify))
            {
                LastReported.TryGetValue(entry.Id, out var last);
                if (Notifications.Decide(last, State(entry, watched.Filter, now), now, out var next) is { } notice)
                    notices.Add(notice);
                if (next is not null)
                    LastReported[entry.Id] = next;
            }
        }
        foreach (var notice in notices)
        {
            _host?.Notify(notice.Title, notice.Message, notice.Severity switch
            {
                Severity.MajorOutage => NotificationLevel.Error,
                Severity.Operational => NotificationLevel.Info,
                _ => NotificationLevel.Warning,
            });
        }
    }

    private static ServiceState State(CatalogEntry entry, StatusFilter filter, DateTimeOffset now)
    {
        var snapshot = StatusPoller.Get(entry.Id);
        return Evaluation.Evaluate(entry, filter, snapshot?.Reading, snapshot?.ReadAt, snapshot?.Error, now,
            snapshot?.StaleAfter ?? StatusPoller.StaleAfter(entry.Kind));
    }

    private static void Apply(IReadOnlyList<Watched> watched)
    {
        var directory = _dataDirectory!;
        var catalog = Catalog.Load(directory).ToDictionary(e => e.Id, StringComparer.OrdinalIgnoreCase);
        var resolved = watched.Where(w => catalog.ContainsKey(w.Id)).Select(w => (catalog[w.Id], w)).ToArray();
        var subscription = resolved.Length > 0 ? StatusPoller.Subscribe(directory, resolved.Select(r => r.Item1).ToArray()) : null;
        IDisposable? previous;
        lock (Gate)
        {
            previous = _subscription;
            _subscription = subscription;
            _watched = resolved;
            foreach (var id in LastReported.Keys.Where(id => !resolved.Any(r => r.Item1.Id.Equals(id, StringComparison.OrdinalIgnoreCase) && r.w.Notify)).ToList())
                LastReported.Remove(id); // Notify ticked again later: its state then is the new reference.
            var recorded = resolved.Where(r => r.w.History).Select(r => (r.Item1, r.w.Filter)).ToArray();
            // A new list only when the recorded services change: NockMon compares references, and restarts their history.
            if (!recorded.Select(r => r.Item1.Id).SequenceEqual(_recorded.Select(r => r.Entry.Id)))
            {
                _values = new double[recorded.Length];
                _values.AsSpan().Fill(double.NaN);
                _metrics = recorded.Select(r => new PluginMetric(Watchlist.MetricId(r.Item1.Id), $"{r.Item1.Name} status", r.Item1.Name, PluginMetricUnit.Count, "Service status"))
                    .ToArray();
            }
            _recorded = recorded;
        }
        previous?.Dispose(); // After the new subscription: services kept are never left unpolled.
        Evaluate();
    }
}
