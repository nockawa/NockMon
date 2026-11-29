# User guide

[← README](../README.md)

- [The window](#the-window)
- [Layouts](#layouts)
- [Tabs (pages)](#tabs-pages)
- [Edit mode](#edit-mode)
- [Configuring widgets](#configuring-widgets)
- [Stacks](#stacks)
- [Compact mode](#compact-mode)
- [Tray icon and window behavior](#tray-icon-and-window-behavior)
- [Keyboard and mouse](#keyboard-and-mouse)
- [Settings](#settings)
- [Kernel events (ETW)](#kernel-events-etw)
- [Files](#files)

## The window

![The main window](images/overview.png)

The toolbar, left to right:

- **Layout picker**: the layout shown. Switching is instant; each layout remembers the tab it was on.
- **Manage**: new empty layout, duplicate, rename, add a tab, delete.
- **Edit**: enters edit mode (move, resize, add and remove widgets).
- **Plugins**: browse, install, update and develop [plugins](plugins.md).
- **AI agents**: the [MCP server](mcp.md) switches and how to connect an agent. The icon takes the accent color while an
  agent is connected.
- **Always on top**: keeps the window above other windows.
- **Settings**: CPU display, sample and scan intervals (see [Settings](#settings)).

Below the toolbar, the board: a grid of square cells (64 px plus a 4 px gap by default) that widgets snap to. The board
fills the window; widgets beyond the visible area are hidden until the window is large enough to show them.

Every widget explains itself: hover its title for a summary, click its `?` button to pin its full help. Column headers,
legend entries, value list labels and metric pickers have tooltips with the metric's meaning.

## Layouts

A layout is a named dashboard: its tabs, their widgets and the board settings. Make one per use: a gaming overlay, a
build machine view, a dashboard for the server you're debugging.

**Manage** menu:

| Item | Does |
|---|---|
| New empty layout… | Creates an empty layout and shows it. |
| Duplicate… | Copies the current layout under a new name. |
| Rename… | Renames the current layout. |
| Add tab… | Adds a page to the current layout. |
| Delete… | Deletes the current layout (after confirmation). |

Each layout is a JSON file in the `Layouts` folder (see [Files](#files)): you can back them up, copy them to another
machine, or share them. A layout that refers to a missing plugin keeps that widget's settings and shows what to
install.

## Tabs (pages)

A layout can have several pages. With more than one, a rail of icons appears on the left of the board (in edit mode it
is always shown, with a **+** to add a page).

- Click an icon, or use `Ctrl+Tab` / `Ctrl+Shift+Tab` / `Ctrl+1…9`, to switch pages.
- Hover an icon for the page name.
- Right-click an icon to **rename** it, **change its icon** (a searchable picker over the ~2900 Fluent UI System
  Icons), **duplicate**, **move** or **delete** it.
- Drag icons to reorder pages.
- In edit mode, drop a widget on a tab to move it to that page.

## Edit mode

![Edit mode](images/edit.png)

Click **Edit**. The toolbar switches to **Add widget**, **Done** and **Cancel**, and each widget gets handles:

- **Drag** a widget to move it. Widgets snap to the grid and can't overlap.
- **Drag the bottom-right corner** to resize. Each widget kind has a minimum size.
- **Gear**: configure the widget (see below).
- **Clone**: duplicates the widget into the first free spot.
- **Remove**: removes the widget.
- **Drop a widget onto another** to [stack](#stacks) them.
- **Add widget** lists every widget kind, plugin widgets included; the new widget goes to the first free spot.

**Done** saves the layout; **Cancel** reverts every change made since you clicked **Edit**. Layout management
(switching, creating, deleting layouts) waits until you leave edit mode.

When an AI agent changes a layout, NockMon enters edit mode the same way and shows which agent is editing: you review
its changes live and decide with **Done** or **Cancel**.

## Configuring widgets

The gear opens the widget's editor: a title (leave it empty for an automatic one), then the options of its kind. The
editor starts with the widget's documentation, and every metric picker explains the metric selected.

![Chart editor](images/editor.png)

### Charts and values: series

Charts, values and value lists show *series*. A series is a metric of a source:

| Source | Target | Examples |
|---|---|---|
| **System** | the whole machine | CPU, memory, disk, network, DPC/ISR, context switches |
| **Logical CPU** | one logical processor, by index | usage, kernel time, frequency of CPU 5 |
| **Processes** | every process whose image name matches a pattern, summed | CPU of `chrome`, working set of `devenv;msbuild` |
| **Kernel object** | an object type | `Token` objects, `File` handles |
| **Sensors and plugins** | a group, then a metric | Drive temperatures (built in), and the metrics of plugins such as [Hardware sensors](../samples/HardwareSensors.NockMon): CPU and motherboard temperatures, fans, voltages |
| **GPU** | an adapter | utilization, an engine (`Compute*`), dedicated memory, temperature |

All series of a chart must share a unit (you can't mix bytes and percents). A chart can be **stacked**, for parts of a
whole: user plus kernel CPU, or several processes. Each series can have its own label and color.

**Name patterns** (process series, filters): `*` and `?` wildcards, `;` between alternatives, case-insensitive. A name
without a wildcard also matches with `.exe`: `devenv; chrome*` matches `devenv.exe` and every `chrome…` process.

NockMon records the chartable metrics of every process, per image name, at the process scan rate (2 s): a chart you
add now already shows the past hour of the processes you pick. From then on, the processes it uses are *watched*:
NockMon keeps a handle on every matching process and samples them at the fast rate (0.5 s). A process series sums
whatever matching instances exist at each moment, so it keeps going across restarts of the application.

See [Widgets and metrics](widgets.md) for every option and metric.

## Stacks

A stack holds several widgets in the same area and shows one at a time: a gauge cycling through disk, network and GPU,
or alternative views of the same thing.

- **Create**: in edit mode, drop a widget onto another.
- **Navigate**: the edge arrows, the dots, the mouse wheel over the dots or arrows, or `Ctrl+wheel` anywhere on the
  stack.
- **Auto-cycle**: set an interval in the stack's editor; cycling pauses while the pointer is over the stack.
- **Unstack**: in edit mode, the unstack button moves the shown widget out to a free spot.
- The stack's editor reorders, removes and edits its items.

## Alerts

The bell in the toolbar opens the alerts. The bell turns red while one is firing, and the tray icon gets a red border.

An alert watches one metric for the whole machine (not per layout): any series a chart can show, plugins' included. The
value is the metric's latest sample, or that sample **as a percentage of another metric**: a drive's free space of its
capacity ("C: below 10 %"), available memory of the total physical memory.

| Setting | Meaning |
|---|---|
| Metric | Picked like a chart series. For processes, the sum over every process matching the name pattern; a plain name (`chrome`) is one application. |
| As a percentage of | Optional second metric: the threshold is then a percentage (0–100). |
| Compare | **The latest value**; **the average over** a window (sustained load, not spikes; default 5 min); or **where the trend leads in** some minutes: a straight line through the window's samples (default 30 min), read that far ahead. "C: full within 3 hours" is free space, below 0, 180 minutes ahead. A window the history doesn't cover for 80 % yet gives no value; the history holds an hour by default (Settings), so a longer window never fires. |
| Above / below, threshold | In the metric's unit (GiB, MiB, % of total or logical CPUs, °C…); changing the unit converts the number. |
| Clears past the threshold by | The alert ends once the value is back this far past the threshold. Empty: 5 % of the threshold. |
| For at least | How long the condition must hold before the alert fires. Default 10 s; 0 for disk space, drive temperatures and folders. |
| Repeat every | Notify again every N minutes while it keeps firing; 0 = once per episode. |
| Notify when back to normal | Also notify when the alert clears. |
| Severity | Info, warning or critical: the notification's icon, the sound, the in-app color. |
| Channels | **In-app** (a bar on the board and the log), **Windows notification** (the notification center; Do not disturb holds it; click it to open the alerts), **Sound** (the Windows sound of the severity; none over a full-screen game or app or a presentation, except for critical alerts; Do not disturb holds the notification, not this sound). |

**Test** delivers a sample through the selected channels with the current value. At most 10 notifications and sounds a
minute: beyond, alerts only go to the log. A process that isn't running counts as 0, as on charts. A value that can't be read (drive unplugged, plugin not loaded) changes
nothing. **Recent alerts**, under the list, keeps the last 500.

Right-click a value, chart, value list or drive space widget (outside edit mode), or a process row, and pick **Create
alert** to start from what it shows: space and memory become "below 10 % free", other metrics "above the current value".

AI agents with changes allowed can list, add, change and remove alerts; the message bar says what they did, with an undo.

## Compact mode

![Compact mode](images/compact.png)

Compact mode hides the toolbar, the title bar and the tab rail: only the board remains, in a resizable border. It's
made for a small always-on-top monitor in a corner of the screen.

- **Enter / leave**: double-click the board, or **Compact mode** in the tray menu. `Esc` also leaves.
- **Move**: drag the window from anywhere on the board.
- **Switch pages**: `Ctrl+Tab` / `Ctrl+1…9` still work.
- Normal and compact mode each remember their own window position and size. The first time, compact mode keeps the
  window where it is.

## Tray icon and window behavior

NockMon has a notification area icon. Its menu:

| Item | Does |
|---|---|
| Show | Brings the window back. |
| Always on top | Same as the toolbar button. |
| Compact mode | Toggles compact mode. |
| Close button hides to tray | When checked, closing the window hides it; NockMon keeps sampling. |
| Exit | Quits NockMon. |

NockMon is single-instance: starting it again (`nockmon`, a shortcut) shows the running window instead.

The window position, size and maximized state are restored at start.

## Keyboard and mouse

| Input | Action |
|---|---|
| `Ctrl+Tab` / `Ctrl+Shift+Tab` | Next / previous page |
| `Ctrl+1` … `Ctrl+9` | Page 1 to 9 |
| Double-click the board | Toggle compact mode (outside edit mode) |
| `Esc` | Leave compact mode |
| Drag the board (compact mode) | Move the window |
| `Ctrl+wheel` over a stack | Previous / next widget of the stack |
| Click a table column header | Sort by it; click again to reverse |

## Settings

The toolbar's gear:

| Setting | Values | Meaning |
|---|---|---|
| **CPU values** | % of total, Logical CPUs used | `% of total`: 100 % = every logical processor busy (like Task Manager). `Logical CPUs`: 1.00 = one logical processor fully busy, the natural unit to spot a single-threaded bottleneck. |
| **Sample interval** | 250 ms to 5 s (default 500 ms) | System metrics, per-CPU graphs and watched processes. |
| **Process scan interval** | 1 to 10 s (default 2 s) | Full process scan: process tables and the history of unwatched processes. |

Changing an interval clears the history.

A few more settings live only in `settings.json` (edit it while NockMon is closed):

| Key | Default | Meaning |
|---|---|---|
| `historyMinutes` | `60` | How much history is kept, in minutes. Memory grows with it. |
| `closeToTray` | `true` | Same as the tray menu item. |
| `pluginSources` | nuget.org | Feeds and folders the Plugins dialog lists. |

## Kernel events (ETW)

Drivers, DPC/ISR latency, process events, per-process disk and network, system disk and network throughput, and the
.NET runtime metrics of .NET processes (GCs, pauses, managed heap, allocations, exceptions, lock contentions) come
from an event tracing (ETW) session. It needs administrator rights. NockMon uses a private session
(`NockMon-Kernel`), so it doesn't conflict with xperf, Process Monitor or other tools using the "NT Kernel Logger".

If the session can't start, a bar under the toolbar says why, and the affected widgets stay empty. Under very heavy
load the trace buffers can overflow: the same bar reports lost events, as the affected values may be under-reported for
that time.

## Files

Everything lives in `%ProgramData%\NockMon\<your user SID>`, a folder only administrators can change (NockMon runs
as administrator: a folder your other programs could write would let them plant code it then runs). Edit these files
from an elevated editor. Up to 1.1 they lived in `%LOCALAPPDATA%\NockMon`: 1.2 copies them over at first start and
renames the old folder `NockMon (moved to ProgramData)`. If `%ProgramData%\NockMon` exists but NockMon did not create it,
NockMon moves it aside (`NockMon.untrusted-<date>`), starts with a new one, and tells you.

| Path | Contents |
|---|---|
| `settings.json` | Settings, window placements, the active layout. |
| `Layouts\<name>.json` | One file per layout. |
| `alerts.json` | The alerts. |
| `alerts-log.json` | The last 500 alerts delivered. |
| `Plugins\` | Installed plugins, one folder per plugin and version. |
| `PluginData\<plugin id>\` | Plugins' own files (caches, state). |

Files are written atomically (a crash never leaves a truncated file). The history is kept in memory only.

The environment variable `NOCKMON_DATA_DIR` points a Debug build (or a non-elevated one) at another folder: handy for
testing layouts or keeping separate profiles. Release builds running elevated ignore it, since any program could set it.
