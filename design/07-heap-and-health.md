# 07 — Heap and health artifacts

Covers the two non-sampler artifacts DotSpark produces: `.sparkheap` (`HeapData`) and `.sparkhealth`
(`HealthData`). Wire definitions are `src/DotSpark.Common/Proto/spark_heap.proto` and `spark.proto`; the
builders are `src/DotSpark.Common/Spark/SparkDataBuilders.cs` (`BuildHeap`, `BuildHealth`) and
`Spark/SparkMetadataBuilders.cs`. Field numbers below are the upstream numbers (verified identical to
`/tmp/spark/spark-common/src/main/proto/spark/{spark.proto,spark_heap.proto}`; the repo copies differ only in
`package`, `csharp_namespace` and comments).

## 1. Heap

### 1.1 Wire shape

`spark_heap.proto`:

| Message | Field | Type | Notes |
|---|---|---|---|
| `HeapData` | `metadata = 1` | `HeapMetadata` | |
| | `entries = 2` | repeated `HeapEntry` | order matters (§1.3) |
| `HeapMetadata` | `creator = 1` | `CommandSenderMetadata` | `type` OTHER(0)/PLAYER(1), `name`, `unique_id` |
| | `platform_metadata = 2` | `PlatformMetadata` | `type`, `name`, `version`, `spark_data_version = 7`, `brand`, `spark_version = 9` |
| | `platform_statistics = 3` | `PlatformStatistics` | GC totals, memory, tps/mspt |
| | `system_statistics = 4` | `SystemStatistics` | CPU, physical/swap memory, uptime, `jvm` block |
| | `generated_time = 5` | `int64` | unix ms at export |
| | `server_configurations = 6` | `map<string,string>` | |
| | `sources = 7` | `map<string,PluginOrModMetadata>` | |
| | `extra_platform_metadata = 8` | `map<string,string>` | |
| | `metrics = 9` | `Metrics` | optional series, §2.4 |
| `HeapEntry` | `order = 1` | `int32` | 1-based rank |
| | `instances = 2` | `int32` | instance count |
| | `size = 3` | `int64` | bytes |
| | `type = 4` | `string` | full type name |

### 1.2 Histogram → `HeapEntry[]`

`SparkDataBuilders.BuildHeap(IReadOnlyList<(string Type, int Instances, long Bytes)> entries, SparkEnvironment)`:

1. The caller supplies entries **already sorted by `Bytes` descending, ties broken by `Instances` descending,
   then `Type` ordinal**. `BuildHeap` does not sort; it assigns `Order = i + 1`.
2. `Instances` must fit `int32`; a histogram with more than `int.MaxValue` instances of one type is clamped
   (`unchecked((int)Math.Min(count, int.MaxValue))`) — heap-walk counts are `long` in ClrMD.
3. `Size` is bytes, `int64`. Free/unloaded objects are excluded at the source (§1.5), never emitted with size 0.
4. `Type` is the *full* type name (`System.Collections.Generic.Dictionary<System.String, System.Int32>` for
   closed generics, `System.String[]` for vectors). The viewer filters with `type.toLowerCase().includes(q)`
   (`src/viewer/heap/HeapTable.tsx`), so no normalisation is applied to the emitted name.

Why rank and not sort order: the viewer renders entries in stream order and prints `#{entry.order}` as the
rank column; a wrong `order` shows as "rank 37, size 1.2 GB" next to the largest objects. Spark derives
`order` from the `jcmd GC.class_histogram` line prefix (`HeapDumpSummary.OUTPUT_FORMAT`,
`^\s*(\d+):\s*(\d+)\s*(\d+)\s*([^\s]+)`), which is already size-descending — DotSpark reproduces both the
ordering and the 1-based rank.

### 1.3 Sources

| Source | Availability | Cost | Granularity | Use |
|---|---|---|---|---|
| `dotnet-gcdump report` (parse stdout) | any dotnet process, tool must be installed; or `dotnet-gcdump report --process-id <pid>` | one blocking gen2 GC + full heap walk in the target | per type: bytes + count | default when the tool is present |
| ClrMD live walk (`DataTarget.AttachToProcess`) | same user, requires the DAC; suspends the target | `suspend: true` (default) freezes the target for the walk; `suspend: false` leaves the target running and the walk can observe a moving heap | per type: bytes + count; roots/dominators later | preferred when DotSpark owns the attach (DotSpark.Ipc), no external tool |
| ClrMD dump walk (`DataTarget.LoadDump`) | a `.dmp`/core from `DiagnosticsClient.WriteDump` or a `.gcdump` | offline, no target pause at analysis time | same as live | when a pause at walk time is unacceptable: dump first, analyse later |
| `.gcdump` file via ClrMD (`DataTarget.LoadDump` of a `.gcdump`) | offline | no target interaction | per type | re-analysis of previously collected data |

