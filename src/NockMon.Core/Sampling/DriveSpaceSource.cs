using System.Globalization;
using System.Runtime.InteropServices;
using NockMon.Core.Metrics;

namespace NockMon.Core.Sampling;

/// <summary>
/// Space of each local volume with a drive letter (fixed and removable with media; network drives excluded: a slow
/// share would stall the reads): free, used and total bytes, from GetDiskFreeSpaceEx. Built in, published like a
/// plugin's metrics (charts, values, history, agents). Read on its own timer every 5 s; volumes are looked for again
/// every 30 s (a USB drive plugged in, a volume mounted).
/// </summary>
public sealed partial class DriveSpaceSource : IExternalMetricSource, IDisposable
{
    public const string PluginId = "NockMon";
    public const string SourceId = "volumes";

    private static readonly TimeSpan ReadInterval = TimeSpan.FromSeconds(5);
    private const int DiscoverEvery = 6; // Reads.

    /// <summary>Metrics per volume, in this order: <c>{drive}/free</c>, <c>{drive}/used</c>, <c>{drive}/total</c>.</summary>
    private const int PerVolume = 3;

    private readonly Lock _gate = new();
    private Timer? _timer;
    private int _reads;
    private string[] _drives = [];
    private volatile IReadOnlyList<ExternalMetric> _metrics = [];
    private double[] _values = [];

    public string Plugin => PluginId;
    public string Source => SourceId;
    public string DisplayName => "Volumes";
    public IReadOnlyList<ExternalMetric> Metrics => _metrics;

    /// <summary>The metric ids of a volume ("C:").</summary>
    public static string FreeId(string drive) => $"{drive}/free";
    public static string UsedId(string drive) => $"{drive}/used";
    public static string TotalId(string drive) => $"{drive}/total";

    /// <summary>"c", "C:", "c:\" → "C:"; null when it isn't a drive letter.</summary>
    public static string? NormalizeDrive(string? drive)
    {
        var text = drive?.Trim().TrimEnd('\\', '/');
        if (text is null || text.Length is < 1 or > 2 || !char.IsAsciiLetter(text[0]) || (text.Length == 2 && text[1] != ':'))
            return null;
        return $"{char.ToUpperInvariant(text[0])}:";
    }

    /// <summary>
    /// Binary units, the size Explorer shows: GiB from 1 GiB (no decimal from 100 GiB, one below), MiB under it; "–"
    /// when unknown.
    /// </summary>
    public static string FormatBinary(double bytes)
    {
        const double MiB = 1024 * 1024, GiB = MiB * 1024, TiB = GiB * 1024;
        if (double.IsNaN(bytes) || bytes < 0)
            return "–";
        var culture = CultureInfo.CurrentCulture;
        return bytes switch
        {
            >= 10 * TiB => (bytes / TiB).ToString("0.0", culture) + " TiB",
            >= 100 * GiB => (bytes / GiB).ToString("0", culture) + " GiB",
            >= GiB => (bytes / GiB).ToString("0.0", culture) + " GiB",
            >= 100 * MiB => (bytes / MiB).ToString("0", culture) + " MiB",
            _ => (bytes / MiB).ToString("0.0", culture) + " MiB",
        };
    }

    public void Start()
    {
        lock (_gate)
            _timer ??= new Timer(_ => Poll(), null, TimeSpan.Zero, ReadInterval);
    }

    public bool TryRead(IReadOnlyList<ExternalMetric> metrics, Span<double> values)
    {
        if (!ReferenceEquals(metrics, _metrics))
            return false;
        var current = _values;
        for (var i = 0; i < values.Length && i < current.Length; i++)
            values[i] = Volatile.Read(ref current[i]);
        return true;
    }

    private void Poll()
    {
        lock (_gate)
        {
            if (_timer is null)
                return;
            // A card reader without a card must fail the call, not show "There is no disk in the drive".
            SetThreadErrorMode(SEM_FAILCRITICALERRORS, out var previous);
            try
            {
                if (_reads++ % DiscoverEvery == 0)
                    Discover();
                var values = _values;
                for (var d = 0; d < _drives.Length; d++)
                {
                    var space = Read(_drives[d]);
                    Volatile.Write(ref values[PerVolume * d], space?.Free ?? double.NaN);
                    Volatile.Write(ref values[PerVolume * d + 1], space?.Used ?? double.NaN);
                    Volatile.Write(ref values[PerVolume * d + 2], space?.Total ?? double.NaN);
                }
            }
            finally
            {
                SetThreadErrorMode(previous, out _);
            }
        }
    }

    /// <summary>Volumes worth publishing; a new metric list only when they changed (a label too).</summary>
    private void Discover()
    {
        var drives = new List<string>();
        var metrics = new List<ExternalMetric>();
        var mask = GetLogicalDrives();
        for (var i = 0; i < 26; i++)
        {
            if ((mask & (1u << i)) == 0)
                continue;
            var drive = $"{(char)('A' + i)}:";
            if (GetDriveTypeW(drive + "\\") is not (DRIVE_REMOVABLE or DRIVE_FIXED) || Read(drive) is null)
                continue;
            var group = Label(drive) is { Length: > 0 } label ? $"{label} ({drive})" : $"Local disk ({drive})";
            metrics.Add(new ExternalMetric(FreeId(drive), $"{drive} free space", "Free", MetricUnit.Bytes, group));
            metrics.Add(new ExternalMetric(UsedId(drive), $"{drive} used space", "Used", MetricUnit.Bytes, group));
            metrics.Add(new ExternalMetric(TotalId(drive), $"{drive} capacity", "Capacity", MetricUnit.Bytes, group));
            drives.Add(drive);
        }
        if (metrics.Select(m => (m.Id, m.Group)).SequenceEqual(_metrics.Select(m => (m.Id, m.Group))))
            return;
        var values = new double[metrics.Count];
        Array.Fill(values, double.NaN);
        _values = values;
        _drives = [.. drives];
        _metrics = metrics;
    }

    /// <summary>
    /// Free: what this user may still write (quotas included), as Explorer shows it. Used: capacity minus all free space.
    /// </summary>
    internal static (double Free, double Used, double Total)? Read(string drive)
    {
        if (!GetDiskFreeSpaceExW(drive + "\\", out var available, out var total, out var free) || total == 0)
            return null;
        return (available, total - Math.Min(free, total), total);
    }

    private static unsafe string Label(string drive)
    {
        var name = stackalloc char[MAX_PATH + 1];
        return GetVolumeInformationW(drive + "\\", name, MAX_PATH + 1, null, null, null, null, 0) ? new string(name) : "";
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _timer?.Dispose();
            _timer = null;
        }
    }

    private const uint DRIVE_REMOVABLE = 2, DRIVE_FIXED = 3, SEM_FAILCRITICALERRORS = 1;
    private const int MAX_PATH = 260;

    [LibraryImport("kernel32.dll")]
    private static partial uint GetLogicalDrives();

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint GetDriveTypeW(string rootPathName);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetDiskFreeSpaceExW(string directoryName, out ulong freeBytesAvailableToCaller, out ulong totalNumberOfBytes,
        out ulong totalNumberOfFreeBytes);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool GetVolumeInformationW(string rootPathName, char* volumeName, int volumeNameSize, uint* serialNumber,
        uint* maximumComponentLength, uint* fileSystemFlags, char* fileSystemName, int fileSystemNameSize);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetThreadErrorMode(uint newMode, out uint oldMode);
}
