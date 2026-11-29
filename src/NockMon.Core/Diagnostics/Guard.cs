using System.Diagnostics;

namespace NockMon.Core.Diagnostics;

/// <summary>
/// Roots of background work (timer callbacks, thread loops): an exception escaping one ends the process, whatever the
/// handlers. Guarded, it is logged and the work goes on at its next tick.
/// </summary>
public static class Guard
{
    /// <summary>Where failures go; the app points it at crash.log. Never throws.</summary>
    public static Action<string, Exception>? Report { get; set; }

    public static void Run(Action action, string what)
    {
        try
        {
            action();
        }
        catch (Exception e)
        {
            Failed(what, e);
        }
    }

    public static void Failed(string what, Exception e)
    {
        try
        {
            Report?.Invoke(what, e);
        }
        catch (Exception)
        {
            // Reporting must not become the crash.
        }
        Debug.WriteLine($"{what} failed: {e}");
    }
}
