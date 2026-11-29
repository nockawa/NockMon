# Persistent history: design

Status: proposal, nothing implemented. This merges three research passes:
- a map of the current code (file:line references below are to the code as of `9e3aaca` plus the uncommitted work);
- a storage engine design;
- a product and UX design.

A **[pick]** marks a recommendation. Every open question is in §11, with its options. Numbers marked *est.* are estimates to measure with a prototype.

---

## 1. Goal and non-goals

**Goal:** keep everything NockMon samples for days to a year, compressed, in an embedded SQLite database. The UI, alerts and agents (MCP) then see past the one hour held in memory, and that hour survives a restart.

**Non-goals:**
- **No server and no network.** NockMon doesn't export to InfluxDB or Prometheus.
- **No per-PID history.** History stays per image name, as today.
- **No percentiles above raw resolution.**
- **No custom file format.**

**Hard constraints:**
- The sampling thread never touches the disk.
- The memory budget grows by at most about 20 MB.
- Lossless by default.
- The data stays in the admin-only folder.
- Light on dependencies: no native binary shipped.

---

## 2. Where we start from (facts)

| Area | Today |
|---|---|
| **Sampling** | A dedicated "NockMon sampler" thread with two clocks (`SamplingEngine.cs:157, 173-272`).<br>• **Fast clock, every 500 ms:** system (~41–47), cores (7 × logical processors), GPU metrics and engines, watched process patterns, folders, plugins and external sources. External sources include volumes (5 s), drive temperatures (10 s) and network (1 s), all re-sampled at every sample.<br>• **Scan clock, every 2 s:** process image names × 22 fields, and object types × 2. |
| **Series count** | About 600 fast-clock series and about 5,600–7,000 scan-clock series. Most per-name series are almost always 0. |
| **Memory store** | `HistoryStore` with dense rings (fast clock) and `SparseRing` (names, 64-slot pages). It is not thread-safe; the engine's `_lock` serializes all access. Capacity = retention ÷ interval (7,200 samples / 1,800 scans at defaults). `HistoryMinutes` defaults to 60 (max 1440) and has no UI. |
| **Absent vs zero** | **0 means absent** for names (`SparseRing.Add` ignores 0, `AppendScan` clears each slot first). NaN means missing for folders and plugins. Plugins hold their last value when NaN arrives. |
| **Lifecycle** | `Configure` (interval change) and a core-count change **erase** the history (`SamplingEngine.cs:123-135, 257`). On logoff or shutdown, WM_ENDSESSION saves only placement and settings, and **no `Shutdown` runs** (`MainWindow.xaml.cs:72-76`). |
| **Two time models** | **Charts and MCP use sample index × interval:** `SeriesData.SamplesFor` and `MonitorQueries.ToWindow`. **Alerts use timestamps** (`AlertEngine.WindowReader`). After a sleep or an interval change, the index-based windows are wrong. |
| **Not historized** | Process events: in-memory queue capped at 500 (`EtwKernelMonitor.cs:29`). Drivers and pool tags: current value only. |
| **Storage location** | `%ProgramData%\NockMon\<SID>`, with a protected access list: Admins and SYSTEM get full control (`AppPaths.cs`, `SecureFolder`). |
| **Alerts** | Windows up to 1,440 minutes are accepted, but they need 80 % coverage. With 60 minutes of history, any window over about 48 minutes **never fires**. |
| **Docs bug** | `docs/mcp.md:21` claims drivers and pool tags have history. They don't. |

---

## 3. What the user can configure

A new **History** section in the Settings flyout, plus a **History…** dialog for the rare actions. These settings are global, not per layout.

| Setting | Default | Range | Exposure |
|---|---|---|---|
| Record history to disk | **On** | on/off | UI |
| Retention preset | **Default:** raw 24 h, 1 min 14 d, 1 h 1 y. **Light:** raw 6 h, 1 min 7 d, 1 h 90 d. **Long:** raw 48 h, 1 min 30 d, 1 h 2 y. | preset | UI |
| Per-tier retention | from the preset | raw 6 h–7 d, 1 min 1–90 d, 1 h 30 d–5 y | settings.json only |
| Disk cap | **2 GB** | 256 MB–50 GB | UI. A soft limit checked after each flush. Eviction removes raw data first, then 1 min, then 1 h. |
| Record per-process history | On | on/off | UI. This is most of the volume and most of the privacy exposure. |
| Usage readout | — | read-only | UI: size and oldest timestamp per tier, plus the gaps |
| Clear history… | — | last hour / today / before a date / all | UI. The dialog also shows the database path. |
| Excluded process patterns | empty | the chart pattern syntax | UI, phase 3 |
| Persist process command lines | **Off** | on/off | UI, phase 3. Raw tier only, never rolled up. |
| Pause recording | — | 1 h / until resumed | tray menu, phase 3 |