#### 1.3.1 `dotnet-gcdump report` parsing

Output of `MemoryGraph.WriteToStdOut` (`dotnet/diagnostics`, `src/Tools/dotnet-gcdump/CommandLine/
PrintReportHelper.cs`) is exactly:

```
{TotalSize,15:N0}  GC Heap bytes
{NodeCount,15:N0}  GC Heap objects
[optional] {TotalNumberOfReferences,15:N0}  Total references

{"Object Bytes",15:N0}  {"Count",8:N0}  Type
{sizeBytes,15:N0}  {count,8:N0}  {TypeName}[  {dllFileName}]
```

Parser contract (`Heap/GcDumpReportReader.cs`):

* find the first line whose trimmed text ends with `Type` after two numeric columns — that closes the summary
  section;
* per detail line: right-to-left, if the line ends with `]` and contains the two-space `  [` separator, split
  off the module suffix (`dllFileName` is `Path.GetFileName` of the module path, informational only);
* then the remaining text is `{size}  {count}  {type}` with `size`/`count` formatted `N0` (thousands
  separators, invariant-ish — parse with `NumberStyles.AllowThousands` and `CultureInfo.InvariantCulture`);
* `type` may contain spaces and commas (generic arguments) — never split it further;
* `count` may be blank for a type with no live instance (`ReportItem.Count == null` writes 8 spaces): treat
  blank as `0` and skip the row if `size == 0` (the report itself skips `type.Size == 0` and `Count == 0`);
* summary values (`GC Heap bytes`, `GC Heap objects`) are written to `extra_platform_metadata` as
  `dotspark.gcheap.bytes` / `dotspark.gcheap.objects` when the reader is used, and are otherwise ignored.

#### 1.3.2 ClrMD walk (live or dump)

