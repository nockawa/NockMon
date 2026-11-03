# Plugin development

[← README](../README.md)

- [Using plugins](#using-plugins)
- [Writing a plugin](#writing-a-plugin)
- [Development loop](#development-loop)
- [Packaging and publishing](#packaging-and-publishing)
- [Rules of the road](#rules-of-the-road)
- [API reference](#api-reference)
- [How it works](#how-it-works)

A plugin adds widget kinds to NockMon: anything you can draw with WinUI and compute in C#. A service's health, a
build queue, a sensor, your own application's counters. Plugin widgets live on the board like built-in ones: move,
resize, stack, configure, save in layouts.

A complete plugin to read alongside this guide, or to copy: [Claude Usage](../samples/ClaudeUsage.NockMon) (public
domain).

## Using plugins

Open **Plugins** in the toolbar:

![Plugins dialog](images/plugins.png)

- **Browse**: searches the plugin sources (nuget.org by default) and installs. Optionally shows prereleases.
- **Installed**: installed plugins, their widgets, updates, uninstall (with undo).
- **Development**: plugin build folders loaded at start (see below).
- **Sources** (in Browse): NuGet V3 feeds (URLs) or local folders of `.nupkg` files.

A new plugin is usable at once (**Edit › Add widget** lists its widgets); updates and uninstalls apply at the next
start.

> A plugin runs inside NockMon with administrator rights: it can do anything on the computer. Install only plugins
> from authors you trust. NockMon reminds you of this before installing.

## Writing a plugin

### 1. A class library

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0-windows10.0.19041.0</TargetFramework>
    <TargetPlatformMinVersion>10.0.19041.0</TargetPlatformMinVersion>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>

    <PackageId>Acme.NockMon.Widgets</PackageId>
    <Version>1.0.0</Version>
    <Title>Acme widgets</Title>
    <Authors>Acme</Authors>
    <Description>What the plugin shows.</Description>
    <PackageProjectUrl>https://github.com/acme/nockmon-widgets</PackageProjectUrl>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="NockMon.Sdk" Version="1.0.0" PrivateAssets="all" />
  </ItemGroup>
</Project>
```

`PackageId` is the plugin's identity (stored in layouts with each widget): don't change it once published. `Title`,
`Authors`, `Description` and `PackageProjectUrl` show in the Plugins dialog.

The SDK package turns the project into a plugin: it writes the plugin manifest at build, sets the package type and
packs the right files. No other setup is needed.

### 2. One `IWidgetPlugin` per widget kind

```csharp
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NockMon.Sdk;

public sealed class ClockPlugin : IWidgetPlugin
{
    public string Id => "clock";                              // stored in layouts: never change it
    public string DisplayName => "Clock";                     // Add widget menu, editor
    public string Summary => "The time, large.";              // tooltips
    public string Details => "Local time, refreshed at the sample rate.\n\n- **Bold**, `code` and bullets work.";
    public WidgetSize DefaultSize => new(3, 2);
    public WidgetSize MinSize => new(2, 1);

    public IPluginWidget CreateWidget(IWidgetContext context) => new ClockWidget();
}

sealed class ClockWidget : IPluginWidget
{
    private readonly TextBlock _text = new() { FontSize = 32, VerticalAlignment = VerticalAlignment.Center };

    public UIElement View => _text;

    public void Refresh() => _text.Text = DateTime.Now.ToLongTimeString(); // UI thread, every sample

    public void Dispose() { }
}
```

The class must be public, non-abstract, with a parameterless constructor. An assembly can hold several plugins (widget
kinds).

### 3. Settings (optional)

Each widget instance has a `JsonObject` of settings, saved in the layout. Offer an editor by implementing
`CreateSettingsEditor`:

```csharp
public IPluginSettingsEditor? CreateSettingsEditor(IWidgetContext context) => new UrlEditor(context);

sealed class UrlEditor(IWidgetContext context) : IPluginSettingsEditor
{
    private readonly TextBox _url = new() { Header = "URL", Text = (string?)context.Settings["url"] ?? "" };

    public UIElement View => _url;

    public string? Apply()
    {
        if (!Uri.TryCreate(_url.Text, UriKind.Absolute, out _))
            return "Enter an absolute URL.";   // shown to the user, the dialog stays open
        context.Settings["url"] = _url.Text;
        return null;
    }
}
```

The editor appears in the widget's configuration dialog, under the title. A widget that changes its own settings (a
sort by click, say) calls `context.SaveSettings()`.

### 4. Metrics (optional, API 1.1)

A plugin can also publish **metrics**: NockMon records them in its history at every sample, like its own, and they
become sources for charts, value widgets and value lists (series source **Plugin** in the editors) and for AI agents
(`plugin.<plugin>/<source>/<metric id>` in `list_metrics`). Implement `IMetricPlugin`, one per source:

```csharp
public sealed class WeatherMetrics : IMetricPlugin
{
    private static readonly IReadOnlyList<PluginMetric> List =
        [new("outside", "Outside temperature", "Outside", PluginMetricUnit.Celsius, "Weather")];
    private double _outside = double.NaN;     // written by the poller, read by TryRead
    private Timer? _poller;

    public string Id => "weather";
    public string DisplayName => "Weather";

    public void Start(IPluginContext context) =>
        _poller = new Timer(_ => _outside = FetchTemperature(), null, TimeSpan.Zero, TimeSpan.FromMinutes(5));

    public IReadOnlyList<PluginMetric> Metrics => List;

    public bool TryRead(IReadOnlyList<PluginMetric> metrics, Span<double> values)
    {
        if (!ReferenceEquals(metrics, List))
            return false;
        values[0] = _outside;                  // NaN when unknown: NockMon holds the previous value
        return true;
    }

    public void Dispose() => _poller?.Dispose();
}
```

- `Metrics` and `TryRead` run on NockMon's **sampling thread** at every sample: return at once, from values kept by
  your own thread or timer. Never block or do I/O there.
- Return the **same list instance** until the metrics change, then a new one: NockMon compares references, and calls
  `TryRead` with the list it holds (return false if it is stale).
- A metric id is stored in layouts with each series: keep it stable for the same quantity.
- A metric's history starts at its first value. A metric that stops coming is held, then dropped after the retention.
- [HardwareSensors.NockMon](../samples/HardwareSensors.NockMon) is a complete example.

### 5. Notifications and links (optional, API 1.2)

`IWidgetContext.Host` and `IPluginContext.Host` (`IHostServices`, callable from any thread) give a plugin two things it
can't do well from an elevated process:

- `Notify(title, message, level)` shows a notification from NockMon's tray icon: Windows' toast notifications aren't
  available to an elevated app. Clicking it shows NockMon. It's for events the user asked to hear about, not for
  progress. The host drops anything beyond a few per minute per plugin, and the user can turn plugin notifications off
  in the tray menu. Returns false when dropped.
- `OpenUrl(uri)` opens an http or https link in the user's browser, as the user. A browser that NockMon starts itself,
  as `Hyperlink.NavigateUri` does, runs as administrator. Use a `Hyperlink`'s `Click` instead of its `NavigateUri`:

```csharp
var link = new Hyperlink();
link.Inlines.Add(new Run { Text = "Status page" });
link.Click += (_, _) => context.Host.OpenUrl(new Uri("https://www.githubstatus.com"));
```

[ServiceStatus.NockMon](../samples/ServiceStatus.NockMon) notifies of status changes and opens its links this way.

## Development loop

1. Build the project. The output folder now holds a `nockmon-plugin.json`: it's a loadable plugin.
2. In NockMon, **Plugins › Development**, add that folder. Or start NockMon with `nockmon --plugin <output folder>`
   (repeatable).
3. **Edit › Add widget** lists your widgets.
4. Rebuild any time: NockMon loads a snapshot of the folder, kept where only administrators can change it (plugins run
   as administrator; your build folder can be changed by any program). The snapshot is taken when you add the folder,
   click **Reload**, or start with `--plugin`: after a rebuild, Reload and restart NockMon.

A development folder takes precedence over an installed copy of the same plugin.

To debug, attach your debugger to `NockMon.exe` (it runs elevated: so must your IDE).

## Packaging and publishing

```powershell
dotnet pack -c Release
```

The package (type `NockMonPlugin`) carries the plugin folder: your assembly and its dependencies, minus what the host
provides.

- **Try it first**: in **Plugins › Browse › Sources**, add your pack output folder as a source; install from there.
- **Publish**: push the package to nuget.org. It appears in every user's Browse tab (NockMon searches nuget.org for the
  `NockMonPlugin` package type).
- **Private feeds**: any NuGet V3 feed works; users add it as a source.

Use [semantic versions](https://semver.org): Browse offers updates when a higher version is published.

## Rules of the road

- **UI in code, no XAML files.** Compiled XAML resources of a dynamically loaded library don't work in this unpackaged
  app. Use theme resources (`Application.Current.Resources["TextFillColorSecondaryBrush"]`) to follow light and dark
  themes.
- **`Refresh` is called on the UI thread at the sample rate** (0.5 s by default) while the widget is visible: no I/O
  there. Do network and disk work on background tasks; marshal with `IWidgetContext.Dispatcher`, or publish immutable
  state that `Refresh` reads.
- **A widget instance lives while it's on the board.** It's created when it enters the board and disposed when it
  leaves (layout switch, edit, removal): it may be created and disposed several times per session. Stop timers and background work in `Dispose`; share expensive pollers between instances.
- **Files**: `IWidgetContext.DataDirectory` is the plugin's own folder (`%ProgramData%\NockMon\<user SID>\PluginData\<id>`,
  writable by administrators only), shared by its widgets.
- **Dependencies**: the host provides the SDK, the Windows App SDK (WinUI, projections, WebView2), CsWinRT, Win2D and
  the .NET runtime: they're neither copied to the output nor packed. Other dependencies are, and resolve from the
  plugin's folder (each plugin has its own load context).
- **Errors are contained**: an exception thrown by a widget shows the error and a Retry link in the widget; the rest of
  NockMon carries on.
- **NockMon runs elevated, so does your plugin.** Users are warned at install. Be worthy of it.

## API reference

Namespace `NockMon.Sdk`.

### `IWidgetPlugin`

A widget kind. Created once at start.

| Member | Meaning |
|---|---|
| `string Id` | Stable identifier, unique within the plugin. Stored in layouts: never change it. |
| `string DisplayName` | Name in the Add widget menu and the editor. |
| `string Summary` | One or two plain sentences (tooltips). |
| `string Details` | Full help (editor, pinned help). Markup: blank line = paragraph, `- ` = bullet, `**bold**`, `` `code` ``. |
| `WidgetSize DefaultSize` | Size of a new widget, in cells. |
| `WidgetSize MinSize` | Smallest size it can be resized to (also the minimum of a stack holding it). |
| `IPluginWidget CreateWidget(IWidgetContext)` | Creates an instance (UI thread), when the widget enters the board. |
| `IPluginSettingsEditor? CreateSettingsEditor(IWidgetContext)` | Optional settings editor. Default: none. |

### `IPluginWidget : IDisposable`

| Member | Meaning |
|---|---|
| `UIElement View` | The widget's content, placed under the host's title bar. |
| `void Refresh()` | Called on the UI thread at the sample rate while visible. Keep it cheap. |
| `void Dispose()` | The widget left the board: stop timers and background work. |

### `IPluginSettingsEditor`

| Member | Meaning |
|---|---|
| `UIElement View` | The editor's controls. |
| `string? Apply()` | Writes the edited values into `IWidgetContext.Settings`. Returns null on success, or an error shown to the user (the dialog stays open). |

### `IWidgetContext`

| Member | Meaning |
|---|---|
| `JsonObject Settings` | This instance's settings, persisted in the layout. The host never interprets them. |
| `void SaveSettings()` | Persists `Settings` after a change made by the widget itself. |
| `string DataDirectory` | The plugin's folder for its own files. Created on first access. |
| `DispatcherQueue Dispatcher` | The UI thread's queue, to marshal results of background work. |
| `Version HostVersion` | Version of the running NockMon. |
| `IHostServices Host` | Notifications and links opened as the user (API 1.2). |

### `WidgetSize`

`readonly record struct WidgetSize(int Columns, int Rows)`: a size in board cells.

### `IMetricPlugin : IDisposable` (API 1.1)

A source of metrics. Created once at start, disposed at exit.

| Member | Meaning |
|---|---|
| `string Id` | Stable identifier, unique within the plugin (stored in layouts with each metric). |
| `string DisplayName` | Name in pickers. |
| `void Start(IPluginContext)` | Called once on the UI thread, before the first read: start producing values in the background. |
| `IReadOnlyList<PluginMetric> Metrics` | The metrics offered now (sampling thread). The same instance until the list changes. |
| `bool TryRead(IReadOnlyList<PluginMetric>, Span<double>)` | Writes the latest values in the list's order, NaN when unknown (sampling thread, every sample: must not block). False if the list is stale. |

### `PluginMetric`

`sealed record PluginMetric(string Id, string Name, string ShortName, PluginMetricUnit Unit, string Group)`: `Name` for
legends and pickers ("RTX 4070 Ti GPU Core"), `ShortName` within its `Group` ("GPU Core" in "NVIDIA GeForce RTX 4070 Ti").

`PluginMetricUnit`: `Count`, `Percent` (0..100), `Celsius`, `Rpm`, `Volts`, `Amperes`, `Watts`, `Megahertz`,
`Milliseconds`, `Bytes`, `BytesPerSecond`, `PerSecond`.

### `IPluginContext`

| Member | Meaning |
|---|---|
| `string DataDirectory` | The plugin's folder for its own files (shared with its widgets). |
| `Version HostVersion` | Version of the running NockMon. |
| `IHostServices Host` | Notifications and links opened as the user (API 1.2). |

### `IHostServices` (API 1.2)

Callable from any thread.

| Member | Meaning |
|---|---|
| `bool Notify(string title, string message, NotificationLevel level = Info)` | A notification from NockMon's tray icon (title up to 63 characters, message up to 255). Clicking it shows NockMon. False when dropped: plugin notifications turned off, more than a few per minute from this plugin, or no notification area. |
| `bool OpenUrl(Uri url)` | Opens an http or https link in the user's browser, not elevated. False for another scheme, or when the shell couldn't take it. |

`NotificationLevel`: `Info`, `Warning`, `Error` (the icon beside the notification).

### `PluginApi`

`PluginApi.Version`: the plugin API version the host implements (major.minor). 1.1 adds metric sources
(`IMetricPlugin`), 1.2 host services (`IHostServices`: notifications, links opened as the user); plugins built for an
earlier minor load unchanged. A plugin built against SDK 1.2 needs NockMon 1.3 or later.

## How it works

- **Manifest**: at build, the SDK writes `nockmon-plugin.json` next to the assembly: id (`PackageId`), version,
  assembly, plugin API version, title, description, authors, project URL.
- **Versioning**: the host loads plugins built against the same major version of the plugin API and a lower or equal
  minor. The API version is the SDK package's major.minor.
- **Install**: a package is extracted to `%ProgramData%\NockMon\<user SID>\Plugins\<id>\<version>\` (administrators
  only: plugins run as administrator, so nothing else may plant or change their files); updates and removals are
  applied at the next start, before anything loads.
- **Loading**: each plugin gets its own `AssemblyLoadContext`; the host's assemblies (SDK, Windows App SDK) are shared,
  the plugin's dependencies are its own.
