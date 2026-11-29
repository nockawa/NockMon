using NockMon.Core.History;

namespace NockMon.Core.Alerts;

public enum AlertState
{
    /// <summary>Condition false, disabled, or no value yet.</summary>
    Normal,

    /// <summary>Condition true, not held for the rule's hold time yet.</summary>
    Pending,

    Firing,
}

public enum AlertEventKind
{
    Fired,

    /// <summary>Still firing after the rule's repeat interval.</summary>
    Repeated,

    Resolved,
}

/// <summary>An alert to deliver. <see cref="Value"/> is in the rule's unit (a percentage with a reference).</summary>
public sealed record AlertEvent(AlertRule Rule, AlertEventKind Kind, double Value, DateTime Time);

/// <summary>A rule's state for display: since when, and the last value seen (NaN: none).</summary>
public readonly record struct AlertStatus(Guid Id, AlertState State, double Value, DateTime? Since, DateTime? LastNotified);

/// <summary>
/// Evaluates the alerts against the history after each sample. Per rule: Normal → Pending when the condition holds →
/// Firing once it held <see cref="AlertRule.ForSeconds"/> → Normal when the value is back past the threshold by the
/// hysteresis. A missing value (drive unplugged, plugin not loaded; a process not running reads 0) changes nothing. Pure: the
/// caller gives the time and delivers the events; one caller at a time (the sampling thread), <see cref="Status"/> from
/// any thread.
/// </summary>
public sealed class AlertEngine
{
    private sealed class Tracker
    {
        public AlertState State;
        public DateTime? Since;
        public DateTime? LastNotified;
        public double Value = double.NaN;
    }

    private readonly Lock _gate = new();
    private AlertRule[] _rules = []; // An array: foreach without an enumerator per sample.
    private Dictionary<Guid, Tracker> _trackers = [];

    /// <summary>
    /// Replaces the rules, copied (later edits of the given instances don't leak in); a rule kept by id keeps its state
    /// unless its condition changed.
    /// </summary>
    public void SetRules(IEnumerable<AlertRule> rules)
    {
        var list = AlertStore.Clone(new AlertBook { Alerts = rules.ToList() }).Alerts.ToArray();
        lock (_gate)
        {
            var trackers = new Dictionary<Guid, Tracker>();
            var previous = _rules.ToDictionary(r => r.Id);
            foreach (var rule in list)
            {
                var keep = _trackers.TryGetValue(rule.Id, out var tracker)
                           && previous.TryGetValue(rule.Id, out var old) && SameCondition(old, rule);
                trackers[rule.Id] = keep ? tracker! : new Tracker();
            }
            _rules = list;
            _trackers = trackers;
            CountFiring();
        }
    }

    /// <summary>Under <see cref="_gate"/>.</summary>
    private void CountFiring()
    {
        var firing = 0;
        foreach (var tracker in _trackers.Values)
        {
            if (tracker.State == AlertState.Firing)
                firing++;
        }
        Volatile.Write(ref _firing, firing);
    }

    /// <summary>A change of anything but the delivery options starts the rule over.</summary>
    private static bool SameCondition(AlertRule a, AlertRule b) =>
        a.Enabled == b.Enabled && Equals(a.Source, b.Source) && Equals(a.Reference, b.Reference) && a.Condition == b.Condition &&
        a.Threshold.Equals(b.Threshold) && a.ForSeconds == b.ForSeconds && a.EffectiveHysteresis.Equals(b.EffectiveHysteresis) &&
        a.Mode == b.Mode && a.EffectiveWindowMinutes == b.EffectiveWindowMinutes && (a.Mode != AlertValueMode.Projected || a.HorizonMinutes == b.HorizonMinutes);

    private int _firing;

    /// <summary>Alerts firing after the last evaluation: cheap, for a UI polling it every tick (no lock, no allocation).</summary>
    public int FiringCount => Volatile.Read(ref _firing);

    public IReadOnlyList<AlertStatus> Status()
    {
        lock (_gate)
        {
            var result = new AlertStatus[_rules.Length];
            for (var i = 0; i < result.Length; i++)
            {
                var (rule, t) = (_rules[i], _trackers[_rules[i].Id]);
                result[i] = new AlertStatus(rule.Id, t.State, t.Value, t.Since, t.LastNotified);
            }
            return result;
        }
    }

    /// <summary>Reads each rule's value from <paramref name="history"/> (under the engine's read lock).</summary>
    public IReadOnlyList<AlertEvent> Evaluate(HistoryStore history, DateTime now)
    {
        _windows.Begin();
        return Evaluate((_windows, history), static (s, rule) => s._windows.ValueOf(s.history, rule), now); // Static: nothing allocated per sample.
    }

