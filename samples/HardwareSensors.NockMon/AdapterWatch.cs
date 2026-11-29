using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace HardwareSensors.NockMon;

/// <summary>
/// Display adapters going away (disabled, driver updated or reset, eGPU unplugged) and coming back. LibreHardwareMonitor
/// reads an AMD GPU's sensors from memory its driver shares with the process: once the driver unloads, the next read is an
/// access violation no catch can stop, and the app dies. So each adapter is opened and watched for its query-remove,
/// which Windows sends before the driver goes and waits for: <see cref="Removing"/> runs then, synchronously, and the
/// reads stop before the memory does. A surprise removal (no query) can still race; arrivals rescan the hardware.
/// </summary>
internal static unsafe partial class AdapterWatch
{
    /// <summary>GUID_DISPLAY_DEVICE_ARRIVAL: the display adapters' interface class.</summary>
    private static readonly Guid DisplayAdapters = new("1CA05180-A699-450A-9A0C-DE4FBE3DDD89");

    private static readonly Lock Gate = new();
    /// <summary>One watched adapter: its open handle (closed by the callback, lock-free) and registration.</summary>
    private sealed class Entry
    {
        public nint Handle;
        public nint Notification;
        public GCHandle Self;
    }

    private static readonly List<Entry> Watched = [];
    private static nint _arrivals;

    /// <summary>An adapter is about to go: called on a system thread, which waits for it (removal waits too).</summary>
    public static Action? Removing { get; set; }

    /// <summary>An adapter appeared, or a removal was cancelled: the hardware should be detected again.</summary>
    public static Action? Changed { get; set; }

    /// <summary>Watches every present adapter (again: after a change, the handles are new) and the arrivals.</summary>
    public static void Start()
    {
        lock (Gate)
        {
            StopHandles();
            if (_arrivals == 0)
            {
                var filter = new CmNotifyFilter { Size = (uint)sizeof(CmNotifyFilter), FilterType = CM_NOTIFY_FILTER_TYPE_DEVICEINTERFACE };
                filter.ClassGuid = DisplayAdapters;
                if (CM_Register_Notification(&filter, 0, &OnNotify, out var arrivals) == 0)
                    _arrivals = arrivals;
            }
            foreach (var path in AdapterPaths())
            {
                var handle = CreateFileW(path, 0, FILE_SHARE_READ | FILE_SHARE_WRITE, 0, OPEN_EXISTING, 0, 0);
                if (handle == -1)
                    continue;
                var entry = new Entry { Handle = handle };
                entry.Self = GCHandle.Alloc(entry); // The callback's context: it finds its handle without a lock.
                var filter = new CmNotifyFilter { Size = (uint)sizeof(CmNotifyFilter), FilterType = CM_NOTIFY_FILTER_TYPE_DEVICEHANDLE, Target = handle };
                if (CM_Register_Notification(&filter, GCHandle.ToIntPtr(entry.Self), &OnNotify, out var notification) == 0)
                {
                    entry.Notification = notification;
                    Watched.Add(entry);
                }
                else
                {
                    entry.Self.Free();
                    CloseHandle(handle);
                }
            }
        }
    }

    public static void Stop()
    {
        lock (Gate)
        {
            StopHandles();
            if (_arrivals != 0)
                CM_Unregister_Notification(_arrivals);
            _arrivals = 0;
        }
    }