**Not exposed (with reasons):**
- **Storage location:** an elevated writer plus a user-chosen path invites junction redirection. At most, an admin-only settings.json key, validated with `SecureFolder.IsSecured`.
- **Raw resolution:** it follows the sample and scan intervals. A third clock would bring nothing.
- **Compression and lossy precision:** internal. Lossless by default; see Q4.
- **Flush period, block size, per-plugin switches:** internal. Plugins are excluded, if ever needed, through the pattern mechanism.
- **`historyMinutes`** (the memory ring) stays a hidden knob. With the database, there's no reason to grow memory, so `MaxHistoryMinutes` can come back down.

---

## 4. New capabilities

### MCP (agents)
- **Absolute ranges:** `get_metric_history`, `get_top_processes`, `get_process` and `get_kernel_activity` accept `from`/`to`, ISO in local time. `minutes`/`endMinutesAgo` stay as well.
- **`resolution`:** `auto | raw | 1m | 1h`. Every response states which tier served it.
- **p95** is computed only from raw data. On coarser tiers it is `null`.
- **`get_overview.history`:** coverage per tier (oldest, newest), gaps over the last 7 days, size, whether per-process data and command lines are recorded, and the writer's health. The server instructions change from "about an hour of history" to "get_overview gives the coverage".
- **`compare_periods(rangeA, rangeB, count)`** (phase 3): the system metrics with the largest relative change, plus processes that appeared, vanished or grew. That is "what changed since yesterday" in one call.
- **`get_process_events`** gains `from`/`to` once events are persisted (phase 3).
- **Agents cannot clear history**, even with changes allowed. Destructive actions on forensic data stay in the UI.

### UI
- **Time travel for the whole board:** a history bar with **Live** and a date and time scrubber, opened by scrolling on a chart or from a ⏱ toolbar button.
  - Every time-series widget aligns its *end* on the chosen moment and keeps its own `WindowSeconds`.
  - Ranges are per board, not per widget (see Q8).
- **Chart gestures:** dragging a range zooms the board temporarily, the wheel pans, and a double-click goes back to the configured span.
- **Automatic tier selection** by points per pixel. Tiers ≥ 1 draw the average with a min/max envelope; the renderer already has `_envelope`.
- **Gaps** (NockMon off, sleep, pause) are drawn as breaks, never interpolated.
- **Tables in the past:** in past mode, the process table and the object types table rank by the average over the visible range.
- **Markers:** alerts fired or resolved and gaps first, then process starts and exits for the chart's patterns.
- **"Compare to"** yesterday, last week or a custom time (phase 3): a ghost series in the same colour, dashed.
- **No separate history browser.** Time travel on the existing board plays that role.

### Alerts
- Average/Projected windows up to 24 h, served from the 1-minute tier beyond the memory ring.
- **No "unusual for this hour" baselines in v1** (see Q14).

### Export
- **CSV** of the visible series over the visible range, from the chart's context menu (phase 3).
- **No Parquet** (see Q15).

---

## 5. What changes and improves

| Before | After |
|---|---|
| A restart leaves the charts empty for an hour. | The memory ring is refilled from the database in the background. The last hour shows within about 1 s of the board appearing. |
| Changing the interval erases the history. | Only the memory ring resets, then it refills. Chunks carry their own timestamps. |
| Alert windows over about 48 minutes never fire. | Up to 24 h, with a value as soon as the store covers 80 % of the window, even right after a restart. |
| Agents see one hour back. | Agents see yesterday and last week, and can correlate `get_alert_events` with the metrics at that time. |
| Folder growth only over 1 h. | Over several days. |
| Two time models. | Everything is timestamp-based (phase 0). |
| Logoff or shutdown loses everything not saved. | A flush runs on WM_ENDSESSION. |

