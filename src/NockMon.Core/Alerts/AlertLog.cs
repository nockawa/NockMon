using System.Text.Json;
using NockMon.Core.Persistence;

namespace NockMon.Core.Alerts;

/// <summary>A delivered alert, as the log keeps it (text frozen: the rule may change or go).</summary>
public sealed record AlertLogEntry(DateTime Time, Guid AlertId, string Name, AlertEventKind Kind, AlertSeverity Severity, string Message);

/// <summary>The latest delivered alerts, newest first, at most <see cref="Capacity"/>; alerts-log.json. UI thread.</summary>
public sealed class AlertLog(string path)
{
    public const int Capacity = 500;

    private List<AlertLogEntry> _entries = [];

    public IReadOnlyList<AlertLogEntry> Entries => _entries;

    public event Action? Changed;

    public void Load()
    {
        try
        {
            if (File.Exists(path))
                _entries = (JsonSerializer.Deserialize(File.ReadAllText(path), MonitorJsonContext.Default.ListAlertLogEntry) ?? [])
                    .Where(e => e is not null).OrderByDescending(e => e.Time).Take(Capacity).ToList();
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            _entries = [];
        }
    }

    public void Add(AlertLogEntry entry) => AddRange([entry]);

    /// <summary>Adds entries (oldest first) with one write: a burst of alerts costs one save.</summary>
    public void AddRange(IReadOnlyList<AlertLogEntry> entries)
    {
        if (entries.Count == 0)
            return;
        foreach (var entry in entries)
            _entries.Insert(0, entry);
        if (_entries.Count > Capacity)
            _entries.RemoveRange(Capacity, _entries.Count - Capacity);
        Save();
        Changed?.Invoke();
    }

    public void Clear()
    {
        _entries = [];
        Save();
        Changed?.Invoke();
    }

    private void Save()
    {
        try
        {
            AppPaths.WriteAtomically(path, JsonSerializer.Serialize(_entries, MonitorJsonContext.Default.ListAlertLogEntry));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The log is a convenience: kept in memory, written next time.
        }
    }
}