    /// <summary>Under <see cref="Gate"/>; never from a notification callback (unregistering there deadlocks).</summary>
    private static void StopHandles()
    {
        foreach (var entry in Watched)
        {
            CM_Unregister_Notification(entry.Notification); // Waits for a callback in flight: it takes no lock.
            if (Interlocked.Exchange(ref entry.Handle, 0) is var handle and not 0)
                CloseHandle(handle);
            entry.Self.Free();
        }
        Watched.Clear();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint OnNotify(nint notification, nint context, uint action, nint data, uint size)
    {
        try
        {
            switch (action)
            {
                case CM_NOTIFY_ACTION_DEVICEQUERYREMOVE or CM_NOTIFY_ACTION_DEVICEREMOVEPENDING or CM_NOTIFY_ACTION_DEVICEREMOVECOMPLETE:
                    Removing?.Invoke(); // Returns once no read is in flight: the driver may then go.
                    // Our open handle would veto the removal (the arrivals registration has no context, nothing to close).
                    if (context != 0 && GCHandle.FromIntPtr(context).Target is Entry entry && Interlocked.Exchange(ref entry.Handle, 0) is var handle and not 0)
                        CloseHandle(handle);
                    break;
                case CM_NOTIFY_ACTION_DEVICEQUERYREMOVEFAILED or CM_NOTIFY_ACTION_DEVICEINTERFACEARRIVAL:
                    Changed?.Invoke();
                    break;
            }
        }
        catch (Exception e)
        {
            Debug.WriteLine($"Adapter notification failed: {e}"); // Never into the system thread.
        }
        return 0; // ERROR_SUCCESS: never veto a removal.
    }

    private static List<string> AdapterPaths()
    {
        var paths = new List<string>();
        var guid = DisplayAdapters;
        if (CM_Get_Device_Interface_List_SizeW(out var length, &guid, null, CM_GET_DEVICE_INTERFACE_LIST_PRESENT) != 0 || length <= 1)
            return paths;
        var buffer = new char[length];
        fixed (char* b = buffer)
        {
            if (CM_Get_Device_Interface_ListW(&guid, null, b, length, CM_GET_DEVICE_INTERFACE_LIST_PRESENT) != 0)
                return paths;
        }
        // A double-null-terminated list.
        foreach (var path in new string(buffer).Split('\0', StringSplitOptions.RemoveEmptyEntries))
            paths.Add(path);
        return paths;
    }

    private const uint CM_NOTIFY_FILTER_TYPE_DEVICEINTERFACE = 0, CM_NOTIFY_FILTER_TYPE_DEVICEHANDLE = 1;
    private const uint CM_NOTIFY_ACTION_DEVICEINTERFACEARRIVAL = 0, CM_NOTIFY_ACTION_DEVICEQUERYREMOVE = 2,
        CM_NOTIFY_ACTION_DEVICEQUERYREMOVEFAILED = 3, CM_NOTIFY_ACTION_DEVICEREMOVEPENDING = 4, CM_NOTIFY_ACTION_DEVICEREMOVECOMPLETE = 5;
    private const uint CM_GET_DEVICE_INTERFACE_LIST_PRESENT = 0;
    private const uint FILE_SHARE_READ = 1, FILE_SHARE_WRITE = 2, OPEN_EXISTING = 3;

    /// <summary>CM_NOTIFY_FILTER: header, then a union whose largest member is a 200-character instance id.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 416)]
    private struct CmNotifyFilter
    {
        [FieldOffset(0)] public uint Size;
        [FieldOffset(4)] public uint Flags;
        [FieldOffset(8)] public uint FilterType;
        [FieldOffset(12)] public uint Reserved;
        [FieldOffset(16)] public Guid ClassGuid;
        [FieldOffset(16)] public nint Target;
    }

    [LibraryImport("cfgmgr32.dll")]
    private static partial uint CM_Register_Notification(CmNotifyFilter* filter, nint context,
        delegate* unmanaged[Stdcall]<nint, nint, uint, nint, uint, uint> callback, out nint notification);

    [LibraryImport("cfgmgr32.dll")]
    private static partial uint CM_Unregister_Notification(nint notification);

    [LibraryImport("cfgmgr32.dll")]
    private static partial uint CM_Get_Device_Interface_List_SizeW(out uint length, Guid* classGuid, char* deviceId, uint flags);

    [LibraryImport("cfgmgr32.dll")]
    private static partial uint CM_Get_Device_Interface_ListW(Guid* classGuid, char* deviceId, char* buffer, uint length, uint flags);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial nint CreateFileW(string path, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);
}
