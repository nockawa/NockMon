namespace NockMon.Sdk;

/// <summary>How a notification presents itself: the icon the shell shows beside it.</summary>
public enum NotificationLevel
{
    /// <summary>Something happened, nothing is wrong (a service recovered).</summary>
    Info,
    /// <summary>Something needs attention (a service degraded).</summary>
    Warning,
    /// <summary>Something failed (a service down).</summary>
    Error,
}

/// <summary>
/// What NockMon does for plugins that a plugin can't do well itself (API 1.2), available from
/// <see cref="IWidgetContext.Host"/> and <see cref="IPluginContext.Host"/>. Callable from any thread.
/// </summary>
public interface IHostServices
{
    /// <summary>
    /// Shows a notification from NockMon's notification-area icon (Windows' toast notifications aren't available to an
    /// elevated app). Clicking it shows NockMon. For events the user asked to be told about, not for progress: the host
    /// drops notifications beyond a few per minute per plugin, and the user can turn plugin notifications off.
    /// </summary>
    /// <param name="title">Up to 63 characters (longer is cut).</param>
    /// <param name="message">Up to 255 characters (longer is cut).</param>
    /// <param name="level">The icon beside it.</param>
    /// <returns>False when dropped (turned off, too many, or no notification area).</returns>
    bool Notify(string title, string message, NotificationLevel level = NotificationLevel.Info);

    /// <summary>
    /// Opens an http or https link in the user's browser, as the user, not elevated (a browser started by NockMon itself
    /// would run as administrator). Prefer it to <c>Hyperlink.NavigateUri</c>.
    /// </summary>
    /// <returns>False for another scheme, or when the link couldn't be handed to the shell.</returns>
    bool OpenUrl(Uri url);
}
