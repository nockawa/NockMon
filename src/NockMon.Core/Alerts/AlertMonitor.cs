using NockMon.Core.Sampling;

namespace NockMon.Core.Alerts;

/// <summary>
/// Runs the alerts after each sample of <paramref name="engine"/> (on the sampling thread, one short read under its
/// lock) and raises <see cref="Raised"/> there with the events, if any: subscribers hand them to their own thread.
/// </summary>
public sealed class AlertMonitor : IDisposable
{
    private readonly SamplingEngine _engine;

    public AlertMonitor(SamplingEngine engine, AlertEngine alerts)
    {
        _engine = engine;
        Alerts = alerts;
        engine.Sampled += OnSampled;
    }

    public AlertEngine Alerts { get; }

    public event Action<IReadOnlyList<AlertEvent>>? Raised;

    private void OnSampled()
    {
        try
        {
            var events = _engine.Read(Alerts, static (alerts, _, history) => alerts.Evaluate(history, DateTime.UtcNow));
            if (events.Count > 0)
                Raised?.Invoke(events);
        }
        catch (Exception e)
        {
            // Never onto the sampling thread: alerts skip this sample, sampling goes on.
            System.Diagnostics.Debug.WriteLine($"Alert evaluation failed: {e}");
        }
    }

    public void Dispose() => _engine.Sampled -= OnSampled;
}
