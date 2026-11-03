using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using Microsoft.UI.Dispatching;
using NockMon.Sdk;

namespace NockMon.Plugins;

/// <summary>
/// What the host does for a plugin (API 1.2): notifications from the tray icon, rate limited per plugin, and links opened
/// as the user. One instance per plugin, so that one plugin's notifications don't use up another's.
/// </summary>
internal sealed class PluginHostServices : IHostServices
{
    // A burst of 3, then one every 20 seconds: enough for a few services changing at once, not for a plugin gone wild.
    private const double Burst = 3;
    private static readonly TimeSpan Refill = TimeSpan.FromSeconds(20);

    private static readonly ConcurrentDictionary<string, PluginHostServices> Instances = new(StringComparer.OrdinalIgnoreCase);
    private static DispatcherQueue? _dispatcher;
    private static Func<string, string, NotificationLevel, bool>? _show;

    private readonly Lock _gate = new();
    private double _tokens = Burst;
    private DateTimeOffset _refilledAt = DateTimeOffset.UtcNow;

    private PluginHostServices()
    {
    }

    public static PluginHostServices For(string pluginId) => Instances.GetOrAdd(pluginId, _ => new PluginHostServices());

    /// <summary>
    /// The main window's tray shows the notifications, on its UI thread; <paramref name="show"/> returns false when it
    /// didn't (plugin notifications turned off). Null detaches (the window closes).
    /// </summary>
    public static void Attach(DispatcherQueue? dispatcher, Func<string, string, NotificationLevel, bool>? show)
    {
        _dispatcher = dispatcher;
        _show = show;
    }

    public bool Notify(string title, string message, NotificationLevel level = NotificationLevel.Info)
    {
        if (_dispatcher is not { } dispatcher || _show is null || string.IsNullOrWhiteSpace(title))
            return false;
        lock (_gate)
        {
            var now = DateTimeOffset.UtcNow;
            _tokens = Math.Min(Burst, _tokens + (now - _refilledAt) / Refill);
            _refilledAt = now;
            if (_tokens < 1)
                return false;
            _tokens--;
        }
        title = title.Trim();
        message = (message ?? "").Trim();
        if (dispatcher.HasThreadAccess)
            return _show?.Invoke(title, message, level) ?? false;
        return dispatcher.TryEnqueue(() => _show?.Invoke(title, message, level));
    }

    public bool OpenUrl(Uri url) => Browser.Open(url);
}

/// <summary>
/// Opens links in the user's browser as the user: NockMon is elevated, and a browser it starts itself (ShellExecute, or
/// a Hyperlink's NavigateUri) would run as administrator. Explorer hands the link to the running, non-elevated shell, as
/// for folders.
/// </summary>
internal static class Browser
{
    public static bool Open(Uri url)
    {
        // An absolute URI escapes quotes and spaces: the argument can't break out of its quotes.
        if (!url.IsAbsoluteUri || url.Scheme is not ("https" or "http") || url.AbsoluteUri.Contains('"'))
            return false;
        try
        {
            var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            using var process = Process.Start(new ProcessStartInfo(explorer, $"\"{url.AbsoluteUri}\"") { UseShellExecute = false });
            return process is not null;
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }
}