    private readonly WindowReader _windows = new();

    /// <summary>
    /// <paramref name="rule"/>'s value now, as its mode computes it (NaN: unknown). Under the sampling engine's read lock, like
    /// <see cref="Evaluate(HistoryStore, DateTime)"/>, whose buffers it shares.
    /// </summary>
    public double Value(HistoryStore history, AlertRule rule)
    {
        _windows.Begin();
        return _windows.ValueOf(history, rule);
    }

    /// <summary>Evaluates with values from <paramref name="valueOf"/> (NaN: unknown).</summary>
    public IReadOnlyList<AlertEvent> Evaluate(Func<AlertRule, double> valueOf, DateTime now) =>
        Evaluate(valueOf, static (f, rule) => f(rule), now);

    private IReadOnlyList<AlertEvent> Evaluate<TState>(TState state, Func<TState, AlertRule, double> valueOf, DateTime now)
    {
        List<AlertEvent>? events = null; // Most samples fire nothing.
        lock (_gate)
        {
            foreach (var rule in _rules)
            {
                var t = _trackers[rule.Id];
                if (!rule.Enabled || rule.Check() is not null)
                {
                    (t.State, t.Since, t.Value) = (AlertState.Normal, null, double.NaN);
                    continue;
                }
                var value = valueOf(state, rule);
                if (double.IsNaN(value))
                    continue; // Unknown: held as is.
                t.Value = value;
                var breached = rule.Condition == AlertCondition.Above ? value > rule.Threshold : value < rule.Threshold;
                if (t.State == AlertState.Normal && breached)
                    (t.State, t.Since) = (AlertState.Pending, now); // Fires at once with no hold time.
                switch (t.State)
                {
                    case AlertState.Pending when !breached:
                        (t.State, t.Since) = (AlertState.Normal, null);
                        break;
                    case AlertState.Pending when (now - t.Since!.Value).TotalSeconds >= rule.ForSeconds:
                        (t.State, t.Since, t.LastNotified) = (AlertState.Firing, now, now);
                        (events ??= []).Add(new AlertEvent(rule, AlertEventKind.Fired, value, now));
                        break;
                    case AlertState.Firing when Cleared(rule, value):
                        (t.State, t.Since) = (AlertState.Normal, null);
                        if (rule.NotifyResolved)
                            (events ??= []).Add(new AlertEvent(rule, AlertEventKind.Resolved, value, now));
                        break;
                    case AlertState.Firing when rule.RepeatMinutes > 0 && (now - t.LastNotified!.Value).TotalMinutes >= rule.RepeatMinutes:
                        t.LastNotified = now;
                        (events ??= []).Add(new AlertEvent(rule, AlertEventKind.Repeated, value, now));
                        break;
                }
            }
            CountFiring();
        }
        return events ?? (IReadOnlyList<AlertEvent>)[];
    }

    private static bool Cleared(AlertRule rule, double value) => rule.Condition == AlertCondition.Above
        ? value <= rule.Threshold - rule.EffectiveHysteresis
        : value >= rule.Threshold + rule.EffectiveHysteresis;

    /// <summary>
    /// The value of a windowed mode over samples at <paramref name="times"/> (oldest first; NaN values skipped): their average,
    /// or the least-squares line through them read <paramref name="horizonMinutes"/> after the last sample. The window ends at
    /// the last timestamp and is walked back from there, stopping where time goes backwards (clock set back: older samples
    /// are not mixed in). NaN (unknown, not a guess) when the known samples cover less than <see cref="MinCoverage"/> of the
    /// window, or leave a gap longer than <see cref="MaxGap"/> of it (sleep, hibernation).
    /// </summary>
    public static double Aggregate(ReadOnlySpan<DateTime> times, ReadOnlySpan<float> values, AlertValueMode mode, int windowMinutes,
        int horizonMinutes)
    {
        if (times.IsEmpty)
            return double.NaN;
        var end = times[^1];
        var window = TimeSpan.FromMinutes(windowMinutes);
        var (start, maxGap) = (end - window, window * MaxGap);
        // Sums relative to the last timestamp: numerically stable over a day.
        double n = 0, sx = 0, sy = 0, sxx = 0, sxy = 0;
        DateTime? newest = null, oldest = null;
        var previous = end;
        for (var i = times.Length - 1; i >= 0; i--)
        {
            var t = times[i];
            if (t < start || t > previous)
                break; // Out of the window, or the clock went back here.
            previous = t;
            var y = values[i];
            if (float.IsNaN(y))
                continue;
            if (oldest is { } o && o - t > maxGap)
                return double.NaN;
            newest ??= t;
            oldest = t;
            var x = (t - end).TotalSeconds;
            (n, sx, sy, sxx, sxy) = (n + 1, sx + x, sy + y, sxx + x * x, sxy + x * y);
        }
        if (n < 2 || newest is not { } last || oldest is not { } first || last - first < window * MinCoverage || end - last > maxGap)
            return double.NaN;
        if (mode != AlertValueMode.Projected)
            return sy / n;
        var variance = n * sxx - sx * sx;
        if (variance <= 0)
            return sy / n;
        var slope = (n * sxy - sx * sy) / variance;
        var intercept = (sy - slope * sx) / n; // At x = 0: the last timestamp.
        return intercept + slope * horizonMinutes * 60;
    }

