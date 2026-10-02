# spark format fidelity

DotSpark emits **raw (uncompressed) protobuf** for three artifacts, exactly like spark's
`--save-to-file` paths:

| File | Message | Viewer entry point |
|---|---|---|
| `*.sparkprofile` | `SamplerData` | drag & drop (extension decides the type), or bytebin hosting |
| `*.sparkheap` | `HeapData` | object histogram table |
| `*.sparkhealth` | `HealthData` | health dashboard |

Source of truth for the wire contract: upstream `spark-common/src/main/proto/spark/{spark,spark_sampler,spark_heap,spark_ws}.proto`.
Our re-declaration lives in `src/DotSpark.Common/Proto/*.proto` (own `package dotspark;`, own
`csharp_namespace`), generated at build time by `Grpc.Tools` into `obj/` with `GrpcServices="None"`.
Only field **numbers and types** are transmitted; we keep the names identical so a diff against upstream
stays reviewable. All numbers are asserted in `test/DotSpark.Tests/SparkFormatTests.cs`
(`FieldNumbersMatchUpstreamWireContract`).

## SamplerData: what we fill and from where

| Field | Value in DotSpark | Source |
|---|---|---|
| `metadata.creator` | user name, type OTHER/PLAYER | `DotSparkOptions` |
| `metadata.start_time` / `end_time` | unix ms | session bounds |
| `metadata.interval` | **microseconds** (spark's `SamplerSettings.interval` is µs for EXECUTION) | options |
| `metadata.thread_dumper` | ALL/SPECIFIC/REGEX + patterns | options |
| `metadata.data_aggregator` | SIMPLE/TICKED, thread grouper, tick threshold (ms), included ticks | `TickFilter` |
| `metadata.platform_metadata` | `type`, `name`, `version`, `brand=".NET x"`, `spark_version`, **`spark_data_version = 2`** | `IGameAdapter` |
| `metadata.platform_statistics` | heap/non-heap usage, per-generation pools (Gen0/1/2/LOH/POH), GC counts/avg time, TPS/MSPT when the adapter reports ticks, players, world entity total | counters + `GCMemoryInfo` + adapter |
| `metadata.system_statistics` | cpu (threads/model/process+system usage), memory (physical/swap), os, `jvm{CoreCLR, Microsoft, version}` (the viewer has no CLR field; we fill the JVM-shaped slot with the CLR identity rather than fabricating Java), uptime | counters + runtime info |
| `metadata.server_configurations`, `sources`, `extra_platform_metadata` | adapter-provided; `extra_platform_metadata` carries `dotspark.*` provenance keys (engine, sample counts, dropped samples, GC records, pause ms, perfmap mode, managed method count, last GC) | adapter + collectors |
| `metadata.sampler_mode` / `sampler_engine` / `sampler_engine_version` | EXECUTION (or ALLOCATION) / ASYNC (the enum only has JAVA/ASYNC; we are neither async-profiler nor ThreadMXBean, ASYNC is the honest "native sampler" slot) / `dotspark/1.0 (EventPipe sample profiler + CLR events)` | session |
| `threads[].name` | grouped thread label (`"Server thread"`, `"Worker (x4)"`) | `ThreadGrouper` |
| `threads[].times` | per-window **milliseconds** (µs ÷ 1000), aligned 1:1 with `time_windows` | sample aggregation |
| `threads[].children` | the thread's **flat node array** (upstream reserves field 2, so the flat list lives in field 3) | `ExportNode` |
| `threads[].children_refs` | indices of the thread's root frames into that flat array | `ExportNode` |
| `stack_trace_node.class_name/method_name/method_desc` | resolver output; `method_desc` omitted when empty | `SymbolResolverChain` |
| `stack_trace_node.line_number/parent_line_number` | **omitted when unknown** (see "defects fixed") | symbolication/rundown |
| `time_windows` | distinct window ids actually sampled, ascending | `SampleModel` |
| `time_window_statistics` | an entry for **every** id in `time_windows` | `WindowStatisticsCollector` equivalent |
| `class_sources` | `className -> module` (falls back to `kernel`/`native`/`gc`/`jit`/`clr`/`unknown`) — this is what turns on the viewer's Sources view | frame module |
| `method_sources` / `line_sources` | not populated (spark fills them from plugin/mod attribution; we have no equivalent yet) | — |
| `channel_info` | channel id + SPKI public key when publishing live | `LiveSession` |

## Payload contract the viewer actually depends on

Verified by reading the viewer, not the docs:

1. **`Preprocessing.unflatten`** (`src/viewer/sampler/data/Preprocessing.ts`) resolves `childrenRefs`
   against the thread's own flat array and recurses. Therefore: every ref must be a valid index into
   `thread.children`, and the flat array is *per thread*.
2. **`Preprocessing.calculateTotalTimes`** bails out for a node whose `times` is empty
   (`if (!n.times.length) return;`), leaving later nodes with `time === undefined` (NaN rendering).
   Therefore: every thread node and every stack node carries a `times` array of length
   `time_windows.length`, zeros allowed.
3. **`useTimeSelector` / `RefineGraph`** index `timeWindowStatistics[id]` without a guard for every id in
   `timeWindows` and filter their chart keys on truthiness/`!= -1`. Therefore: statistics exist for every
   window, and `duration` is always set.
4. **Version gate**: `Sampler.tsx` computes `metadata.platform.sparkVersion >= 2`, which reads field **7**;
   our `spark_data_version = 2` satisfies it (the viewer's proto copy still calls that field
   `sparkVersion`).
5. **Sources view** is offered only when `SourcesMap.create` sees a non-empty
   `class_sources`/`method_sources`/`line_sources`.

## Differences from spark's model, deliberate and documented

| Aspect | spark | DotSpark |
|---|---|---|
| Sampling source | async-profiler `wall`/`alloc` in-process, or `ThreadMXBean` | CLR sample profiler (~1 ms managed stacks) + `ICorProfilerCallback` sidecar for GC reason/JIT/line maps |
| Sample weight | `samples × interval` (cadence-derived) | measured delta since that thread's previous sample (clamped 1..100000 µs), first sample = configured interval |
| Thread identity | native tid + `/proc` names, grouper by name/pool | same grouper rules; names from `/proc/{pid}/task/*/comm`, else `Thread {tid}` |
| Line numbers | Java stack traces carry them | only from rundown IL→native/PDB or the sidecar; otherwise absent (never `-1`) |
| Markers / counters / heap tracks | none in the samplers; heap is a separate artifact | identical scope: `HeapData` is a separate artifact, sampler payload has no marker channel |
| Only-slow-ticks | `ExceedingTicksFilter` drops samples outside slow ticks | `TickFilter` does the same, fed by `IGameAdapter.TickCompleted`, and records `number_of_included_ticks` |

Not representable and therefore dropped when converting in either direction: Firefox-Profiler markers,
counters and `pausedRanges` (they are not part of spark's model — see `design/06` for how the live
protocol compensates, and `07` for the heap/health split).

## Defects found by the design review and fixed

1. `ExportNode` used to write `line_number = -1` and `parent_line_number = -1`. The viewer renders these
   behind a JS truthiness test, so `-1` (truthy) printed `:-1` on every frame; unknown lines are now
   omitted, matching `JavaNodeExporter`.
2. `HeapMetadata`/`HealthMetadata` were missing `extra_platform_metadata` (field 8) while the sampler
   metadata wrote field 14; both now carry the provenance keys.
3. `ManagedMethodTable.Name` was a constant, so chain ordering was unobservable; it now takes a name
   (`managed:rundown` / `managed:sidecar`) as `design/04` specifies.

## Provenance / licensing

Upstream spark is GPLv3; `spark-api` is the only MIT part. Our `.proto` files are independent
re-declarations of the wire contract (field numbers and types are functional interface facts), we copied
no upstream code and no upstream generated classes, and the viewer/browser assets are never vendored.
If the artifact is ever packaged for distribution, re-check this note against the license text.
