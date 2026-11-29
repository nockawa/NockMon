# User alerts — design

Status: proposal (2026-11-16). Nothing implemented.

Goal: the user defines conditions on any metric NockMon samples ("less than 3 % free on C:", "more than 50 GiB of
physical memory used", "CPU package above 90 °C for 30 s") and picks how each one is delivered (Windows notification,
in-app message, sound…).

## 1. Rule model (Core)

One alert = one condition on one series, with timing and delivery options. Any `SeriesRef` works, so every metric a
chart can show is alertable for free: system, core, process (by pattern), GPU, kernel object/pool/driver, folder, and
external sources (plugins, drive temperatures, network adapters, volumes).

```jsonc
{
  "id": "…guid…",
  "name": "C: almost full",
  "enabled": true,
  "source":    { "kind": "plugin", "plugin": "NockMon", "source": "volumes", "metric": "C:/free" },
  "reference": { "kind": "plugin", "plugin": "NockMon", "source": "volumes", "metric": "C:/total" }, // optional
  "condition": "below",          // above | below
  "threshold": 3,                // in the metric's unit, or % of reference when set
  "forSeconds": 10,              // must hold this long before firing (debounce spikes)
  "hysteresis": 0.5,             // clears only past threshold ± hysteresis (no flapping)
  "repeatMinutes": 0,            // re-notify while still firing; 0 = once per episode
  "notifyResolved": false,
  "severity": "warning",         // info | warning | critical: icon, sound, in-app color
  "channels": ["windows", "inApp"]
}
```

- **Reference series** covers the ratio cases without special metrics: free/total for "3 % left", used/limit for
  commit charge, a process' private bytes vs RAM… Without it, the threshold is absolute (stored in the metric's base
  unit: bytes, °C, logical CPUs; the editor enters GiB/MiB/% as the widgets show them).
- `above`/`below` only. No expressions, no AND/OR in v1: two alerts cover most needs, and a single condition keeps the
  editor, the agent tools and the evaluation trivial. Extensible later (`rate of change`, `absent`).
- Stored in `alerts.json` next to `settings.json` (per-user data folder), atomic write like layouts, versioned, repaired
  on load like `LayoutRepair` (unknown series kept, shown as "not loaded" like plugin series in layouts).

## 2. Evaluation (Core, `AlertEngine`)

- Driven by `SamplingEngine.Sampled` (already raised after each sample), on the sampling thread, inside the same read
  lock: one `HistoryStore.Read` of the latest value per series. Cost: a few µs per rule per second; no new timers, no
  extra probing. Sources sampled slower (volumes 5 s, drive temperatures 10 s, folders) simply hold their value.
- Per-rule state machine, clock injected (unit-testable without waiting):

  ```
  Normal ──condition true──▶ Pending ──held forSeconds──▶ Firing ──past hysteresis──▶ Normal
     ▲                          │                           │ (repeatMinutes: re-notify)
     └────condition false───────┘                           └─▶ "resolved" event if notifyResolved
  ```

- **Missing data** (USB drive unplugged, plugin not loaded; a process not running reads 0, as on charts): no transition; a firing alert stays
  firing until the series reports again and clears. No "metric missing" alert in v1.
- Output: `AlertEvent { Alert, Kind (Fired/Repeated/Resolved), Value, Reference, Time }`, raised off the sampling
  thread (queued to the dispatcher), so a slow channel never delays sampling.
- Global rate limit (e.g. 10 notifications/min) so a misconfigured rule can't spam the desktop.

## 3. Delivery channels (App)

`IAlertChannel.Deliver(AlertEvent)`; the dispatcher fans out to the rule's channels, each guarded (a failing channel is
logged, never fatal).