    /// <summary>Part of a window the known samples must span for a windowed value.</summary>
    public const double MinCoverage = 0.8;

    /// <summary>Longest gap between known samples, as a part of the window, for a windowed value.</summary>
    public const double MaxGap = 0.2;

    /// <summary>
    /// Windowed values on the sampling thread: the newest timestamps read once per evaluation, as far back as the longest
    /// window needs (not the whole history); buffers reused, grown to the history's size at most, never per sample.
    /// </summary>
    private sealed class WindowReader
    {
        private DateTime[] _times = [];
        private float[] _values = [], _reference = [];
        private int _count = -1;

        public void Begin() => _count = -1;

        public double ValueOf(HistoryStore history, AlertRule rule)
        {
            if (rule.Mode == AlertValueMode.Latest)
                return Latest(history, rule);
            var window = TimeSpan.FromMinutes(rule.EffectiveWindowMinutes);
            var times = Timestamps(history, window);
            if (times.IsEmpty)
                return double.NaN;
            // The samples in the window: walked back from the newest, stopping where time goes backwards.
            var (since, from) = (times[^1] - window, times.Length - 1);
            while (from > 0 && times[from - 1] >= since && times[from - 1] <= times[from])
                from--;
            var n = times.Length - from;
            if (_values.Length < n)
                (_values, _reference) = (new float[_times.Length], new float[_times.Length]);
            var values = _values.AsSpan(0, n);
            if (!ReadSeries(history, rule.Source!, values))
                return double.NaN;
            if (rule.Reference is not null)
            {
                var reference = _reference.AsSpan(0, n);
                if (!ReadSeries(history, rule.Reference, reference))
                    return double.NaN;
                for (var i = 0; i < n; i++)
                    values[i] = reference[i] > 0 ? values[i] / reference[i] * 100 : float.NaN;
            }
            return Aggregate(times[from..], values, rule.Mode, rule.EffectiveWindowMinutes, rule.HorizonMinutes);
        }

        /// <summary>The newest timestamps, at least <paramref name="window"/> of them when held: read in doubling chunks.</summary>
        private ReadOnlySpan<DateTime> Timestamps(HistoryStore history, TimeSpan window)
        {
            var total = history.Count;
            if (_count < 0)
                _count = 0;
            while (true)
            {
                if (_count > 0 && (_count >= total || _times[_count - 1] - _times[0] > window))
                    return _times.AsSpan(0, _count);
                var want = Math.Min(total, Math.Max(256, _count * 2));
                if (want == 0)
                    return [];
                if (_times.Length < want)
                    _times = new DateTime[Math.Min(history.Capacity, Math.Max(want, _times.Length * 2))];
                _count = history.ReadTimestamps(_times.AsSpan(0, want));
            }
        }

        /// <summary>The latest samples, aligned with the timestamps' end; missing ones NaN.</summary>
        private static bool ReadSeries(HistoryStore history, Metrics.SeriesRef series, Span<float> destination)
        {
            try
            {
                var read = history.Read(series, destination);
                if (read < destination.Length)
                {
                    // Fewer samples (a folder watched lately): right-align them, NaN before.
                    destination[..read].CopyTo(destination[^read..]);
                    destination[..^read].Fill(float.NaN);
                }
                return read > 0;
            }
            catch (ArgumentException)
            {
                return false; // A core or GPU this machine doesn't have.
            }
        }
    }

    /// <summary>The rule's latest value: the source's, or its percentage of the reference's; NaN when unknown.</summary>
    public static double Latest(HistoryStore history, AlertRule rule)
    {
        var value = Latest(history, rule.Source!);
        if (rule.Reference is null || double.IsNaN(value))
            return value;
        var reference = Latest(history, rule.Reference);
        return reference > 0 ? value / reference * 100 : double.NaN;
    }

    private static double Latest(HistoryStore history, Metrics.SeriesRef series)
    {
        Span<float> one = stackalloc float[1];
        try
        {
            return history.Read(series, one) == 1 ? one[0] : double.NaN;
        }
        catch (ArgumentException)
        {
            return double.NaN; // A core or GPU this machine doesn't have.
        }
    }
}
