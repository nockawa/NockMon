namespace ServiceStatus.NockMon.Status;

/// <summary>A notification to show: title, text, and the state it reports (its icon).</summary>
public sealed record Notice(string Title, string Message, Severity Severity);

/// <summary>What was last reported for a service, and when.</summary>
public sealed record Reported(Severity Severity, DateTimeOffset At);

/// <summary>
/// When a watched service's change is worth a notification. Maintenance counts as operational (planned, not trouble);
/// an unknown state reports nothing (no reading is not news about the service). The first known state of a session is
/// the reference, not news.
/// <list type="bullet">
/// <item>Worse: at once.</item>
/// <item>Operational again: at once.</item>
/// <item>Better but still an issue: once <see cref="Quiet"/> has passed since the last notification, so that a page
/// stepping down through its levels doesn't notify at each step.</item>
/// </list>
/// </summary>
public static class Notifications
{
    public static readonly TimeSpan Quiet = TimeSpan.FromMinutes(10);

    public static Notice? Decide(Reported? last, ServiceState state, DateTimeOffset now, out Reported? next)
    {
        next = last;
        if (state.Severity == Severity.Unknown)
            return null;
        var current = state.IsIssue ? state.Severity : Severity.Operational;
        if (last is null)
        {
            next = new Reported(current, now);
            return null;
        }
        if (current == last.Severity || current < last.Severity && current != Severity.Operational && now - last.At < Quiet)
            return null;
        next = new Reported(current, now);
        var name = state.Entry.Name;
        return current == Severity.Operational
            ? new Notice($"{name} is operational again", Explain(state) ?? "No open incident.", Severity.Operational)
            : new Notice($"{name}: {Evaluation.Describe(current).ToLowerInvariant()}", Explain(state) ?? "", current);
    }

    /// <summary>The worst open incident (and its latest update), else the affected components.</summary>
    private static string? Explain(ServiceState state)
    {
        if (state.Incidents.FirstOrDefault() is { } incident)
            return incident.LatestUpdate is { } update ? $"{incident.Name}. {update}" : incident.Name;
        if (state.Affected.Count > 0)
            return string.Join(", ", state.Affected.Take(4).Select(c => $"{c.Name} ({Evaluation.Describe(c.Severity).ToLowerInvariant()})"))
                   + (state.Affected.Count > 4 ? $", +{state.Affected.Count - 4}" : "");
        return null;
    }
}