| Channel | v1 | Notes |
|---|---|---|
| **In-app** | yes | InfoBar on the board (severity colour) + an **Alerts log** (last ~500 events, persisted) reachable from the toolbar, with a badge while something is firing. Click → the alert's settings / a chart of its series around the event. |
| **Windows notification** | yes | Balloon through the existing `TrayIcon` (`Shell_NotifyIcon` + `NIF_INFO`), which Windows 10/11 turns into a toast in Action Center. Works from an elevated process (the tray already handles UIPI). Clicking it brings NockMon to front on the log. |
| **Sound** | yes | System sound per severity (`PlaySound` alias) or a user .wav. |
| **Run a program** | no (decision 4) | Runs **elevated**, as NockMon is: a real privilege concern (and not creatable by agents). If done, launch de-elevated through Explorer like `OpenFolder`, arguments with `{name}`, `{value}` placeholders. |
| **Webhook / HTTP** | no (decision 4) | Ntfy/Discord/Slack-style POST; needs secret storage (DPAPI). |
| **E-mail** | no | Webhooks cover it via a relay. |

Why not `AppNotificationManager` (WinAppSDK toasts): Microsoft documents app notifications as **unsupported for
elevated unpackaged apps** (WinAppSDK 1.1 limitation, never listed as lifted). NockMon is both. The tray balloon has no
such restriction and no package identity requirement; it loses buttons and rich layout, which alerts don't need.
To verify in a spike before relying on it: Focus Assist / Do Not Disturb behaviour, and how the balloon is attributed
(icon and "NockMon" title) on Windows 11.

## 4. UI

- **Alerts dialog** (toolbar button, next to Plugins): list with enable toggles, state (normal / pending / firing,
  current value), last fired; add, duplicate, delete.
- **Alert editor**: name; metric picker = the existing `SeriesEditor` (same picker charts use); optional "as a % of";
  condition + threshold in the metric's display unit; for/hysteresis/repeat; severity; channels; **Test** button
  (delivers a sample event through the selected channels).
- **Shortcuts**: "Create alert…" in the context menu of value/chart/drive-space widgets and process rows, prefilled
  with the series (drive space: free vs total, below 10 %).
- Optional later: widgets outline in the severity colour while one of their series has a firing alert.

## 5. Agents (MCP)

`list_alerts`, `get_alert_events` (history: "what fired last night?"), `add_alert` / `update_alert` / `remove_alert`.
Changes go through user review like layout edits (pending until the user accepts in NockMon). 

## 6. Phasing

1. **Core**: model, `alerts.json` store + repair, `AlertEngine` state machine, agent ids → `SeriesRef` reuse. Unit
   tests drive it with a fake clock and a `HistoryStore` (as the external-metrics tests do).
2. **App v1**: dispatcher, in-app InfoBar + log, tray balloon, sound, Alerts dialog + editor, Test button.
3. Widget/process shortcuts, MCP tools, docs.

## 7. Decisions (2026-11-16)

1. **Global**: alerts belong to the machine, not to a layout.
2. **Default hold time** (`forSeconds`): 0 s for slow sources (volumes, drive temperatures, folders: one reading is
   already a 5–60 s sample), 10 s for everything else (CPU, memory, rates, processes: ignores spikes). Editable.
3. **Processes**: the value is the **sum** over the processes matching the alert's name filter, as charts do
   (`ProcessSeries.Pattern`). A plain name (`chrome`) targets one application, wildcards and `;` alternatives several
   (`msedge*; chrome`). No per-instance alerts.
4. **Local channels only** for now: in-app, Windows notification (tray balloon), sound. Program and webhook channels
   are dropped from the plan.
## 8. Round 2 (2026-11-16)

- **Value modes** (`mode`): `Latest` (default), `Average` over `windowMinutes` (default 5), `Projected`: least-squares
  line through the last `windowMinutes` (default 30) read `horizonMinutes` ahead (default 60). Thresholds, hold,
  hysteresis and percentages apply unchanged to the computed value. No value until the samples cover 80 % of the window.
  The window is capped by the history's retention (about an hour by default).
- **Tray icon**: red border and a tooltip line while an alert fires.
- **Sound**: skipped over a full-screen game or app or a presentation (`SHQueryUserNotificationState`), except for
  critical alerts. That API doesn't report Do not disturb: the sound plays then.