**Must not change:**
- The 0.5 s sampling cadence and its p99 duration.
- The privacy defaults (agent switches, command-line gating).
- Layout JSON stays free of history.
- Nothing goes to the network.

---

## 6. Architecture

```
 sampler thread ── AppendSample/AppendScan ──► HistoryStore (RAM rings, ~1 h, authoritative for recent)
                                                    ▲ copy under _lock (≤ 1 ms, batches of ~500 series)
 HistoryWriter thread (BelowNormal) ────────────────┘
   every 60 s : segment flush (cheap encoding) ──► SQLite (WAL)  history.db
   every 10 min: block close (Brotli) + 1-min rollup from RAM
   every 7 d  : 1-h rollup from the 1-min tier on disk
   hourly     : retention + cap + (rarely) incremental_vacuum
 readers (UI bg task, MCP, alert cache) ── IHistoryQuery ── merges RAM + disk tiers
```

- **The rings are the buffer.** The writer *pulls* from them, so there's no queue and the sampler never waits.
  - If the writer falls behind by more than 50 % of ring capacity, it records a gap, skips ahead and raises a health flag.
- **The sampling thread never reads the disk.** Alerts with windows longer than the ring read a per-rule aggregate cache, which the writer refreshes after each flush.

---

## 7. Storage engine

### 7.1 SQLite binding
- **Packages:** `Microsoft.Data.Sqlite.Core` + `SQLitePCLRaw.core` + `SQLitePCLRaw.provider.winsqlite3`, then `SQLitePCL.raw.SetProvider(new SQLite3Provider_winsqlite3())` at startup.
  - This uses `winsqlite3.dll`, which ships with Windows (3.53.4 on this machine), so **no native binary is shipped**.
  - **Don't use `bundle_winsqlite3`.** It is frozen at 2.1.11 and was removed in SQLitePCLRaw 3.0, and a bundle can override the provider. The provider package itself is still supported.
- **Version gate:** the minimum Windows version is 10.0.19041, where winsqlite3 ranges from about 3.23 to 3.43.
  - So: no STRICT, no RETURNING, no UPSERT.
  - At startup, `sqlite_version() >= 3.22`; otherwise persistence is turned off with a message.
  - **ARM64 is not verified** (Q17).
- **Security:**
  - Open with `SQLITE_OPEN_NOFOLLOW`, and check that `History\` is not a reparse point.
  - Extensions off.
  - The WAL and SHM files inherit the protected access list.
- **Trimming/AOT:** irrelevant (NockMon publishes neither). Stick to plain commands and readers anyway.

### 7.2 Pragmas
- **Once, before creating any table:** `page_size=8192`, `auto_vacuum=INCREMENTAL`.
- **On every open:** `journal_mode=WAL`, `synchronous=FULL`, `journal_size_limit=8 MB`, `wal_autocheckpoint=1000`, `cache_size=-4096` (writer; readers use −2048), `temp_store=MEMORY`, `busy_timeout=5000`.
- **Why `synchronous=FULL`:** in WAL mode, NORMAL can lose commits on a power cut or an OS crash. A blue screen is exactly when the last minutes matter, and one flush to disk per minute costs nothing (Q3).

### 7.3 Schema
```sql
CREATE TABLE meta(key TEXT PRIMARY KEY, value) WITHOUT ROWID;     -- versions, watermarks flushed_ms[clock], rolled_ms[tier]
CREATE TABLE family(id INTEGER PRIMARY KEY, name TEXT NOT NULL UNIQUE);   -- 'proc.Cpu', 'core.Usage', 'plugin.<p>.<s>'…
CREATE TABLE series(
  id INTEGER PRIMARY KEY, key TEXT NOT NULL UNIQUE,  -- canonical, lowercase, enum NAMES: 'proc/chrome.exe/Cpu', 'core/Usage/12', 'plugin/<p>/<s>/<m>', 'watch/<pattern>/<field>'
  family INTEGER NOT NULL, clock INTEGER NOT NULL,   -- 0 sample, 1 scan
  fill INTEGER NOT NULL,                             -- 0 zero (names, object types), 1 missing (folders), 2 hold (plugins)
  agg INTEGER NOT NULL,                              -- 0 sum-combinable, 1 peak (GcPauseMax)
  unit TEXT NOT NULL, display TEXT,                  -- name/shortName: plugin metrics stay readable while the plugin is absent
  first_ms INTEGER NOT NULL, last_ms INTEGER NOT NULL);
