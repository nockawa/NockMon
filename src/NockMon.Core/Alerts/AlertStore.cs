using System.Text.Json;
using NockMon.Core.Persistence;

namespace NockMon.Core.Alerts;

/// <summary>alerts.json: the machine's alerts. A missing or unreadable file yields none; written atomically.</summary>
public sealed class AlertStore(string path)
{
    public string Path { get; } = path;

    public AlertBook Load()
    {
        try
        {
            if (File.Exists(Path))
                return Repair(Deserialize(File.ReadAllText(Path)));
        }
        catch (Exception e) when (e is JsonException or NotSupportedException)
        {
            // Unreadable (hand-edited, or written by a newer NockMon): kept aside, the next save would replace it.
            try
            {
                File.Copy(Path, Path + ".unreadable", overwrite: true);
            }
            catch (Exception copy) when (copy is IOException or UnauthorizedAccessException)
            {
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Locked: no alerts, never a crash at start.
        }
        return new AlertBook();
    }

    public void Save(AlertBook book) => AppPaths.WriteAtomically(Path, Serialize(book));

    public static string Serialize(AlertBook book) => JsonSerializer.Serialize(book, MonitorJsonContext.Default.AlertBook);

    public static AlertBook Deserialize(string json) => JsonSerializer.Deserialize(json, MonitorJsonContext.Default.AlertBook) ?? new AlertBook();

    /// <summary>A deep copy (the engine and the editor never share the user's instances).</summary>
    public static AlertBook Clone(AlertBook book) => Deserialize(Serialize(book));

    /// <summary>
    /// Hand edits and older files: null entries dropped, missing lists and names filled, duplicate ids renewed. A rule
    /// that cannot be evaluated (no metric) is kept, disabled, for the user to fix.
    /// </summary>
    public static AlertBook Repair(AlertBook book)
    {
        var ids = new HashSet<Guid>();
        book.Alerts = (book.Alerts ?? []).Where(a => a is not null).ToList();
        foreach (var alert in book.Alerts)
        {
            if (alert.Id == Guid.Empty || !ids.Add(alert.Id))
            {
                alert.Id = Guid.NewGuid();
                ids.Add(alert.Id);
            }
            alert.Name ??= "";
            alert.Channels = (alert.Channels ?? []).Distinct().ToList();
            if (alert.Check() is not null)
                alert.Enabled = false;
        }
        book.Version = AlertBook.CurrentVersion;
        return book;
    }
}
