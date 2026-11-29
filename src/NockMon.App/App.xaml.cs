using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using NockMon.Core.Etw;
using NockMon.Core.Gpu;
using NockMon.Core.Layout;
using NockMon.Core.Persistence;
using NockMon.Core.Sampling;
using NockMon.Monitoring;

namespace NockMon;

public partial class App : Application
{
    private Window? _window;
    private NativeSystemProbe? _probe;
    private EtwKernelMonitor? _events;
    private SamplingEngine? _engine;
    private GpuProbe? _gpu;
    private DriveTemperatureSource? _drives;
    private NetworkAdapterSource? _network;
    private DriveSpaceSource? _volumes;

    /// <summary>At most 5 survived UI errors a minute: more means a state the app won't recover from.</summary>
    private readonly FaultBudget _uiFaults = new(5, TimeSpan.FromMinutes(1));

    public App()
    {
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var session = new LayoutSession(new LayoutStore(AppPaths.Layouts), new SettingsStore(AppPaths.Settings));
        var settings = session.Settings;
        _probe = new NativeSystemProbe();
        _events = new EtwKernelMonitor();
        _events.Start(); // Reports its own failure (e.g. not elevated) through Status.
        // A kernel session outlives its process: stop it on any managed exit path. A hard kill cannot be caught; the
        // next start stops the stale session.
        AppDomain.CurrentDomain.ProcessExit += (_, _) => _events.Dispose();
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            LogCrash(e.ExceptionObject as Exception);
            _events.Dispose();
        };
        UnhandledException += (_, e) =>
        {
            LogCrash(e.Exception);
            // A plugin's own event handler or dispatcher callback (its widget calls are guarded already): the plugin is
            // at fault, not the app's state.
            if (Plugins.PluginRuntime.FindCulprit(e.Exception) is { } plugin && _window is MainWindow window)
            {
                e.Handled = true;
                window.ReportPluginFault(plugin, e.Exception);
                return;
            }
            // Anything else on the UI thread: an event handler, a dialog, a XAML or WinRT error. The monitor keeps running
            // and says so, unless errors repeat (a broken state, not a one-off): then the app ends rather than loop.
            if (_uiFaults.Allow() && _window is MainWindow main)
            {
                e.Handled = true;
                main.ReportFault(e.Exception);
                return;
            }
            _events.Dispose();
        };
        // Background work: Core reports the failures it survives (timer callbacks, scanner loops) to crash.log.
        Core.Diagnostics.Guard.Report = (what, e) => LogCrash(new InvalidOperationException($"{what} failed (survived)", e));
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            LogCrash(e.Exception);
            e.SetObserved();
        };
        Shell.CrashRestart.Register(); // A native crash (a driver's library, a plugin) is beyond any catch: Windows restarts the app.
        _gpu = new GpuProbe();
        _engine = new SamplingEngine(_probe, settings.SamplingOptions, _events, _gpu);
        var monitor = new MonitorService(_engine, DispatcherQueue.GetForCurrentThread(), settings.CpuScale);
        // Before the window: layouts referencing plugin widgets find them registered.
        Plugins.PluginRuntime.Initialize(settings.DevPluginFolders, Environment.GetCommandLineArgs());
        // Built-in external sources (drive temperatures, network adapters, volume space), then the plugins'.
        _drives = new DriveTemperatureSource();
        _drives.Start();
        _network = new NetworkAdapterSource();
        _network.Start();
        _volumes = new DriveSpaceSource();
        _volumes.Start();
        _engine.SetExternalSources([_drives, _network, _volumes, .. Plugins.PluginRuntime.MetricSources]);
        Plugins.PluginRuntime.MetricSourcesChanged += () => _engine.SetExternalSources([_drives, _network, _volumes, .. Plugins.PluginRuntime.MetricSources]);

        _window = new MainWindow(session, monitor);
        _window.Closed += (_, _) => Shutdown();
        _window.Activate();
        if (Shell.CrashRestart.WasRestarted && _window is MainWindow restarted)
            restarted.ReportCrashRestart();
        _engine.Start();
    }

    /// <summary>Appends the exception to crash.log in the data folder (a plugin or a WinUI error would otherwise leave no trace).</summary>
    private static void LogCrash(Exception? exception)
    {
        try
        {
            File.AppendAllText(Path.Combine(AppPaths.Root, "crash.log"), $"{DateTime.Now:O} {exception}{Environment.NewLine}{Environment.NewLine}");
        }
        catch (IOException)
        {
        }
    }

    private void Shutdown()
    {
        _engine?.Dispose();
        Plugins.PluginRuntime.DisposeMetricSources(); // After the engine: it reads them until it stops.
        _drives?.Dispose();
        _network?.Dispose();
        _volumes?.Dispose();
        _events?.Dispose(); // Stops the kernel session: it would otherwise outlive the process.
        _gpu?.Dispose();
        _probe?.Dispose();
    }
}