`Microsoft.Diagnostics.Runtime` 4.1.745802 (verified against the package's `Microsoft.Diagnostics.Runtime.xml`):

```csharp
var target = DataTarget.AttachToProcess(pid, suspend: true, new DataTargetOptions());   // or LoadDump(path)
var clr    = target.ClrVersions[0].CreateRuntime();                                     // ClrInfo.CreateRuntime()
ClrHeap heap = clr.Heap;
foreach (ClrObject obj in heap.EnumerateObjects())          // ClrHeap.EnumerateObjects()
{
    if (!obj.IsValid || obj.IsFree) continue;               // free space is not an object
    ClrType? type = obj.Type;
    long size = obj.Size;
    // accumulate per ClrType
}
```

| Rule | Detail |
|---|---|
| Keying | by `ClrType` reference (identity per heap), not by name string: two modules can define the same name. Names are materialised once per type at export. |
| Arrays | `obj.AsArray()` sizes are already included in `ClrObject.Size`; no per-element accounting is done (spark's histogram reports the array object's shallow size too) |
| Generics | `ClrType.Name` already renders closed generics (`Dictionary<String, Int32>`) — pass through verbatim |
| Domination | not computed in this iteration. `HeapMetadata` has no dominator field, so only the flat histogram is needed; roots (`heap.EnumerateRoots()`, `ClrRoot.Object/RootKind/IsPinned`) and dominator trees belong to the later heap-analysis phase, together with `ObjectAllocated`/`SurvivingReferences2`/`RootReferences2` in the sidecar (see `design/02-profiler-sidecar.md`) |
| Suspend semantics | with `suspend: true` ClrMD freezes all threads for the duration of the walk; with `suspend: false` the *caller* must guarantee a stable heap, which DotSpark does not attempt — the live walk therefore always suspends and the suspension is what the consent gate covers |
| Cancellation | the walk is a `foreach` over the heap; it is abandoned by dropping the enumerator and disposing `DataTarget`. A partially walked histogram is never emitted. |

### 1.4 Consent gate

A class histogram is **not** collected implicitly. Both mechanisms cost the target a real pause:

* `dotnet-gcdump` / `GCHeapSnapshot` path: the collector opens a second EventPipe session with
  `Microsoft-Windows-DotNETRuntime`, level `Verbose`, keywords `ClrTraceEventParser.Keywords.GCHeapSnapshot`
  and **`EventPipeBufferingMode.Block`** (`EventPipeDotNetHeapDumper.DumpFromEventPipe`) — block buffering is
  what forces the runtime to produce the snapshot, and the runtime only produces it after a blocking gen2 GC.
  A type-table flush session (`Microsoft-DotNETCore-SampleProfiler`, Informational) runs first.
* ClrMD live walk: `DataTarget.AttachToProcess(pid, suspend: true, …)` freezes every thread for the walk.

Gate rules:

| Rule | Where |
|---|---|
| Heap collection requires an explicit `--heap` flag (`DotSparkOptions.CollectHeap`, a new option defaulting to `false`) | CLI / plugin config |
| The CLI prints an estimate before starting: `heap collection pauses the target for a gen2 GC and a full heap walk; continue? [y/N]`; `--yes` skips the prompt | `DotSpark.Cli` |
| The plugin collects on demand regardless of game state and reports the observed pause; the SE adapter surfaces it via `extra_platform_metadata["dotspark.heap.pause_ms"]` | `DotSpark.Se` |
| A heap artifact is never produced as a side effect of `collect`; `collect --heap` is the only path | all callers |
| On a NativeAOT target the collection fails fast (`no managed heap`) instead of producing an empty artifact | `DotSpark.Ipc` |

Emitted provenance (so a reader can tell how the numbers were obtained):

| `extra_platform_metadata` key | Value |
|---|---|
| `dotspark.heap.source` | `gcdump-report` \| `clrmd-live` \| `clrmd-dump` |
| `dotspark.heap.pause_ms` | measured wall time the target was stopped (0 for dump analysis) |
| `dotspark.heap.objects` | total objects walked |
| `dotspark.heap.types` | number of emitted `HeapEntry` rows |

## 2. Health

### 2.1 Wire shape

`spark.proto`:

| Message | Field | Type | Notes |
|---|---|---|---|
| `HealthData` | `metadata = 1` | `HealthMetadata` | |
| | `time_window_statistics = 2` | `map<int32, WindowStatistics>` | key = window id (§2.2) |
| | `channel_info = 3` | `SocketChannelInfo` | `channel_id`, `public_key` (SPKI) — present only for `health --live` |
| `HealthMetadata` | `creator = 1` | `CommandSenderMetadata` | |
| | `platform_metadata = 2` | `PlatformMetadata` | |
| | `platform_statistics = 3` | `PlatformStatistics` | |
| | `system_statistics = 4` | `SystemStatistics` | |
| | `generated_time = 5` | `int64` | unix ms |
| | `server_configurations = 6` | `map<string,string>` | |
| | `sources = 7` | `map<string,PluginOrModMetadata>` | |
| | `extra_platform_metadata = 8` | `map<string,string>` | |
| | `metrics = 9` | `Metrics` | |

`HealthMetadata` (fields 1–9) has the same nine-field shape as `HeapMetadata`; the same field numbers carry
the same meanings, which is why `SparkMetadataBuilders` builds both from one `SparkEnvironment`.

### 2.2 `WindowStatistics` semantics

`spark.proto` `WindowStatistics`:

| Field | Type | Meaning | Spark behaviour |
|---|---|---|---|
| `ticks = 1` | `int32` | game ticks in this window | `ExplicitTickCounter.getCountedTicksThisWindowAndReset()` (ticked aggregation) or `now − last` (`NormalTickCounter`) |
| `cpu_process = 2` | `double` | process CPU load, 1-minute average, fraction of one core (0..1+) | `CpuMonitor.processLoad1MinAvg()` |
| `cpu_system = 3` | `double` | system-wide CPU load, 1-minute average | `CpuMonitor.systemLoad1MinAvg()` |
| `tps = 4` | `double` | TPS over the last minute | `TickStatistics.tps1Min()`, `20` target |
| `mspt_median = 5` / `mspt_max = 6` | `double` | tick duration median/max over the last minute, **milliseconds** | `TickStatistics.duration1Min()` |
| `players = 7`, `entities = 8`, `tile_entities = 9`, `chunks = 10` | `int32` | world counts at measurement time | world info provider |
| `start_time = 11` / `end_time = 12` | `int64` | approximate wall-clock (unix ms) bounds | `recordWindowStartTime(window)` / measure time |
| `duration = 13` | `int32` | window duration in ms | measured delta; the zeroed placeholder uses `WINDOW_SIZE_SECONDS * 1000 = 60000` |

* Window identity and the two hard requirements:
  A window id is `(unixMs + jitter) / 60000` with a per-process jitter drawn once
  (`ProfilingWindowUtils.WINDOW_ADJUSTMENT_MILLIS = random(-30s..+30s)`); DotSpark reproduces this as
  `SampleModel.WindowOf(unixMs) = (int)((unixMs + WindowJitterMs) / 60000)`, `SampleModel.WindowSizeMs = 60_000`,
  `HistoryWindows = 60`. The viewer plots windows by subtracting `max(timeWindows)` from each id
  (`RefineGraph`: `x: time - maxTime`), so ids only have to be the same kind of monotone integer — which they
  are.
* **Every id in `SamplerData.time_windows` must have an entry in `time_window_statistics`.** The viewer
  indexes `timeWindowStatistics[windowId]` unguarded (`sampler/hooks/useTimeSelector.ts`,
  `getTicksInRange`/`getMillisInRange`; `sampler/components/refine/RefineGraph.tsx`,
  `windowStatistics[times[0]]` and `windowStatistics[time][statisticName]`). Spark guarantees this with
  `WindowStatisticsCollector.ensureHasStatisticsForAllWindows` filling a `ZERO` entry whose only non-default
  field is `duration = 60000`; `SparkDataBuilders.BuildSampler` does the same after writing the measured
  windows.
* Spark's health report carries `activeSampler.exportWindowStatistics()` — i.e. health windows **are** the
  sampler windows. DotSpark does the same: `BuildHealth(SampleModel model, …)` copies
  `model.WindowStatistics`, so a health artifact taken while a collection is live shows the same per-minute
  values as the profile.
* When no sampler is running, the health artifact gets one synthetic window for "now":
  `duration = 60000`, `start_time = window*60000 − jitter`, `end_time = (window+1)*60000 − jitter`, `ticks = 0`,
  and every unmeasured metric `-1` (§2.5). An empty `time_window_statistics` map is not acceptable output.

### 2.3 What the viewer does with it

| Viewer | Behaviour | Consequence for export |
|---|---|---|
| `health/HealthData.ts` | decodes metadata, `timeWindowStatistics`, `channelInfo` | `metadata` must be present or `metadata!` is `undefined` and `WidgetsAndMetadata` throws |
| `health/components/*`, `common/components/WidgetsAndMetadata` | renders platform/system statistics + metrics charts + sources list | statistics blocks are optional; an all-zero block renders as zeros, so unmeasured values must be sentinels, not zeros |
| `sampler/hooks/useTimeSelector.ts` | sums `ticks` and `duration` over selected windows; `supported = timeWindows.length > 1` | a single-window artifact has no refine graph, which is fine |
| `sampler/components/refine/RefineGraph.tsx` | picks statistic keys where `value != -1` and not in `IGNORED_KEYS = [ticks, startTime, endTime, duration, msptMax]`; maximises `tps` to at least 20 and `msptMedian` rounded up to 10 | writing `-1` for tps/mspt while the tick channel is unavailable is what hides those series — writing `0` shows a flat red line at the bottom |

### 2.4 Metrics series

`Metrics` (field names from `spark.proto`, all optional):

| Field | Series type | DotSpark source | Fill |
|---|---|---|---|
| `tps = 1` | `DoubleMetricSeries` | `IGameAdapter` tick rate | when the tick channel is live |
| `tick_duration = 2` | `AveragesMetricSeries` (`mean, max, min, median, percentile95`) | tick durations | when the tick channel is live |
| `cpu_usage_process = 3` | `DoubleMetricSeries` | `Process.TotalProcessorTime` delta / wall | always (10 s samples) |
| `cpu_usage_system = 4` | `DoubleMetricSeries` | `/proc/stat` (Linux) or `Environment.ProcessorCount`-scaled fallback | Linux; omitted where unavailable |
| `memory_usage_heap = 5` | `MemoryUsageMetricSeries` (`used, committed, init, max`) | `GC.GetGCMemoryInfo()` (`HeapSizeBytes`, `TotalCommittedBytes`), `GC.GetGCMemoryInfo().TotalAvailableMemoryBytes` for `max` | always |
| `memory_usage_non_heap = 6` | `MemoryUsageMetricSeries` | process private bytes minus heap | optional |
| `memory_allocation = 7` | `DoubleMetricSeries` | `GC.GetTotalAllocatedBytes(false)` delta | always |
| `world_info = 8` | `WorldInfoMetricSeries` (`players, entities, tile_entities, chunks`) | `IGameAdapter.PollWorldInfo()` | when the adapter supplies world data |
| `player_ping = 9` | `AveragesMetricSeries` | — | never emitted (no ping source) |

Series encoding (`metric/MetricSeries.java` in spark, `Sampling/MetricSeriesStore.cs` here): the first sample
timestamp is `start_timestamp_ms`; `timestamp_deltas_ms[0] = 0`; each following entry is the delta from the
previous sample as `uint32` (spark throws when a delta exceeds `0xFFFFFFFF`; `MetricSeriesStore` clamps to
`[0, uint.MaxValue]`). `values.length == timestamp_deltas_ms.length` always. Spark records at
`INTERVAL_MILLIS = 10_000` with a 1-hour retention and a capacity of `3600000/10000 + 1 = 361`
(`metric/Metrics.java`); `MetricSeriesStore` uses the same interval/retention and adds the same first-sample
delay semantics through `ShouldRecord(unixMs)`. Static/JVM-wide series (CPU, heap) may be captured before the
first game tick; per-instance series start once the tick channel is live.

Only series with data are written; `SparkMetadataBuilders.BuildMetrics` returns `null` when the store is empty
and the message is left unset. Current gap to close: `BuildMetrics` fills only `cpu_usage_process`; the
remaining rows above are the target for the collector wiring in `design/01-collection.md`.

### 2.5 Deliberately synthetic

Everything below is fabricated from real data but is not a 1:1 mapping of a JVM/Minecraft concept. It is
required anyway because the viewer renders the fields; the export marks the artifact as
`extra_platform_metadata["dotspark.synthetic"] = "<comma-separated list>"`.

| Field | What is written | Why |
|---|---|---|
| `PlatformMetadata.brand` | `".NET " + Environment.Version` | the viewer shows a brand string; there is no Minecraft brand |
| `PlatformMetadata.minecraft_version` | empty | field exists upstream only |
| `PlatformMetadata.spark_data_version = 7` | `2` (`SparkMetadataBuilders.DataVersion`) | the viewer's version gate compares field 7 (`int32 sparkVersion` in `spark-viewer/proto/spark.proto`) with `>= 2`; writing `0` renders the "old spark" warning and disables features |
| `PlatformMetadata.spark_version = 9` | DotSpark assembly version | cosmetic; the viewer copy of the proto does not even declare field 9 |
| `SystemStatistics.jvm` | `name = "CoreCLR"`, `vendor = "Microsoft"`, `version = Environment.Version` | the viewer's JVM tab is the only place the runtime is displayed |
| `SystemStatistics.gc` map | keys `Gen0`/`Gen1`/`Gen2` from `SparkEnvironment.GcCounts`/`GcTotalMs` | spark uses collector names (`G1 Young Generation`, …); the viewer only iterates the map |
| `PlatformStatistics.memory.non_heap` | `used = committed = NonHeapUsedBytes`, `max = -1` | CoreCLR has no non-heap pool; `max = -1` marks it unknown |
| `PlatformStatistics.memory.pools` | `Gen0`,`Gen1`,`Gen2`,`LOH`,`POH` sizes from `GC.GetGenerationSize(0..4)` | the viewer renders pool names verbatim |
| `PlatformStatistics.world` | `total_entities` + `entity_counts = { "entities": n }` | the viewer's per-entity-type lists are Minecraft concepts; a single bucket keeps the totals honest |
| `PlatformStatistics.tps/mspt` | `-1` when the adapter has no tick channel; `game_target_tps = 20`, `game_max_ideal_mspt = 50` | sentinels hide the series (RefineGraph), constants drive the viewer's axis maxima |
| `WindowStatistics` unmeasured metrics | `-1` for `tps`, `mspt_median`, `mspt_max`, `cpu_process`, `cpu_system`, and world counts | see §2.3 |
| `Metrics.player_ping` | omitted | no ping source exists |

`WindowStatistics.ticks` is **not** synthetic: it is the real count of `TickCompleted` events in the window
(or the delta of `IGameAdapter.CurrentTick` when the adapter exposes only a counter).

### 2.6 Export paths and layout

| Concern | Path |
|---|---|
| Heap sources | `src/DotSpark.Common/Heap/GcDumpReportReader.cs`, `Heap/ClrMdHeapWalker.cs`, `Heap/ClassHistogram.cs` (accumulator + sort/rank) |
| Health windows | `src/DotSpark.Common/Health/WindowStatisticsCollector.cs` (mirror of spark's: `MeasureNow(window)`, `EnsureHasStatisticsForAllWindows(windows)`, tick counter) |
| Wire builders | `src/DotSpark.Common/Spark/SparkDataBuilders.cs` (`BuildHeap`, `BuildHealth`, `BuildWindowStatistics`) |
| Serialisation | `src/DotSpark.Common/Spark/SparkArtifactWriter.cs` — `HeapData.ToByteArray()` / `HealthData.ToByteArray()` written atomically (`*.<ext>.tmp` + `File.Move(overwrite: true)`) as `<name>.sparkheap` / `<name>.sparkhealth`; MIME types `application/x-spark-heap` and `application/x-spark-health` for bytebin upload |
| Out-of-process walks | `src/DotSpark.Ipc/Heap/ClrMdAttach.cs`, `src/DotSpark.Ipc/Heap/DumpWriter.cs` (`DiagnosticsClient.WriteDump(DumpType, path, WriteDumpFlags)`) |

Both `BuildHeap` and `BuildHealth` write `creator`, `platform_metadata`, `platform_statistics`,
`system_statistics`, `generated_time`, `server_configurations`, `sources` and (when non-empty) `metrics`.
Field 8 `extra_platform_metadata` is part of the same contract and MUST be written from
`SparkEnvironment.ExtraMetadata` (source/pause provenance in §1.4, synthetic markers in §2.5) — the landed
builders currently omit it on the heap/health paths while the sampler path writes field 14.

## 3. Failure modes

| Failure | Symptom | Handling |
|---|---|---|
| No `.gcdump` tool installed and ClrMD not usable | heap request fails | `dotspark collect --heap --source auto` falls back gcdump-report → clrmd-live → clrmd-dump; if all fail, exit non-zero with the three reasons; never write an empty `.sparkheap` |
| Target exits mid-walk | ClrMD throws / enumerator dies | discard the partial histogram, report `target exited during heap walk` |
| Target has no CLR (NativeAOT, native process) | `DataTarget.ClrVersions` empty | fail fast with `no managed runtime in pid <n>` |
| DAC missing (dump analysis on another machine) | ClrMD throws (`DllNotFoundException` / DAC not found) | analyse on a machine with the matching runtime, or point `DataTargetOptions.SymbolCachePath` at a downloaded runtime; the error must name the required runtime version |
| Gen2 GC produces a huge pause on a big heap | target stall | the pause is measured and recorded (`dotspark.heap.pause_ms`), and the consent gate is what makes this a user decision |
| `Instances` overflow | — | clamped to `int.MaxValue` at build time |
| Map key collision (two types, one name) | histogram merges them | keyed by `ClrType`, so this cannot happen; names are only rendered |
| Empty `time_window_statistics` (collection shorter than one window, no sampler) | viewer crashes on `timeWindowStatistics[id]` | `BuildHealth`/`BuildSampler` both backfill: sampler fills every `time_windows` id; health synthesises the current window (§2.2) |
| `ticks == 0` for all windows | ticks-per-second shows 0 | legal; the viewer shows the numbers it is given. The bench (`design/08-benchmark-harness.md`) asserts a non-zero tick count in the e2e run |

## 4. Acceptance

* `HeapData` round-trips through `Google.Protobuf` byte-for-byte after `ParseFrom(ToByteArray())`, and the
  field numbers match the table in §1.1 (asserted by tag number via `Descriptor` walks in
  `test/DotSpark.Tests/SparkFidelityTests`; see `design/11-verification.md`).
* `BuildHeap` on a fixture histogram emits `order = 1..n`, sorted by size descending; `HeapEntry.Size` sums
  to the fixture total.
* `GcDumpReportReader` parses a captured `dotnet-gcdump report` transcript (with and without the
  `Total references` row, with a module suffix and without, with a generic type name containing spaces).
* `BuildHealth` on an empty `SampleModel` still produces one window-consistent entry, and on a live model
  produces an entry for **every** id in the corresponding sampler's `time_windows`.
* A health artifact with a live channel carries `channel_info.channel_id` and a 2048-bit SPKI
  `public_key`; the viewer's `useSocketClient` consumes it unchanged.