CREATE INDEX series_family ON series(family);
CREATE TABLE timeline(clock INTEGER, tier INTEGER, start INTEGER, n INTEGER, data BLOB NOT NULL,
  PRIMARY KEY(clock, tier, start)) WITHOUT ROWID;
CREATE TABLE chunk(tier INTEGER, family INTEGER, start INTEGER, series INTEGER,
  n INTEGER, cnt INTEGER, min REAL, max REAL, sum REAL,
  blob INTEGER,                                      -- NULL ⇒ constant chunk (value = min)
  PRIMARY KEY(tier, family, start, series)) WITHOUT ROWID;  -- ~45-byte rows
CREATE TABLE blob(id INTEGER PRIMARY KEY, data BLOB NOT NULL);   -- append-only
```
- **Small stats rows are kept apart from the blobs.** SQLite advises keeping rows of a WITHOUT ROWID table under about 1/20 of a page.
- **Key order is time-major, `(tier, family, start, series)`:**
  - A commit dirties about 40 index leaves (one per family), not about 2,000 (one per series).
  - Top-N becomes a contiguous range scan.
- **Versioning:**
  - `PRAGMA user_version` holds the schema version.
  - Migrations are forward-only and defined in code, one transaction each.
  - The codec version sits in each blob's header byte, so changing the codec never needs a migration, and readers keep every old codec.
  - A database written by a **newer** NockMon is left untouched and persistence is turned off.
- **Catalog:**
  - A row is created lazily, on the first non-zero chunk.
  - A row is removed once its `last_ms` is older than the longest retention.
  - Keys are lowercase; the original casing goes in `display`.

### 7.4 Blocks and byte formats
- **UTC-aligned blocks:**
  - Tier 0: 10 min (1,200 fast values, 300 scan values).
  - Tier 1 (1-minute buckets): 6 h (360 buckets).
  - Tier 2 (1-hour buckets): 7 days (168 buckets).
  - Every chunk fits in a single page once compressed.
- **Timeline** (one per clock, shared by every series):
  - Tier 0: `ver | count | t0 | Δ1 | zigzag ΔΔ…`. Timestamps are UTC milliseconds, about 1 byte per sample.
  - Tier ≥ 1: `samples_covered` per bucket. This tells "NockMon was off" apart from "the value was 0".
- **Chunk blob:**
  - **Byte 0:**
    - the encoding: `XorPlanes32` (XOR with the previous value, then 4 byte planes), `IntDelta` (zigzag varints when every value is an integer: handles, threads, bytes) or `Rollup`;
    - a `HAS_BITMAP` flag;
    - the compressor: none, Brotli, or zstd later.
  - **Byte 1:** mantissa bits kept (23 = lossless).
  - Then `offset, n`, followed by the compressed region: an optional bitmap, then the planes.
  - **Rollup:** min and max as f32 planes, sum as f64 XOR planes, count as varint deltas.
- **Missing values** (hybrid, no NaN in the data):
  1. NockMon not running: a gap in the timeline, costing nothing per series.
  2. Zero-fill kinds (names, object types): no row means all zeros. This removes about 80 % of rows *est.*
  3. Missing and hold kinds: `offset/n` cover a series that starts or stops mid-block, and the bitmap is used only for gaps inside that span.
- **Required ring change:**
  - `SparseRing` gets a `ulong` presence mask per 64-slot page.
  - `ExternalRing` records presence instead of holding the last value; "hold" becomes a read-time fill policy.
  - This fixes the 0-as-absent ambiguity without changing what users see.
- **Compressor: Brotli** (built in, no dependency). Quality 5, window 16, so no 4 MB encoder state. Zstd can come later as codec 2 (Q5).

### 7.5 Write path
- **Every 60 s, segment flush.**
  - Under `_lock`, the writer copies the samples and scans added since each clock's watermark into pooled buffers.
  - Outside the lock, it encodes with XorPlanes or IntDelta, no general compressor.
  - One transaction holds the timeline, chunks, blobs and watermarks.
- **Every 10 min, block close.**
  - The writer rebuilds the full chunks **from the memory ring** with Brotli.
  - In one transaction, it inserts them and deletes that block's segments.
  - Segments left behind by a crash stay valid as they are.
- **Errors:**
  - `SQLITE_BUSY`: retry on the next cycle, since the data stays in the rings.
  - `SQLITE_FULL`: roll back, enter degraded mode, apply retention aggressively, retry every 5 minutes, and notify the user.
  - `SQLITE_CORRUPT` or `NOTADB`: close, rename to `history.corrupt-<ts>.db` (keeping only the latest), start a fresh database, and notify the user. `quick_check` runs in the background after startup.
- **Free disk space:** pause writing when the volume has under 1 GB or 2 % free, and resume automatically. A monitor must not be what fills C:.
- **Normal shutdown** (`App.Shutdown`, after the engine stops) and **WM_ENDSESSION:** a final flush with a 2 s deadline, then `PRAGMA optimize`.
- **After a crash** (`CrashRestart`): no flush from a suspect process. The data comes back up to the last commit.
- **Loss bound:** at most 60 s plus one sample, whether from a kill, a native crash or a blue screen.

### 7.6 Rollups and retention
- **Tier 1:** at each block close, the 1-minute buckets are computed **from memory** into a 6-hour accumulator, written when the 6-hour block closes. At startup, any missing part is rebuilt from tier 0 on disk.
- **Tier 2:** every 7 days, combined from tier 1 on disk:
  - min of mins, max of maxes;
  - sum accumulated in float64, plus counts;
  - coverage, for less than 1 s of CPU per week *est.*
- **What a bucket means:**
  - For zero-fill series, average = sum ÷ coverage.
  - For missing-fill series, average = sum ÷ count of values actually present.
- **Retention, hourly, per tier:** `DELETE FROM blob WHERE id IN (SELECT blob FROM chunk WHERE tier=? AND start<?)`, then the same delete on `chunk` and `timeline`, then the catalog.
  - In steady state, SQLite reuses the freed pages.
  - `incremental_vacuum(2048)` runs only when `freelist_count` exceeds 10 % of the pages, e.g. after retention is reduced.
- **Cap:** after each flush, if the cap is exceeded, the oldest tier 0 is cut first.

### 7.7 Read path
```csharp
public interface IHistoryQuery   // NockMon.Core.History; thread-safe; pooled read connections (WAL: readers never block the writer)
{
    HistoryCoverage Coverage { get; }
    int ReadBuckets(SeriesRef s, DateTime fromUtc, DateTime toUtc, TimeSpan resolution, Span<Bucket> dst);
    int ReadPoints(SeriesRef s, DateTime fromUtc, DateTime toUtc, Span<DateTime> t, Span<float> v);
    Summary Summarize(SeriesRef s, DateTime fromUtc, DateTime toUtc);        // min/max/avg/count
    void TopProcesses(ProcessField f, DateTime fromUtc, DateTime toUtc, int n, RankBy by, List<NameAggregate> dst);
}
public readonly record struct Bucket(DateTime Start, float Min, float Max, double Sum, int Count, int Covered);
```
- **Planner:**
  - Memory is authoritative from the oldest timestamp in the ring onward.
  - Before that, the query uses the coarsest tier whose buckets are no larger than the requested resolution.
  - Parts not yet rolled up are aggregated on the fly.
- **Summaries:** the stats columns cover the interior chunks; only the 2 edge chunks are decoded.
- **Top-N without decompressing anything:**
  - `SELECT series, SUM(sum), MAX(max) FROM chunk WHERE tier=? AND family=? AND start BETWEEN … GROUP BY series`;
  - the edges are refined by decoding only about 3N candidates.
- **Pattern series** (`ProcessSeries`, GPU engines) expand against the catalog.
  - Sum and average are exact; min and max of a multi-name sum on tiers ≥ 1 are only bounds.
  - **So watched patterns are persisted as their own `watch/...` series.**
- **Cache:** an LRU of decoded chunks, 4 MB, keyed by (series, tier, start). Sealed chunks are immutable.

---

## 8. Size, CPU, memory (*est.*, 500 ms / 2 s, 32 logical processors)

| Tier | Per day | Default retention | Total |
|---|---|---|---|
| 0 (raw) | 130–250 MB (0.8–1.5 bytes per value, lossless) | 24 h | 0.13–0.25 GB |
| 1 (1 min) | 22–30 MB | 14 d | 0.3–0.4 GB |
| 2 (1 h) | ~0.6 MB | 1 y | ~0.23 GB |
| **Total** | | | **≈ 0.7–0.9 GB**, under the 2 GB cap |

- **The Long preset** (1 min kept for 30 days) adds about 0.5 GB.
- **A 1 s sample interval** halves tier 0.
- **SSD writes:** about 0.5–1 GB per day, which is negligible.
- **CPU:**
  - per minute: copy under 1 ms, encoding 1–3 ms, about 2,100 inserts ≈ 20 ms, one flush to disk 1–5 ms;
  - per 10 minutes: Brotli 50–100 ms;
  - average about 0.05–0.1 % of one core.
- **Memory:** SQLite cache 8 MB, LRU 4 MB, buffers about 1 MB, catalog about 1 MB: **12–16 MB**. Flush batches of about 500 series keep the transient peaks under about 5 MB.
- **A 30-minute prototype on real data** must confirm the bytes per value before the defaults are frozen.

---

## 9. Implementation plan

### Phase 0: prerequisites (no visible change)
1. **A single time model.**
   - `SeriesData.SamplesFor`, `MonitorQueries.ToWindow` and `SampleTimes` move to time ranges, read through `ReadTimestamps`. Alerts already work this way.
   - Fixes the wrong windows after a sleep or an interval change.
2. **Presence in the rings.**
   - A presence mask on `SparseRing`.
   - `ExternalRing` with presence.
   - "Hold" becomes a read-time fill policy.
   - Behaviour unchanged; the existing `HistoryStoreTests`, `ExternalMetricsTests`, `FolderTests` and `AlertTests` must pass as they are.
3. **Export cursors on `HistoryStore`:** `TotalSamples`/`TotalScans`, and the series created or removed since a cursor (`_names`, `_watched`, `_folders`, `_external`, `_gpus`, `_objectTypes`).
4. **A persistent catalog** for plugin and external metric names and units. `ExternalMetricCatalog` today lasts only one session.
5. **Docs:** fix `docs/mcp.md:21` (drivers and pool tags have no history).

### Phase 1: persistence and agents
- **New code in `src/NockMon.Core/History/Persistence/`:**
  - `HistoryDb`: open, pragmas, migrations, recovery;
  - `ChunkCodec` and `TimelineCodec`;
  - `HistoryWriter`: thread, segments, blocks, rollups, retention, cap;
  - `HistoryQuery`, which implements `IHistoryQuery`.
- **Wiring:**
  - open after `AppPaths.Prepare` / in `App.OnLaunched`, off the UI thread;
  - flush in `App.Shutdown` and on WM_ENDSESSION;
  - refill the memory ring at startup;
  - interval changes no longer lose the past.
- **Settings:** the essential ones from §3, plus the usage readout and Clear.
- **MCP:** `from`/`to`/`resolution`, the tier in each response, `get_overview.history`, and the server instructions.
- **Alerts:** windows up to 24 h through the aggregate cache.
- **Docs:** README:19/143/184, user-guide:147/216/222/254, widgets:22, mcp:20-21, plugins:168, building:128-130, ALERTS.md:118, Docs.Alerts.cs:11, Docs.Widgets.cs:36/80, MonitorTools.cs:20-21, AlertTools.cs:50-51.
- **Size:** about 900–1,100 lines of C# *est.*, excluding the UI.

### Phase 2: time travel in the UI
- The history bar.
- Chart zoom and pan.
- Automatic tier selection with the envelope.
- Gaps.
- Tables over a past range.
- Alert markers.
- Background reads from `IHistoryQuery`.

### Phase 3: long range and analysis
- Persisted process events, with command lines opt-in and kept in raw only.
- "Compare to".
- `compare_periods`.
- CSV export.
- Excluded patterns.
- Pause.

### Tests (NockMon.Core.Tests, xunit v3, seeded loops)
- **Codecs:** bit-exact round trip covering ±0, subnormals, ±Inf, integer boundaries (2^23, 2^24, 2^31, 2^53), constant chunks, all-absent chunks, random bitmaps, n = 1 and maximum n. Plus the lossy bound and a timeline with jitter, large gaps and backward jumps.
- **Rollups:** min, max and count exact; the sum within 1e−12 relative between rollup∘rollup and a direct rollup; bucket alignment.
- **Merge:** memory + disk equals memory alone over the hour where they overlap.
- **Faults:**
  - `IFaultPoint` between steps, then reopen: no duplicates, no gap beyond the bound, consistent watermarks;
  - disk full simulated with `max_page_count`;
  - a garbage header gives renaming plus a new database;
  - a newer `user_version` leaves the file untouched.
- **Rings:** the presence mask; the existing behaviour preserved.

---

## 10. Acceptance criteria

| # | Criterion | Phase |
|---|---|---|
| AC1 | Private memory ≤ +20 MB after 24 h, compared with persistence off. | 1 |
| AC2 | Sampler: p99 sample duration ≤ baseline +0.3 ms (or +5 %). Writer: lock held ≤ 1 ms p99. | 1 |
| AC3 | Segment flush ≤ 50 ms p99, block close ≤ 250 ms, writer ≤ 0.1 % of one core on average. | 1 |
| AC4 | A kill, or a power cut in a VM, loses ≤ 60 s + 1 sample. | 1 |
| AC5 | Reference machine at defaults: tier 0 ≤ 250 MB/day, tier 1 ≤ 30 MB/day, tier 2 ≤ 1 MB/day. With a 256 MB cap under 48 h of synthetic load, the file stays ≤ cap + 10 % and the oldest raw data goes first. | 1 |
| AC6 | Exit then restart: a 5-minute chart is continuous, with a gap exactly the length of the downtime, and the last hour is visible ≤ 1 s after the board appears. | 1 |
| AC7 | Changing the interval no longer loses the stored history. | 1 |
| AC8 | An agent asking for "CPU yesterday 14:00–15:00" gets 1-minute data, with the tier stated. `get_overview` reports the coverage. | 1 |
| AC9 | One series over 7 days at 1,000 buckets ≤ 20 ms cold, ≤ 5 ms warm. Top-10 over 7 days ≤ 50 ms. A summary ≤ 10 ms. | 1 |
| AC10 | Open + recovery ≤ 200 ms, off the UI thread. A corrupt database leaves the app working, the file renamed and the user notified. A database from a newer version stays untouched. | 1 |
| AC11 | Clear › All leaves a file under 1 MB. | 1 |
| AC12 | A 6-hour Average alert has a value right after a restart. | 1 |
| AC13 | Scrubbing to 3 days ago aligns every chart on the page in ≤ 200 ms. Drag-zooming over a spike makes the process table name the culprit. | 2 |
| AC14 | "Compare to yesterday" stays correct across a daylight-saving change. `compare_periods(last Monday, today)` finds a newly installed background process. The CSV opens in Excel with local times. | 3 |

---

## 11. Open questions: options, pick, why

**Q1. On by default?**
- Options: on; off; ask at first run.
- **[pick] On, 2 GB cap, a one-time info bar.**
- Why: history is valuable *after* the incident, so a default of off means it's never there when needed. The folder is admin-only, and the cap bounds the cost.

**Q2. Raw tier retention at 500 ms**
- Options: 48 h; 24 h; downsample raw data to 2 s on disk.
- **[pick] 24 h**, adjustable through the presets.
- Why: 130–250 MB/day. 48 h is the Long preset. Downsampling on disk would add a third clock.

**Q3. `synchronous`: NORMAL or FULL**
- Options: NORMAL, faster and can lose commits on a power cut; FULL.
- **[pick] FULL.**
- Why: one flush to disk per minute, negligible, and the last minutes before a blue screen are exactly the ones we want.

**Q4. Lossy compression by default?**
- Options: lossless; mantissa rounded to 10 bits (≤ 0.05 %); a choice per unit.
- **[pick] Lossless.** Lossy becomes possible per unit after measurement (byte 1 of the header already allows it).
- Why: the stored numbers must match what the UI and agents showed. Mostly-zero series already compress to a few bits.

**Q5. Compressor**
- Options: Brotli (built in); ZstdSharp (managed dependency); zstd built into .NET 11.
- **[pick] Brotli now; zstd later as codec 2.**
- Why: no dependency and the best ratio. Decode speed hardly matters, since top-N and summaries never decompress.

**Q6. Chunk length and crash loss**
- Options: 1-hour chunks (best ratio, up to 1 h lost); 10 minutes; 10-minute blocks plus 60 s segments.
- **[pick] 10-minute blocks plus 60 s segments.**
- Why: Brotli's ratio on the block, a 60 s loss bound, and segments that are just short chunks the reader handles the same way.

**Q7. Tier 1 retention**
- Options: 1 min for 30 days (~0.9 GB); 1 min for 14 days; 5 min for 30 days (~180 MB) as a fourth tier.
- **[pick] 14 days by default (30 in Long). No fourth tier.**
- Why: 1 h covers beyond that well enough, and a fourth tier adds a rollup to maintain.

**Q8. Time range per widget or per board**
- **[pick] Per board.**
- Why: per-widget ranges desynchronize the charts and put a selector in every editor. Grafana took years to make per-panel time usable.

**Q9. What to store in rollups**
- Options: average only; avg/min/max/count; plus percentile sketches.
- **[pick] min/max/sum/count** (average = sum ÷ count).
- Why: values stay exact across tiers, and this is the shape `get_metric_history` already returns. A t-digest per bucket isn't worth it in v1.

**Q10. Pattern series on tiers ≥ 1**
- Options: accept inexact min/max; persist only the patterns used by layouts; persist every watched pattern.
- **[pick] Persist every watched pattern** as `watch/...` series.
- Why: they're already sampled on the fast clock and exist only while watched. The bound on the other patterns is documented.

**Q11. One file, or daily files for tier 0**
- Options: one `history.db`; a daily file attached with ATTACH (retention = delete the file).
- **[pick] One file in v1.**
- Why: simpler. Daily files are the fallback if measurements show fragmentation or vacuum costs.

**Q12. Wall clock going backwards (NTP, manual change)**
- Options: clamp to monotonic (t = max(t, last + 1 ms)); start a new segment; store a monotonic offset.
- **[pick] Clamp and log.**
- Why: block keys must never collide. Alerts already defend against a clock set back.

**Q13. Process events and command lines**
- **[pick] Persist events (phase 3). Command lines opt-in, raw retention only, never rolled up.**
- Why: exit codes and short-lived launchers are the most useful forensic data, and command lines the most sensitive (they can contain tokens).

**Q14. Alert baselines ("2σ above this hour's usual")**
- Options: phase 3; later; never.
- **[pick] Later.**
- Why: on a desktop, the patterns over the day are noisy, false positives would cost trust in alerts, and long Average windows cover most of the need.

**Q15. Export format**
- Options: CSV; Parquet; both.
- **[pick] CSV.**
- Why: the audience is Excel and pandas. Parquet adds a dependency for a niche.

**Q16. Encryption at rest**
- Options: none; DPAPI or SQLCipher.
- **[pick] None.**
- Why: the protected access list plus BitLocker cover the threat model. An admin can read everything anyway, and the key would sit next to the data.

**Q17. winsqlite3 on ARM64 and old Windows 10 builds**
- Options: trust the system library with a version gate; ship `e_sqlite3` (bundle_e_sqlite3, about 1.5 MB per architecture) as a fallback.
- **[pick] System library + version gate + a check on ARM64 before phase 1.** Add `e_sqlite3` only if the check fails.
- Why: zero native binaries is the reason SQLite was chosen over the alternatives.

**Q18. Can agents clear history?**
- **[pick] No.**
- Why: destructive actions on forensic data stay in the UI, even with "changes allowed" on.

**Q19. Per-series or grouped blobs (~100 series per blob)**
- **[pick] Per series.**
- Why: grouping saves perhaps 10–20 % but forces decompressing the whole group to read one series, and complicates retention.

---

## 12. Risks
- **Two time models** (index vs timestamp): phase 0 is required, or windows will be wrong once data comes from disk.
- **The meaning of 0** is relied on everywhere: `AggregateNames`, `GetProcess`, alerts, and the user docs. The presence masks must keep the visible behaviour identical.
- **Abrupt endings:** native crashes and kills are bounded by the 60 s segment flush. WM_ENDSESSION must be wired, or every logoff loses up to 60 s.
- **The size estimates vary by a factor of 2:** a prototype must measure them before the defaults are frozen.
- **Lock contention:** every flush copies about 6,000 series' new slots under `_lock`, which needs batching and a measured lock hold time.
- **Short-lived process names** (builds) churn the catalog: rows are created lazily and pruned.
- **winsqlite3 varies** from one Windows build to another: hence the minimal SQL, the version gate and the fallback in Q17.
