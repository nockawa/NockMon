using System.Runtime.InteropServices;

namespace NockMon.Shell;

/// <summary>
/// Restart after a crash no code can catch (an access violation in a native library: a GPU driver's sensor buffer gone,
/// a plugin's native code): Windows Error Reporting relaunches NockMon with <see cref="Argument"/>, once it has run a
/// minute (no restart loop on a crash at start).
/// </summary>
internal static partial class CrashRestart
{
    public const string Argument = "--restarted-after-crash";

    private const uint RESTART_NO_HANG = 2, RESTART_NO_PATCH = 4, RESTART_NO_REBOOT = 8;

    public static bool WasRestarted => Environment.GetCommandLineArgs().Contains(Argument, StringComparer.OrdinalIgnoreCase);

    public static void Register()
    {
        try
        {
            // Not on hang (a stuck UI is the user's to close) nor after an update or a reboot.
            _ = RegisterApplicationRestart(Argument, RESTART_NO_HANG | RESTART_NO_PATCH | RESTART_NO_REBOOT);
        }
        catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException)
        {
        }
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegisterApplicationRestart(string commandLine, uint flags);
}
