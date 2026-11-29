namespace NockMon;

/// <summary>Allows <paramref name="count"/> faults per <paramref name="window"/>: survives one-offs, not a fault loop.</summary>
internal sealed class FaultBudget(int count, TimeSpan window)
{
    private readonly Queue<long> _faults = new();
    private readonly Lock _gate = new();

    public bool Allow()
    {
        var now = Environment.TickCount64;
        lock (_gate)
        {
            while (_faults.Count > 0 && now - _faults.Peek() > window.TotalMilliseconds)
                _faults.Dequeue();
            if (_faults.Count >= count)
                return false;
            _faults.Enqueue(now);
            return true;
        }
    }
}
