# 01 — Collection

Owner: `src/DotSpark.Common/Collection/**` (+ `DotSpark.Ipc` for the remote-attach halves of a channel).
Upstream contract this feeds: `design/00-overview.md`, `design/04-symbolication.md`, `design/05-spark-format-fidelity.md`, `design/07-heap-and-health.md`.

## 0. Invariants

| # | Invariant |
|---|---|
| I1 | **Non-tiered.** There is no basic/advanced mode. Every channel below is started for every session; a channel that cannot run degrades (D-table, §9) and records the reason in `extra_platform_metadata` where the viewer shows it. Nothing is opt-in except the explicitly *bounded* phases in §4.5 (heap census, perf_events). |
| I2 | One authoritative channel per spark field. §6 is the only mapping table; collectors do not write spark fields directly. |
| I3 | `DotSpark.Common` holds no game knowledge. Tick cadence, world/player/entity counts, ping arrive through `IGameAdapter` (`src/DotSpark.Common/Game/IGameAdapter.cs`). |
| I4 | Collectors never block the target. The game side only *emits*: `IGameAdapter.TickCompleted` (`Game/IGameAdapter.cs`) is a plain in-process event, never a callback from DotSpark into game code. |
| I5 | Every time is monotonic-milliseconds (`Stopwatch.GetTimestamp()` / `Stopwatch.Frequency`), never `DateTime.Now`, so window ids match spark. |
| I6 | Anything the viewer renders is either populated or absent — never zero-filled to look populated. §6 marks each field's absence semantics. |

## 1. Channel inventory

| id | channel | mechanism | process | pid modes | yields |
|---|---|---|---|---|---|
| C1 | Sample profiler | EventPipe session, provider `Microsoft-DotNETCore-SampleProfiler`; frames ride EventPipe **stack blocks** on the sample event | target | self, other-pid | per-thread CPU stacks of managed frames, managed/external sample kind |
| C2 | Runtime events | same EventPipe session, provider `Microsoft-Windows-DotNETRuntime` at `Verbose` | target | self, other-pid | GC lifecycle, JIT, loader, contention, exceptions, IL→native maps |
| C3 | Rundown | `requestRundown: true` on the C1/C2 session (rundown keyword `0x80020139`), *not* a second session | target | self, other-pid | code ranges + method tokens for code that existed before the session |
| C4 | Counters (in-process) | `EventListener` over the `System.Runtime` EventSource | target/host | self (embedded) | 27 runtime counters (memory, GC, threadpool, JIT, CPU) |
| C5 | Counters (remote) | EventPipe provider `System.Runtime` + arg `EventCounterIntervalSec` | target | self, other-pid | same counters, no in-process code |
| C6 | Per-GC records | `GC.GetGCMemoryInfo()` polling on `Index` | target/host | self (embedded), sidecar | heap size/fragmentation/promoted/pinned/committed/pause per GC |
| C7 | perfmap | `DiagnosticsClient.EnablePerfMap(PerfMapType.PerfMap)` + tail of `/tmp/perf-{pid}.map` | target | self, other-pid | JIT'd code ranges → `[Assembly] Type::Method(sig)` |
| C8 | jitdump | `PerfMapType.JitDump` + `/tmp/jit-{pid}.dump` | target | self, other-pid | same plus R2R/precompiled ranges (perfmap never logs R2R) |
| C9 | Sidecar ring | `DotSpark.Profiler` writes a mmap ring (§design/02) | target | startup-only, attach | GC *reason*, exact JIT code ranges, allocations, roots, CWTs |
| C10 | Tick annotations | `IGameAdapter.TickCompleted` (`Action<TickRecord>`) + `PollWorldInfo`/`PlayerCount`, in-process | target | self (embedded) | ticks, tick duration, world/player deltas |
| C11 | Heap census | ClrMD live attach or dump/gcdump file (design/03) | host | other-pid, file | per-type instance counts + sizes |
| C12 | OS/system stats | BCL + `/proc` (Linux) / `sysctl` (macOS) / `GetSystemTimes` (Windows) | host or target | any | CPU process/system, memory, disk, net, OS identity |
| C13 | perf_events | `dotnet-trace collect-linux` (Linux, root, kernel ≥ 6.4) | target | other-pid | native+kernel frames in one trace with managed user_events |

Anchors: provider names/GUIDs verified in §2; counter list verified in §3; perfmap/jitdump behaviour verified in §7; ClrMD in design/03.

## 2. Providers, keywords, levels

### 2.1 Providers

| provider | GUID | kind | level used | note |
|---|---|---|---|---|
| `Microsoft-DotNETCore-SampleProfiler` | `3c530d44-97ae-513a-1e6d-783e8f8e03a9` | native, not an EventSource | `Informational` | one event, id 0, template `Thread/Sample`, payload = `uint32 sampleType`; frames are an EventPipe **stack block** on that same event |
| `Microsoft-Windows-DotNETRuntime` | `e13c0d23-ccbc-4e12-931b-d9cc2eee27e4` | `NativeRuntimeEventSource` (native sinks + managed surface) | **`Verbose`** | JIT/IL-map/code-symbol events are `win:Verbose`; `Informational` silently drops them |
| `System.Runtime` | `49592c0f-5a05-516d-aa4b-a64e02026c89` | `EventSource` (`RuntimeEventSource`) | `Verbose`/`All` (EventListener) or `Informational` (EventPipe counters) | counters; see §5 |
| `System.Diagnostics.Metrics` | `20752bc4-c151-50f5-f27b-df92d8af5a61` | `EventSource` | not collected | listed because it is pre-registered at startup and appears in `EventSource.GetSources()` |

`Microsoft-DotNETCore-SampleProfiler` provider GUID is from `Microsoft.Diagnostics.Tracing.EventPipe.SampleProfilerTraceEventParser.ProviderGuid` (TraceEvent 3.2.8); the runtime registers it as a non-EventSource provider (`ep_config_get_sample_profiler_provider_name_utf8()`).

### 2.2 `Microsoft-Windows-DotNETRuntime` keywords (values from `src/coreclr/vm/ClrEtwAll.man`, dotnet/runtime main)

| keyword | value | DotSpark |
|---|---|---|
| `GCKeyword` | `0x1` | yes |
| `GCHandleKeyword` | `0x2` | no (handle churn is not a spark field) |
| `AssemblyLoaderKeyword` | `0x4` | yes |
| `LoaderKeyword` | `0x8` | yes |
| `JitKeyword` | `0x10` | yes |
| `NGenKeyword` | `0x20` | no |
| `EndEnumerationKeyword` | `0x80` | yes (rundown terminator) |
| `SecurityKeyword` | `0x400` | no |
| `AppDomainResourceManagementKeyword` | `0x800` | no |
| `JitTracingKeyword` | `0x1000` | no |
| `InteropKeyword` | `0x2000` | no |
| `ContentionKeyword` | `0x4000` | yes |
| `ExceptionKeyword` | `0x8000` | yes (`exception-count` cross-check) |
| `ThreadingKeyword` | `0x10000` | yes (managed thread identity) |
| `JittedMethodILToNativeMapKeyword` | `0x20000` | yes (only with `Verbose`) |
| `OverrideAndSuppressNGenEventsKeyword` | `0x40000` | no |
| `TypeKeyword` | `0x80000` | heap phase only |
| `GCHeapDumpKeyword` | `0x100000` | heap phase only |
| `GCSampledObjectAllocationHighKeyword` | `0x200000` | heap phase only |
| `GCHeapSurvivalAndMovementKeyword` | `0x400000` | heap phase only |
| `ManagedHeapCollectKeyword` | `0x800000` | no |
| `GCHeapAndTypeNamesKeyword` | `0x1000000` | heap phase only |
| `GCSampledObjectAllocationLowKeyword` | `0x2000000` | no |
| `PerfTrackKeyword` | `0x20000000` | no |
| `StackKeyword` | `0x40000000` | yes |
| `ThreadTransferKeyword` | `0x80000000` | no |
| `CodeSymbolsKeyword` | `0x400000000` | yes (IP→method without perfmap) |
| `EventSourceKeyword` | `0x800000000` | no |
| `CompilationKeyword` | `0x1000000000` | yes for C3 rundown session |
| `ProfilerKeyword` | `0x20000000000` | no |
| `AllocationSamplingKeyword` | `0x80000000000` | heap phase only |

Masks used by DotSpark:

| use | mask | decomposition |
|---|---|---|
| **S0 session mask (as implemented, `EventPipeCollector.Start`)** | `0x10A8019` | GC \| Loader \| Jit \| Exception \| JittedMethodILToNativeMap \| Type \| GCHeapAndTypeNames, at `EventLevel.Verbose` |
| S1 heap phase (bounded, not yet wired) | S0 \| `0x100000` \| `0x200000` \| `0x400000` \| `0x80000000000` | + GCHeapDump \| GCSampledObjectAllocationHigh \| GCHeapSurvivalAndMovement \| AllocationSampling |
| S2 rundown keyword of the session | `0x80020139` | `EventPipeSession.DefaultRundownKeyword` (`2147615033`), added automatically by `requestRundown: true` → `*DCStart*`/`*DCStop*` (Data Collection) events for everything already loaded |
| S3 sidecar mask (design/02) | `COR_PRF_MONITOR_GC \| _JIT_COMPILATION \| _CLASS_LOADS \| _MODULE_LOADS \| _ASSEMBLY_LOADS` | no cache searches |

Rationale for what is *not* in S0: `ContentionKeyword`/`ThreadingKeyword`/`CodeSymbolsKeyword`/`StackKeyword` are not consumed by the spark model in this iteration (contention and thread-id stitching have no wire field; code names come from S2 rundown + the symbolication chain, `design/04-symbolication.md`); `GCSuspendEEBegin/End`, `GCRestartEEBegin/End` arrive under `GCKeyword` as a by-product of the sampler's stop-the-world tick (§7.1) and are dropped at the parser.

`D2` reference (the other rundown shape, used by TraceEvent's own helper and available if a second session is ever needed): `TraceLog.EventPipeRundownConfiguration.Enable(DiagnosticsClient)` starts a separate rundown session with `new EventPipeProvider(ClrTraceEventParser.ProviderName, EventLevel.Informational, 89142578365L, null)` (`89142578365 == 0x14C14FCCBD`), `requestRundown: true`, 256 MB. DotSpark does not use it: the S2 in-session rundown costs no second connection and its `*DCStart*` events are what `TraceLog` consumes to name pre-session code.

### 2.3 Event ids DotSpark consumes (ids from `ClrEtwAll.man`)

| id | symbol | level | used for |
|---|---|---|---|
| 1 | `GCStart` | Informational | GC record start, `reason`/`type`/`count` payload |
| 2 | `GCEnd` | Informational | GC duration |
| 3 | `GCRestartEEEnd` | Informational | suspend/restart accounting (noise when C1 is on, §7.1) |
| 4 | `GCHeapStats` | Informational | post-GC generation sizes |
| 7 | `GCRestartEEBegin` | Informational | as 3 |
| 8 | `GCSuspendEEEnd` | Informational | as 3 |
| 9 | `GCSuspendEEBegin` | Informational | as 3 |
| 15 | `BulkType` | Informational | type names for heap phase |
| 16 | `GCBulkRootEdge` | Informational | root edges (heap phase) |
| 17 | `GCBulkRootConditionalWeakTableElementEdge` | Informational | CWT edges (heap phase) |
| 20 | `GCSampledObjectAllocationHigh` | Informational | allocation sampling (heap phase) |
| 32 | `GCSampledObjectAllocationLow` | Informational | not collected |
| 36 | `GCBulkRootCCW` | Informational | RCW/CCW roots (heap phase) |
| 38 | `GCBulkRootStaticVar` | Informational | static roots (heap phase) |
| 145 | `MethodJittingStarted` | **Verbose** | method→token, ties to JIT'd code |
| 190 | `MethodILToNativeMap` | **Verbose** | IL↔native offsets for line-level attribution |
| 260 | `CodeSymbols` | **Verbose** | not in S0; available for IP symbolication without perfmap if enabled |
| 270 | `EventSource` | Informational | enables EventSource-provider events inside the session |

Event 145/190/260 are `win:Verbose`; a session at `EventLevel.Informational` (the `dotnet-trace` default) does not deliver them. That is a silent data-loss mode, not an error: it shows up as "no JIT events", see D4 in §9.

### 2.4 Tick annotations (C10): an in-process event, not a provider

C10 is not an EventSource and not EventPipe: the game adapter owns the tick loop and calls `TickCompleted` on its own thread (`NullGameAdapter` supplies an empty one for plain .NET hosts). The semantics mirror `me.lucko.spark.common.tick.TickHook` / `TickMonitor` / `WindowStatisticsCollector` (tick counter, tick duration, world and player deltas); no spark code or provider names are reused (GPLv3). Because it is in-process, C10 exists only in the embedded/self mode — an out-of-process attach has no tick source, which is why `dotspark-ipc attach --only-ticks-over` warns (design/03 §1).

## 3. In-process counters (C4)

`RuntimeEventSource` (`[EventSource(Guid = "49592C0F-5A05-516D-AA4B-A64E02026C89", Name = "System.Runtime")]`, `src/libraries/System.Private.CoreLib/src/System/Diagnostics/Tracing/RuntimeEventSource.cs`) is constructed at startup by `EventSource.InitializeDefaultEventSources()` (called from `coreclr_initialize`), so an `EventListener` created in the target sees it immediately via `OnEventSourceCreated`, or later via `EventSource.GetSources()`.

Enable recipe (verified on .NET 10.0.12, this workstation):

```csharp
protected override void OnEventSourceCreated(EventSource s)
{
    if (s.Name == "System.Runtime")
        EnableEvents(s, EventLevel.Verbose, EventKeywords.All,
            new Dictionary<string, string?> { ["EventCounterIntervalSec"] = "1" });
}

protected override void OnEventWritten(EventWrittenEventArgs e)
{
    if (e.EventName != "EventCounters") return;
    var payload = (IDictionary<string, object>)e.Payload![0]; // System.Diagnostics.Tracing.EventPayload
    // payload["Name"], ["Mean"|"Increment"], ["IntervalSec"], ["CounterType"], ["Metadata"], ["DisplayUnits"], ["Series"], ["DisplayName"], ["Count"], ["Min"], ["Max"], ["StandardDeviation"]
}
```

Facts that constrain the implementation:

* The event name is exactly `EventCounters`; `Payload[0]` is an `EventPayload` implementing `IDictionary<string, object>`. Polling counters emit `Mean`/`StandardDeviation`/`Count`/`Min`/`Max`; incrementing polling counters emit `Increment`. Both carry `IntervalSec`, `Series` (`Interval=1000`), `CounterType`, `Metadata` (`ProviderName=...`), `DisplayUnits`, `DisplayName`, `Name`. (`CounterPayload`/`IncrementingCounterPayload` in `CounterPayload.cs`.)
* `EventCounterIntervalSec` is the *listener-side* argument; the source is polled by the EventCounter infrastructure at that cadence. `1` is the value used by `dotnet-counters` and by `src/tests/tracing/eventcounter/eventcounter.cs`.
* The counter callbacks themselves (`GC.GetGenerationSize`, `GC.GetGenerationBudget`, `GC.GetLastGCPercentTimeInGC`, `Exception.GetExceptionCount`, `Reflection.Assembly.GetAssemblyCount`) are **internal to CoreLib** (`src/coreclr/System.Private.CoreLib/src/System/GC.CoreCLR.cs` line 148: `internal static extern unsafe ulong GetGenerationSize(int gen)`). DotSpark consumes the *counter payload*, never calls these APIs. Do not attempt interop to them.
* Payload content per counted value is the counter's `Mean` (polling) or `Increment` (incrementing), already unit-scaled by the counter definition; DotSpark must not rescale except where §6 says so.
* Counters observed on .NET 10.0.12 with their `DisplayUnits`:

| counter | payload field | units | spark field |
|---|---|---|---|
| `cpu-usage` | Mean | % of *system* (`GetCpuUtilization()/ProcessorCount`) | `window.cpu_process`, `metrics.cpu_usage_process` |
| `working-set` | Mean | MB (value/1e6) | `system.memory.*` cross-check, `extra_platform_metadata` |
| `gc-heap-size` | Mean | MB | `platform.memory.heap.used` |
| `gc-committed` | Mean | MB | `platform.memory.heap.committed` |
| `gc-fragmentation` | Mean | % | `extra_platform_metadata` (viewer has no field) |
| `alloc-rate` | Increment | B/s | `platform.memory.alloc_bps_last1m/5m/15m`, `metrics.memory_allocation` |
| `time-in-gc` | Mean | % | `extra_platform_metadata` |
| `total-pause-time-by-gc` | Increment | ms (monotonic) | per-GC pause cross-check (C6) |
| `gen-0-size`/`gen-1-size`/`gen-2-size`/`loh-size`/`poh-size` | Mean | B | `platform.memory.pools[]` per-generation pools |
| `gen-0-gc-count`/`gen-1-gc-count`/`gen-2-gc-count` | Increment | count/min | GC counters in `platform.gc` + `system.gc` |
| `gen-0-gc-budget` | Mean | MB | `extra_platform_metadata` |
| `threadpool-thread-count` | Mean | count | `system.cpu.threads` cross-check |
| `threadpool-queue-length` | Mean | count | `extra_platform_metadata` |
| `threadpool-completed-items-count` | Increment | count/s | `extra_platform_metadata` |
| `monitor-lock-contention-count` | Increment | count/s | `extra_platform_metadata` |
| `active-timer-count` | Mean | count | `extra_platform_metadata` |
| `exception-count` | Increment | count/s | `network`-style series → `platform.gc`? no: `extra_platform_metadata` + window field |
| `assembly-count` | Mean | count | `extra_platform_metadata` |
| `il-bytes-jitted` | Mean | B | `extra_platform_metadata` |
| `methods-jitted-count` | Mean | count | `extra_platform_metadata` |
| `time-in-jit` | Increment | ms/s | `extra_platform_metadata` |

Counter names/GUID/callbacks verified in `RuntimeEventSource.cs`; the 27-name set was enumerated by running the listener over a .NET 10.0.12 process (see §11 evidence log).

On runtimes older than the counter's introduction the payload simply never appears; the collector treats "no payload for 3 consecutive intervals" as `Unavailable` for that field, not an error (D5).

## 4. Modes

### 4.1 pid modes

| mode | who runs the collector | channels |
|---|---|---|
| **self / embedded** — DotSpark collection runs inside the target process (NuGet reference, `DotSpark.Se` CringePlugin, or a test host) | `DotSparkSession` | C1 (self-pid session), C2, C3, C4, C6, C9 (if the sidecar is loaded in the same process), C10, C12 |
| **other-pid / attach** — `DotSpark.Ipc` in the DotSpark process | `DotSpark.Ipc` + remote ChannelHandles | C1, C2, C3, C5, C7, C8, C11, C12 (host-side), C13 |
| **startup-only** — cannot be enabled on a running process | launcher/`DotSpark.Cli` | C9, C7/C8 (env form), sampling-rate override, `DOTNET_DiagnosticPorts=suspend` |
| **file** | `DotSpark.Ipc` | C11 from `.dmp`/`.nettrace`/`.gcdump` |

`DiagnosticsClient(Environment.ProcessId)` (self-pid) is supported and was verified (sample-profiler session attached to the calling process). DotSpark uses self-pid only for smoke tests: in-process collection is strictly cheaper (§8).

### 4.2 Attach permission summary (details and failure mapping in design/03)

| channel | ptrace needed | user match | root/caps | OS support |
|---|---|---|---|---|
| C1/C2/C3/C5 (EventPipe) | no | same uid (or root) | no | Linux, macOS, Windows |
| C4/C6/C10 | n/a (in-process) | n/a | no | all |
| C7/C8 (perfmap) | no | same uid (writes `/tmp/perf-{pid}.map` in the *target*, path from target `TMPDIR`) | no | Linux, macOS |
| C9 (sidecar) | no (loaded by the runtime) | same uid | no | all CoreCLR |
| C11 (ClrMD live) | **yes** (`/proc/sys/kernel/yama/ptrace_scope`, or same-uid + `PR_SET_PTRACER`) | same uid | no (dump file mode) | Linux, macOS (task_for_pid + SIP caveats), Windows |
| C13 (perf_events) | no | n/a | **root** | Linux ≥ 6.4, glibc ≥ 2.27 |

### 4.3 Startup-only knobs DotSpark may set in the launcher

| variable | value | effect |
|---|---|---|
| `CORECLR_ENABLE_PROFILING` (or `DOTNET_ENABLE_PROFILING` on .NET 11+) | `1` | enable profiling |
| `CORECLR_PROFILER` (or `DOTNET_PROFILER`) | DotSpark profiler GUID | select the sidecar |
| `CORECLR_PROFILER_PATH` (or `DOTNET_PROFILER_PATH`, `_32`/`_64`) | absolute `.so`/`.dll` | load the sidecar |
| `DOTNET_PerfMapEnabled` | `3` perfmap, `2` jitdump, `1` both | C7/C8 without IPC |
| `DOTNET_PerfMapShowOptimizationTiers` | default `1` | appends `[<tier>]` to each perfmap symbol (§7.2) |
| `DOTNET_EventPipeThreadSamplingRate` | ms (`0` = runtime default) | C1 tick interval, process-global |
| `DOTNET_DiagnosticPorts` | `/path/sock,suspend` | pause at startup, then `SetStartupProfiler` + `ResumeRuntime` |
| `DOTNET_EnableEventPipe` + `DOTNET_EventPipeOutputPath` + `DOTNET_EventPipeCircularMB` + `DOTNET_EventPipeConfig` | `1`, path with `{pid}`, hex MB, `<provider>:<keyword>:<level>,…` | runtime-side session; default config = `Microsoft-Windows-DotNETRuntime:4c14fccbd:5`, `Microsoft-Windows-DotNETRuntimePrivate:4002000b:5`, `Microsoft-DotNETCore-SampleProfiler:0:5` |
| `DOTNET_EnableDiagnostics` | `0` disables everything | used by tests only |

The `CORECLR_*`/`DOTNET_*` prefix duality is documented in `dotnet/docs:docs/core/runtime-config/debugging-profiling.md` (".NET 11+ supports both; `DOTNET_` is the new standard").

### 4.4 DotSpark-owned sidecar configuration

`DOTSPARK_PROFILER_LOG` (log destination) read by the sidecar at `Initialize`; for attach the same value is carried as the `AttachProfiler` `additionalData` and read from `InitializeForAttach(int, ReadOnlySpan<byte> clientData)` (see design/02 §3). Attach is the default path: the library is bundled by `DotSpark.Common` under `runtimes/<rid>/native/` and loaded by `Collection/SidecarAttach` unless the target already carries it.

### 4.5 Bounded phases

| phase | channels added | bounded by |
|---|---|---|
| allocation sampling | C2 with the S1 mask, C9 `ObjectAllocated` | session duration, sampling rate |
| heap census | C11 (ClrMD live / dump) or the `dotnet-gcdump` reader (design/03); an EventPipe heap-dump decode over the S1 mask is designed but not implemented (design/03 J2) | one shot, `dotnet-ipc heap` only |
| native frames | C13 | Linux + root only |

## 5. Buffers

| session | circular buffer | provider count | rationale |
|---|---|---|---|
| C1+C2+C3 main session (`EventPipeCollector.Start`) | **256 MB** (`circularBufferSizeMB: 256`), `requestRundown: true`, `requestStackwalk: true` | 3 (`Microsoft-DotNETCore-SampleProfiler` Informational, `Microsoft-Windows-DotNETRuntime` Verbose @ `0x10A8019`, `System.Runtime` Informational counters @ `EventCounterIntervalSec=10`) | measured volume: 6 s of an idle-ish 9-thread process ⇒ 64 k events of which 45 k are samples; 256 MB keeps a 30 s attach window with the heap-phase mask headroom |
| C5 counters (standalone session, only when C1's session is not used) | 8 MB | 1 | 27 counters × 1/10 s |
| C4 in-process | n/a — no buffer; the listener is called on the writer thread | n/a | zero copy |
| C9 sidecar ring | 4096 `ProfilerEvent` slots (48 B each, 192 KB pinned) | n/a | fixed, overwritten in place; readers must tolerate a torn slot (design/02 §6) |
| C7/C8 | n/a (kernel-side file; DotSpark only reads) | n/a | file grows monotonically while enabled; `DisablePerfMap` closes it |

Both session knobs are mandatory and explicit: `EventPipeSessionConfiguration(providers, circularBufferSizeMB, requestRundown: true, requestStackwalk: true)`. The convenience overload `DiagnosticsClient.StartEventPipeSession(providers, requestRundown, circularBufferMB)` is **not** used by DotSpark: it forwards to an `EventPipeSessionConfiguration` whose stackwalk/rundown treatment is a library default that has changed between client versions. DotSpark always constructs the configuration explicitly so that `requestRundown: true` and `requestStackwalk: true` are visible at the call site and independent of the client version. Without a stackwalk request, .NET 10 emits `ThreadSample` events that carry no stack blocks at all; the measured working construction is `new EventPipeSessionConfiguration(providers, circularBufferSizeMB: 256, requestRundown: true, requestStackwalk: true)`.
`DiagnosticsClient`'s own default buffer is 256 MB (`DefaultCircularBufferMB = 256`); DotSpark still passes the number so trace size stays a design decision.

## 6. Field → channel mapping

Absence semantics: *must* = session is degraded and the field is filled with the documented fallback; *optional* = omitted from the proto when unavailable (viewer handles it).

### 6.1 `SamplerMetadata`

| field | source | transform |
|---|---|---|
| `start_time`, `end_time`, `number_of_ticks` | C1/C10 | monotonic ms at first/last sample; ticks from the tick annotation stream when present, else sample count |
| `interval` | C1 | tick interval in ms (1 by default; read from the session config, not from the runtime) |
| `thread_dumper` | C1 | `ALL` unless the CLI asks for a subset; thread ids are *managed* thread ids from C2 `Threading` events, matched to OS tids via C9 `ThreadAssignedToOSThread` when available |
| `data_aggregator` | C10 | `SIMPLE`/`TICKED` from `IGameAdapter` capability; `thread_grouper=BY_NAME` |
| `platform_metadata.type` | static | `APPLICATION` |
| `platform_metadata.name` | static | `dotspark` |
| `platform_metadata.brand` | static | `dotspark` |
| `platform_metadata.version` | static | assembly informational version |
| `spark_version` | static | the spark viewer compatibility version DotSpark targets (design/05) |
| `spark_data_version` | static | proto data version constant |
| `sampler_mode` | static | `EXECUTION` (allocation mode is a separate bounded phase, §4.5) |
| `sampler_engine` | static | `ASYNC` (the enum's non-Java member; there is no .NET member) |
| `sampler_engine_version` | static | `DotSparkSession.EngineVersionString` = `dotspark/1.0 (EventPipe sample profiler + CLR events)` |
| `comment` | CLI `--comment` | direct |
| `server_configurations` | C10 (`IGameAdapter`) | JSON-encoded values (the viewer `JSON.parse`s every value: `MetadataDetail.tsx`) |
| `sources` | static | DotSpark plugin/manifest metadata |
| `extra_platform_metadata` | `DotSparkSession.BuildExtraMetadata` + `IGameAdapter.ExtraMetadata` | every value is a JSON document (the viewer `JSON.parse`s each: `MetadataDetail.tsx`) and the **Misc** tab appears only when there is at least one entry. Keys written today: `dotspark.engine`, `dotspark.samples`, `dotspark.droppedSamples`, `dotspark.gcCollections`, `dotspark.totalPauseMs`, `dotspark.perfmap` (`on-demand`/`off`), `dotspark.durationMs`, `dotspark.managedMethods`, plus `dotspark.error` (EventPipe reader fault), `dotspark.lastGc` (`gen:reason:ms`), and the sidecar keys (`dotspark.sidecar.events|gc|jit|log|error`) when the sidecar is connected |
| `metrics` | C4/C12 + spark `Metrics` cadence | 10 s interval, 1 h retention (`Metrics.INTERVAL_MILLIS`, `Metrics.RETENTION`) |

### 6.2 `PlatformStatistics`

| field | channel | transform |
|---|---|---|
| `memory.heap.used` | C4 `gc-heap-size` (MB) → bytes | ×1e6; fallback C6 `HeapSizeBytes` |
| `memory.heap.committed` | C4 `gc-committed` | ×1e6 |
| `memory.heap.max` | C6 `TotalAvailableMemoryBytes` | `MemoryUsage.max` semantics: container/GC limit, absent if `0` |
| `memory.non_heap.used` | C12 `/proc/{pid}/status` `VmRSS` − heap used, or `Process.WorkingSet64` − heap | best-effort; omit if negative |
| `memory.pools[]` | C4 `gen-{0,1,2}-size`, `loh-size`, `poh-size`, `gen-0-gc-budget` | one pool per generation, `name` = `gen0|gen1|gen2|loh|poh`; `collection_usage` = byte delta across each GC (C6 `GenerationInfo[i].SizeBeforeBytes/SizeAfterBytes`) |
| `memory.alloc_bps_last{1,5,15}m` | C4 `alloc-rate` (Increment, B/s) | `RollingAverageValues` from the counter history; mean/max/min/median/p95 over the window |
| `gc[<name>]` | C4 `gen-{n}-gc-count`, `total-pause-time-by-gc`, C6 | `total` = count, `avg_time` = pause ms / count (C6 `PauseDurations`), `avg_frequency` = count/minute |
| `uptime` | C12 | ms since process start (`Process.StartTime` / `/proc/{pid}/stat` starttime, monotonic-derived) |
| `tps`, `mspt`, `ping`, `player_count`, `world`, `online_mode` | C10 | require `IGameAdapter`; omitted when the adapter reports not-applicable (`DotSpark.Se` throws until implemented — deliberate) |

### 6.3 `SystemStatistics`

| field | channel | transform |
|---|---|---|
| `cpu.threads` | C4 `threadpool-thread-count` / C12 `/proc/{pid}/stat` `num_threads` | prefer C12 (all threads, not just pool) |
| `cpu.process_usage.last1m/.last15m` | C12 | mean of `cpu-usage` (C4) over 1/15 min windows |
| `cpu.system_usage.last1m/.last15m` | C12 | `/proc/stat` aggregate busy delta (Linux); `sysctl kern.cp_time` (macOS); `GetSystemTimes` (Windows) |
| `cpu.model_name` | C12 | `/proc/cpuinfo` `model name` (Linux) |
| `memory.physical.used/total` | C12 | `/proc/meminfo` `MemTotal-MemAvailable` (Linux), `GlobalMemoryStatusEx` (Windows) |
| `memory.swap.used/total` | C12 | `/proc/meminfo` SwapTotal/SwapFree |
| `gc` | C4 | system-wide: same GC counters; per-GC name key (`gen0`,`gen1`,`gen2`,`background`) |
| `disk.used/total` | C12 | `DriveInfo` over the target's working directory + `TMPDIR` (artifacts land there; the viewer renders one disk row) |
| `os.arch/name/version` | C12 | `RuntimeInformation.OSArchitecture/OSDescription` |
| `java.*` | C12 | mapped from .NET: `vendor` = `Microsoft`, `version` = `Environment.Version`, `vendor_version` = `RuntimeInformation.FrameworkDescription`, `vm_args` = the target's `Environment.GetCommandLineArgs()` joined — the viewer gates its **JVM Flags** tab on `systemStatistics.java.vmArgs` being non-empty |
| `jvm.name/vendor/version` | C12 | `coreclr` / `Microsoft` / `RuntimeInformation.FrameworkDescription` |
| `net[<iface>]` | C12 | `NetworkInterface.GetIPStatistics()` deltas → rx/tx bytes+packets per second rolling averages |
| `uptime` | C12 | as `platform.uptime` |

### 6.4 `WindowStatistics` (one entry per window id in `SamplerData.time_windows`)

Window ids follow spark exactly: `ProfilingWindowUtils.WINDOW_SIZE_SECONDS = 60`, `monotonicTimeToWindow(t) = (int)((t + WINDOW_ADJUSTMENT_MILLIS) / 60_000)` with a per-run random adjustment in ±30 s. DotSpark implements this in `SampleModel` (`Sampling/SampleModel.cs`: `WindowSizeMs = 60_000`, doc comment `window id is (unixMs + jitter) / 60000`), with the jitter drawn once per session in the `SampleModel` constructor (`Random.Shared.Next(-30_000, 30_000)` from `DotSparkSession`) and exposed as `SampleModel.WindowJitterMs`. The jitter is *not* written to the artifact — reproducing the window ids of a `.sparkprofile` needs it, so recording it is an open item (§11 O8).

| field | channel | transform |
|---|---|---|
| `ticks` | C10, else C1 | tick annotations in the window; when `IGameAdapter` reports no ticks, count of distinct sample timestamps |
| `cpu_process` | C4/C12 | mean `cpu-usage` over the window |
| `cpu_system` | C12 | mean system CPU over the window |
| `tps` | C10 | `ticks / duration_s` |
| `mspt_median`, `mspt_max` | C10 | median/max tick duration in the window |
| `players`, `entities`, `tile_entities`, `chunks` | C10 | last observed values in the window |
| `start_time`, `end_time`, `duration` | derived | `windowId*60000 - adjustment`, +60 s, duration = `WINDOW_SIZE_SECONDS * 1000` (matches `WindowStatisticsCollector`) |

Every id in `time_windows` MUST have a `time_window_statistics` entry (AGENTS.md non-negotiable: the viewer renders from it). Windows with no samples produce an entry with zeros and no stack data.

### 6.5 `Metrics` (metric series, 10 s cadence, 1 h retention)

| series | channel |
|---|---|
| `tps`, `tick_duration`, `world_info`, `player_ping` | C10 |
| `cpu_usage_process` | C4 `cpu-usage` (Mean) |
| `cpu_usage_system` | C12 |
| `memory_usage_heap` | C4 `gc-heap-size`, `gc-committed` |
| `memory_usage_non_heap` | C12 |
| `memory_allocation` | C4 `alloc-rate` |

### 6.6 `HeapData`

`HeapEntry{type, instances, size}` only — flat per-type census (`spark_heap.proto`; the viewer's `heap/HeapTable.tsx` renders exactly `order|instances|size|type`). No roots/dominators exist in the wire format, so C11 need not compute dominators. Channel selection: ClrMD live (`DataTarget.AttachToProcess`, needs ptrace), ClrMD dump, or the `dotnet-gcdump` reader for `.gcdump` (no ptrace) — see design/03 §5. An EventPipe heap-dump decode (mask S1) for the no-ptrace, no-tool case is designed but not implemented (design/03 J2).

## 7. Per-channel mechanics worth pinning down

### 7.1 Sample profiler (C1)

* The provider emits **one event per managed thread per tick** (`ep_rt_coreclr_sample_profiler_write_sampling_event_for_threads` walks `ThreadStore::GetThreadList`, calling `ep_write_sample_profile_event` per thread). Measured: 47 296 events / 6.01 s on a 9-thread process; 7 863 events/s.
* Sampling is **stop-the-world**: the sampler thread calls `ThreadSuspend::SuspendEE(SUSPEND_OTHER)`, walks every managed stack, then `RestartEE`. Measured corollary: 5 529 `GCSuspendEEBegin/End` + `GCRestartEEBegin/End` per 6 s (≈926 ticks/s ⇒ 1 ms) in the same session, i.e. **4 extra runtime events per tick whenever `GCKeyword` is enabled**. Those four ids (3, 7, 8, 9) are parsed and discarded.
* Tick interval default is 1 ms (`_sampling_rate_in_ns = NUM_NANOSECONDS_IN_1_MS` in `ep-sample-profiler.c`; `ep.c` sets it from `DOTNET_EventPipeThreadSamplingRate` else 1 000 000 ns, 5 000 000 ns when `PERFTRACING_DISABLE_THREADS`). The `dotnet/docs` page for `DOTNET_EventPipeThreadSamplingRate` states a 10 ms default for .NET 11+; the two disagree — see §11 O1.
* There is **no per-session knob** for the rate: `EventPipeSessionConfiguration` has no sampling-rate member and the provider takes no arguments. The only lever is the target's environment.
* **Frames arrive as EventPipe stack blocks on the sample event.** The companion `ThreadStackWalk` event of `SampleProfilerTraceEventParser` is **never emitted on .NET 10** — measured 0 `ThreadStackWalk` against 19 268 `ThreadSample` events, with `RequestStackwalk` true or false, `EventLevel` Informational or Verbose, and `DOTNET_EventPipeEnableStackwalk=1`. Nothing in DotSpark subscribes to `ThreadStackWalk`, and any design text that claims frames arrive as a second event is stale.
* The payload is 1 `uint32` sample type (`EP_SAMPLE_PROFILER_SAMPLE_TYPE_MANAGED`/`EXTERNAL`, surfaced as `ClrThreadSampleType`); the stack is the event's stack block, bounded by `EP_MAX_STACK_DEPTH = 100` (`ep-types-forward.h`).
* Reading route (this is the only one that yields frames):
  ```csharp
  using var log = TraceLog.CreateFromEventPipeSession(session);       // TraceLogEventSource
  new SampleProfilerTraceEventParser(log).ThreadSample += OnThreadSample;
  log.Clr.GCStart += …; log.Clr.MethodLoadVerbose += …; log.Dynamic.All += …;
  log.Process();
  // OnThreadSample: var stack = data.CallStack();
  //   TraceCallStack.Depth / CodeAddress (innermost) / Caller (walks outward)
  //   TraceCodeAddress.Address / FullMethodName / Method / ModuleName / ModuleFilePath / ILOffset
  ```
  `TraceLogExtensions.CallStack(this TraceEvent)` (`Microsoft.Diagnostics.Tracing.Etlx`) only works on events from a `TraceLog`-backed source; a `TraceLogEventSource` also exposes the `Clr` and `Dynamic` parsers, so GC/counter handlers subscribe on the same object.
* A `TraceLogEventSource` is a **real-time** session: `TraceLog.Events` enumeration throws `NotSupportedException: Enumeration is not supported on real time sessions` and `TraceLog.SessionDuration` is meaningless (−150 234 s measured). Times come from `ev.TimeStampRelativeMSec` anchored to the session's wall-clock start (`EventPipeCollector._startUnixMs`).
* **Sample weight** is the measured delta since that thread's previous accepted sample, clamped to `1..100_000` µs; only the first sample for a thread uses the configured fallback `DotSparkOptions.IntervalMicros` (default `4_000` µs). `SampleModel.AddSample` adds the weight directly to the thread's and every frame's per-window inclusive time (no interval snapping, no tick quantisation), which is the same inclusive-time model spark's execution sampler produces; a thread sampled while blocked in the runtime therefore contributes small weights, and a thread that missed samples contributes a larger one.
* **Names come from the rundown, consumed by `TraceLog` itself.** With `requestRundown: true` the session carries `Microsoft-Windows-DotNETRuntimeRundown` Data Collection events (measured ids 144/150/152/154/156/187 for module/method DC start/stop). `ClrTraceEventParser` does not map that provider — `TraceLog` consumes it internally, which is why `TraceCodeAddress.FullMethodName` resolves managed names for code that was JIT'd before the session started, with no rundown handling in DotSpark code. The collector *additionally* maps `log.Clr.MethodLoadVerbose` and `log.Clr.MethodDCStartVerboseV2` into `ManagedMethodTable` (address range → module/class/method/signature) for the symbolication chain.
* **Verbose level is load-bearing**: for the same provider/keyword set, `MethodLoadVerbose`/`MethodDCStartVerboseV2` deliver 0 events at `EventLevel.Informational` and 257 at `Verbose`. The CLR provider is therefore enabled at `Verbose` with the tight `S0` mask (§2.2) — the level widens what is *enabled*, the mask keeps the volume down.
* Measured frame naming quality (`TraceCodeAddress.FullMethodName`): `Program.<Main>$`, `Program+<>c__DisplayClass0_0.<<Main>$>b__1`, `System.Number.NumberToString`, `System.String.JoinCore`. `TraceCodeAddress.ModuleName` yields the assembly name (`busy`) for JIT'd user code and the synthetic `ManagedModule` for framework JIT code; resolving that synthetic name from rundown module events is a follow-up (§11 O8).
* **Sample loss is real and expected**: ~33% of `ThreadSample` events yield no usable stack (`data.CallStack()` null, or every frame unresolved) and are counted as dropped, surfaced as `dotspark.droppedSamples` (§6.1/§9). Zero resolvable frames is also what an idle process produces — a sleeping target emits sample events with empty/short stacks.
* Samples that the adapter's tick filter rejects are dropped too: `TickFilter.Accept(unixMs)` (`Collection/TickFilter.cs`) keeps only samples inside ticks at or above `--only-ticks-over <ms>`, which is how the "only ticks over" aggregation mode is fed.
* Thread names for grouping come from `ThreadNameMap` (`Collection/ThreadNameMap.cs`), which reads `/proc/{pid}/task/*/comm` on Linux and falls back to `Thread {tid}`.

### 7.2 perfmap (C7) / jitdump (C8)

* Request: `new DiagnosticsClient(pid).EnablePerfMap(PerfMapType.All /* 1 */)` — `None=0`, `All=1` (perfmap+jitdump), `JitDump=2`, `PerfMap=3`; `DisablePerfMap()` closes the map. DotSpark asks for `All` (not `PerfMap`) because R2R/precompiled ranges only reach the jitdump; `PerfMapBootstrap` is the only caller. On-demand enable replays existing state: `PerfMap::Enable(type, sendExisting: true)` re-emits JIT'd methods from the code-heap iterator, and (jitdump only) R2R methods via `LogPreCompiledMethod`.
* Files: `/tmp/perf-{pid}.map` (`PerfMap::OpenFileForPid`), `/tmp/jit-{pid}.dump` (`PAL_PerfJitDump_Start` → `%s/jit-%i.dump`). `perfinfo-{pid}.map` (R2R symbol map, `type;value` lines) is still described by `dotnet/docs:docs/core/runtime-config/debugging-profiling.md` but the current `perfmap.cpp` has no writer for it — treat it as [unverified]/optional.
* Line format: `FMT_CODE_ADDR " %zx %s\n"` with `FMT_CODE_ADDR = "%p"`, i.e. `0x<hex addr> <hex size> <symbol>`. Verified sample lines from a probe build:

  ```
  0x7f63f0771860 8f5 void [probe2] Program::<Main>$(string[])[QuickJitted]
  0x7f63f0772250 84 instance void [probe2] Program+<>c::<<Main>$>b__0_0()[QuickJitted]
  0x7f63f07b620000 110 stub InitThreadManagerPerfMapData<JIT_CopiedWriteBarriers>
  ```

  Two traps: (a) the address carries `0x`, the size does not (both hex); (b) the symbol may end with an optimization-tier suffix, because `DOTNET_PerfMapShowOptimizationTiers` defaults to `1`. Suffix values come from `PrepareCodeConfig::GetJitOptimizationTierStr`: `Unknown|MinOptJitted|Optimized|QuickJitted|OptimizedTier1|OptimizedTier1OSR|InstrumentedTier|InstrumentedTierOptimized` (so the widely quoted `[Tier1]` is really `[OptimizedTier1]`). `PerfMapReader` MUST strip a trailing `[...]` before parsing the `[Assembly] Type::Method(args)` part.
* Stub entries (`stub <Name>`) are emitted when `PerfMapStubGranularity` allows; they are not methods and must not enter the method table.
* R2R/precompiled methods are **not** written to the perfmap file; only the jitdump path logs them (`LogPreCompiledMethod` only calls `PAL_PerfJitDump_LogMethod`).
* Reading model: the file is append-only and rewritten from scratch on re-enable; `PerfMapReader` tails it (100 ms poll) remembering the last byte offset, and rebuilds the whole range index when the file length shrinks (re-enable).

### 7.3 Per-GC records (C6)

`GC.GetGCMemoryInfo()` returns info for the last GC; `Index` increments by 1 per GC and `0` means "no GC yet". Poll at 250 ms in the target/host and emit a record whenever `Index` changes; if two GCs complete between polls the record for the first is lost (the API has no queue) — acceptable because C2 `GCStart/GCEnd` supplies the per-GC timeline and C6 supplies the memory numbers. Fields used: `Generation`, `HeapSizeBytes`, `FragmentedBytes`, `TotalCommittedBytes`, `PromotedBytes`, `PinnedObjectsCount`, `FinalizationPendingCount`, `MemoryLoadBytes`, `TotalAvailableMemoryBytes`, `HighMemoryLoadThresholdBytes`, `PauseDurations`, `PauseTimePercentage`, `GenerationInfo[i].{SizeBeforeBytes,SizeAfterBytes,FragmentationBeforeBytes,FragmentationAfterBytes}`. Verified: `GenerationInfo.Length == 5` (gen0/1/2/loh/poh), `PauseDurations.Length == 2` after a gen0 collection, `Index` = 1 after one `GC.Collect(0)`.
`GCKind.Any/Background/NonBackground` select the record kind; DotSpark uses `Any`.

### 7.4 Coverage matrix (which channel can name what)

| code kind | C1 stack IPs | C2 CodeSymbols | C2 ILToNativeMap | C3 rundown | C7 perfmap | C8 jitdump | C9 sidecar |
|---|---|---|---|---|---|---|---|
| JIT'd before session | ✔ | ✘ | ✘ | ✔ | ✔ (on-demand enable replays) | ✔ | ✔ |
| JIT'd during session | ✔ | ✔ | ✔ (Verbose) | ✔ | ✔ | ✔ | ✔ |
| R2R / precompiled | ✔ | [unverified] | ✘ | ✔ (`MethodDCStopVerbose` covers R2R? no — see O3) | ✘ | ✔ | [unverified] |
| Native library frames | ✔ (IPs only) | — | — | — | ✘ | ✘ | ✘ (sidecar resolves managed only) |

## 8. Wiring in `DotSpark.Common`

### 8.1 Ownership

There is no generic collector registry: `DotSparkSession` (`Api/DotSparkSession.cs`) is the single orchestrator and holds the collectors as fields. Each collector is a concrete class over the shared `CollectionContext`:

| type | start | stop / flush | failure surface |
|---|---|---|---|
| `EventPipeCollector` (C1+C2+C3+C5) | `Start()` — opens the session, spawns the reader task | `Stop()` — `session.Stop()`, waits ≤5 s for the reader, nulls the session | `LastError` string; the session continues |
| `RuntimeCounterListener` (C4) | constructed only when `IsSelf && EnableRuntimeCounters` | `Dispose()` | absent when remote (by design) |
| `GcPoller` (C6) | `Start()` keeps a `PeriodicTimer` loop | `Stop()`; `Poll()` forces one final sample | swallows and records |
| `PerfMapBootstrap` (C7/C8) | `TryEnable(pid, out error)` returns bool | `Disable(pid)` | `dotspark.perfmap` = `on-demand`/`off`; the enable error string is not yet surfaced (open item §11 O9) |
| sidecar (C9) | `ProfilerControlHost.TryConnect(path, out control, out error)` | reads counters/log at `Stop()` (`CaptureSidecar`) | error string into `dotspark.sidecar.error` |
| `IGameAdapter` (C10) | `adapter.TickCompleted += OnTick` | unsubscribe | adapter may throw `NotSupportedException` (`DotSpark.Se`) |

`Start()` order is: perfmap → sidecar → subscribe ticks → EventPipe → set model bounds. `Stop()` order is: unsubscribe ticks → `EventPipeCollector.Stop()` → counters → final `GcPoller.Poll()` → finalize window statistics → perfmap disable → sidecar capture. Nothing is restarted; a failed channel is recorded in `extra_platform_metadata` and stays off (I1).

### Tick timeline bands (see design/12)

- The paused window is a **band**, not a component: `EventPipeCollector` turns
  `GCSuspendEEStart`→`GCRestartEEStop` into a `gc_pause` band, and `SidecarLogTailer` turns the sidecar's
  `suspend-started`→`resume-finished` pairs into `gc_pause`/`ee_suspend` bands (reason-tagged, so a debugger
  suspension is not blamed on GC). Both are unioned per tick, so the same pause reported twice counts once.
- Bands are attributed to the tick **period** (wall since the previous tick end), while the instrumentation
  residual is computed against the tick **body** (`frame_ms`); `idle_ms` closes the period partition.

### Ring buffer and retention (background profiler)

- `SampleModel` **is** the ring: it retains `HistoryWindows` windows of 60 s (`DotSparkOptions.BackgroundWindows`,
  default 60 = one hour, matching spark's 60 x 60 s background history). The rule is exact-N: pruning keeps the
  newest window plus `HistoryWindows - 1` preceding ones (`cutoff = newest - HistoryWindows + 1`), so
  `RetainedWindowCount <= BackgroundWindows` holds at all times.
- Window ids are `(unixMs + jitter) / 60000`; node `times` arrays are dense and indexed by `windowId - baseWindow`.
  Every prune shifts those arrays left and shrinks the window budget, so an export after pruning costs the same as
  one before it.
- Pruning evicts, bottom-up: nodes with zero retained time and no children (inclusive times mean an empty parent
  implies empty children), threads whose roots are all evicted, and `WindowStatistics` older than the cutoff.
  **Leaves must never allocate a child map**: an empty-but-present map reads as "has children" and makes every leaf
  unevictable, which turns a long background run into an unbounded leak.
- Who prunes: a game host prunes on `TickCompleted`; hosts without ticks rely on the session prune timer
  (`DotSparkOptions.PruneIntervalSeconds`, default 60). `DotSparkSession.Ring` exposes
  `(Windows, Nodes, Samples)` so a host can watch the bound stay flat.
- Every export prunes first (`Stop` and `TakeSnapshot` call `PruneAt(now)`): the timer only bounds memory *between*
  exports, so between two ticks a window boundary can pass and an export would otherwise report `cap + 1` windows
  (measured: cap 3, export showed 4 before this rule was added).
- Dropped samples are not an error path: a drop is a sample whose stack was unreachable (`ev.CallStack()` null) or had
  no resolvable frame. On a native-bound process that ratio can exceed 90% (measured 1.9M dropped / 55k kept while
  profiling a mostly-idle host), while a compute-bound target sits near 12% (bench runs). `dotspark.droppedSamples`
  is the honest denominator to check before reading a profile as "no CPU in managed code".
- Snapshotting: `DotSparkSession.TakeSnapshot(path?)` exports the retained history **without stopping collection**
  (it refreshes the bounds to *now*), which is the spark background workflow (keep rolling, export on demand);
  `Stop()` is the finalizing export. Exports carry `dotspark.retainedWindows`, `dotspark.ringWindows`,
  `dotspark.nodes` and, for snapshots, `dotspark.snapshotAgeMs`.
- Measured with `--retain 2`: retained windows never exceeded 2 and the node count plateaued instead of growing
  (see design/08 for the rotation scenario command).

`CollectionContext` (`Collection/CollectionContext.cs`) is the shared write target: `Options`, `Model` (`SampleModel`), `Resolvers` (`SymbolResolverChain`), `ManagedMethods` (`ManagedMethodTable`), `TickFilter`, `Pid`/`IsSelf`, `ThreadNames` (`ThreadNameMap`), `Series` (`MetricSeriesStore`), the running counters (`SampleCount`, `DroppedSamples`, `GcCounts[3]`, `GenerationSizes[5]`, `HeapSizeBytes`, `GcCommittedBytes`, `PromotedBytes`, `PinnedObjects`, `AllocatedBytes`, `TotalPauseMs`, `CpuProcessPercent`, `WorkingSetBytes`), and `GcRecords` (list of `GcRecord(int Generation, string Reason, double StartRelativeMs, double DurationMs, bool Completed)`).

### 8.2 Files (as built)

| file | type(s) | responsibility |
|---|---|---|
| `Collection/CollectionContext.cs` | `CollectionContext`, `GcRecord` | per-session shared state and the GC record list (§8.1) |
| `Collection/EventPipeCollector.cs` | `EventPipeCollector` | C1/C2/C3/C5: one session, three providers, `TraceLog.CreateFromEventPipeSession` pump, sample→`SampleModel`, GC→`CollectionContext`, `MethodLoadVerbose`/`MethodDCStartVerboseV2`→`ManagedMethodTable`, `Dynamic` counters→`CollectionContext`/`MetricSeriesStore` |
| `Collection/RuntimeCounterListener.cs` | `RuntimeCounterListener : EventListener` | C4 in-process counters on the `System.Runtime` EventSource |
| `Collection/GcPoller.cs` | `GcPoller` | C6 `GC.GetGCMemoryInfo()` polling; the only writer of `HeapSizeBytes`-by-GC/handle counts when C5 is silent |
| `Collection/PerfMapBootstrap.cs` | `PerfMapBootstrap` | C7/C8: `EnablePerfMap(PerfMapType.All)` / `DisablePerfMap()` (All, not PerfMap: R2R ranges only reach the jitdump) |
| `Collection/TickFilter.cs` | `TickFilter` | `--only-ticks-over` gate applied to every sample before it reaches the model |
| `Collection/ThreadNameMap.cs` | `ThreadNameMap` | `/proc/{pid}/task/*/comm` → thread names for grouping; `Thread {tid}` fallback |
| `Sampling/SampleModel.cs` | `SampleModel`, `Frame`, `FrameCategory` | thread tree → per-window inclusive times; `AddSample(group, frames, unixMs, weight)`, `SetBounds(start, end)` |
| `Sampling/ThreadGrouper.cs` | `ThreadGrouper`, `ThreadGroupingKind` | spark's `ThreadGrouper` semantics: by-pool / by-name / as-one |
| `Sampling/MetricSeriesStore.cs` | `MetricSeriesStore` | 10 s metric series with spark's 1 h retention (`Metrics.INTERVAL_MILLIS`, `Metrics.RETENTION`) |
| `Symbolication/*` | `SymbolResolverChain`, `ManagedMethodTable`, `PerfMapResolver`, `ElfSymbolResolver`, `NativeModuleMap`, `UnknownSymbolResolver`, `ISymbolResolver`, `SymbolQuery`, `SymbolResult`, `SymbolKind` | IP → frame, in that order; never fails (design/04) |
| `Api/DotSparkSession.cs` | `DotSparkSession`, `SparkEnvironment` | orchestration, tick stream, artifact production, sidecar capture |
| `Api/DotSparkOptions.cs` | `DotSparkOptions`, `ThreadGrouping`, `ThreadSelection` | intervals, grouping/selection, toggles (`EnablePerfMap`, `EnableRuntimeCounters`, `EnableProfilerSidecar`, `ProfilerPath`), viewer endpoints |
| `Profiler.Abstractions/*` | `IDotSparkProfilerControl`, `ProfilerControlHost`, `ProfilerEvent`, `NativeBuffer` | the sidecar control contract and its host-side loader (design/02) |

### 8.3 Threading

| producer | thread | sink |
|---|---|---|
| C1/C2/C3/C5 pump | one `Task.Run(ReadLoop)`, blocked in `TraceLogEventSource.Process()` | `SampleModel.AddSample` under `EventPipeCollector._gate`; `CollectionContext` fields |
| C4 | the EventCounter poll thread (runtime-owned) | `CollectionContext` fields, `MetricSeriesStore.Record` |
| C6 | `PeriodicTimer` callback | `CollectionContext` fields |
| C7 | `PerfMapResolver.Refresh()` on the calling thread (start/stop) | range index swap |
| C9 | read on demand at `Stop()` | `extra_platform_metadata`, GC reasons |
| C10 | the game thread (`adapter.TickCompleted`) | `TickFilter`, `SampleModel` window statistics, `SparkEnvironment` |

Per-thread weight state (`_lastSampleMs`) is only touched from the reader task, so the only cross-thread structure is `SampleModel`, which takes `EventPipeCollector._gate` for the sample path. Samples are stamped with `_startUnixMs + TimeStampRelativeMSec` — one wall-clock origin for the whole session, which is also what the window id function uses.

### 8.4 `EventsLost` and non-restart policy

`EventPipeEventSource.EventsLost > 0` means the runtime dropped events for this session (buffer too small for the burst). The reader's own faults land in `EventPipeCollector.LastError`, which `BuildExtraMetadata` surfaces as `dotspark.error`; `EventsLost` itself is not yet surfaced (open item §11 O9). DotSpark does **not** auto-restart the session (a restart loses the suspend/restart accounting and shifts the sample timeline); the next session gets a larger buffer.

## 9. Failure and degradation table

| id | condition | detection | degradation | data consequence |
|---|---|---|---|---|
| D1 | `DOTNET_EnableDiagnostics=0` or diagnostics disabled | `DiagnosticsClient` connect throws `ServerNotAvailableException`; no socket in `GetPublishedProcesses()` | C1/C2/C3/C5 off | no stacks, no markers; counters still available if embedded |
| D2 | target not .NET (no CLR) | `GetPublishedProcesses()` lacks the pid; ClrMD `DataTarget.AttachToProcess` finds no runtime | all managed channels off | session refuses with `NotManagedProcess` |
| D3 | NativeAOT target | `AttachProfiler` fails; `ProcessInfo`/module list has no CoreCLR; EventPipe may exist | C9 unavailable | rely on C1/C2 (if diagnostics exist) + C7 |
| D4 | provider enabled at `Informational` by mistake | `ManagedMethodTable` stays empty and no `MethodLoadVerbose`/`MethodDCStartVerboseV2` events arrive | JIT/method metadata lost | stack symbolication falls back to the rundown and the perfmap |
| D5 | counter absent on this runtime version | no `Dynamic` payload for that counter across the whole session | that counter is not recorded | field omitted; not yet listed in metadata (proposed key `dotspark.counters.missing`, §11 O9) |
| D6 | `EnablePerfMap` unsupported | `UnsupportedCommandException` from `EnablePerfMap` | C7/C8 off (`PerfMapBootstrap.TryEnable` returns false) | symbolication only via rundown + ELF |
| D7 | `/tmp` not shared with the target (containers, `TMPDIR` mismatch) | perfmap file never appears at `/tmp/perf-{pid}.map` | C7/C8 ineffective | symbolication via rundown only |
| D8 | sidecar not loadable / not connected | `ProfilerControlHost.TryConnect` returns false with an error | C9 off | no GC reason, no allocation data; `extra_platform_metadata["dotspark.sidecar.error"]` |
| D9 | sidecar ring wraps (more than 4096 events) | `GetEventCount()` grows past `NativeBuffer.Length`; slot sequence numbers jump | C9 degraded | oldest events overwritten; counts stay monotonic, slots may be read torn |
| D10 | ClrMD/DAC mismatch | `ClrInfo.CreateRuntime()` throws (wrapped as `HeapAnalysisException("missing/mismatched DAC?")`) | C11 off; the command suggests a dump file instead | heap census unavailable |
| D11 | ptrace denied (`yama`) | `DataTarget.AttachToProcess` fails with a permission error (`HeapAnalysisException.Permission`) | C11 off; the command prints the yama hint | heap census needs `ptrace_scope=0`/root, or `heap --dump` |
| D12 | target exits mid-session | pump stream ends, `EventPipeSession.EventStream` read returns 0, `Process.HasExited` | session finalizes with what was collected | artifact is still valid |
| D13 | game adapter not implemented | `IGameAdapter` throws `NotSupportedException` | C10 off | tps/mspt/world omitted (deliberate, `DotSpark.Se`) |
| D14 | perf_events unavailable | `collect-linux` exits non-zero / no root | C13 off | no native/kernel frames |

## 10. Overheads (anchored, not estimated)

| channel | anchor |
|---|---|
| C1 | Stop-the-world per tick: EE suspend + walk of every managed thread (`ep-rt-coreclr.cpp`). Measured 926 ticks/s and 4 suspend/restart events per tick. Cost scales with (thread count × stack depth); this is the single most expensive channel and the reason `DOTNET_EventPipeThreadSamplingRate` exists. |
| C2 | Event volume: the sampler's own suspend/restart events dominate when `GCKeyword` is on (~4/tick). Disabling C1 removes them. |
| C7/C8 | `dotnet/docs`: "up to a 20% overhead, though often much less… only while the application is JITing". |
| C4 | 27 counters; 1 s cadence for the in-process `EventListener` (`EventCounterIntervalSec=1`), 10 s for the in-session EventPipe copy (`EventPipeCollector`). The listener runs on the runtime's EventCounter thread. |
| C6 | `GC.GetGCMemoryInfo()` = one runtime call per 250 ms. |
| C9 | Per-callback: pre-allocated ring slot + `Interlocked` only (no allocation, lock or I/O in a callback; the log write is a background thread at 250 ms) — see `ProfilerState` remarks. |
| EventPipe buffer | 256 MB main session (RSS while tracing), 8 MB for a standalone counters session. |

## 11. Open items

| id | item | status |
|---|---|---|
| O1 | Sample-profiler default interval: `ep.c`/`ep-sample-profiler.c` say 1 ms (matches a measured ~926 Hz on .NET 10.0.12); `dotnet/docs` claims 10 ms default for .NET 11+. Pin the number per runtime version and record the effective interval (proposed key `dotspark.samplingIntervalMs`). | **conflict, must resolve** |
| O2 | C1 tick timestamps: TraceEvent's `TimeStampRelativeMSec` is relative to session start; DotSpark anchors it to `EventPipeCollector._startUnixMs` (measured at session start). Drift over a long session is bounded by wall-clock vs EventPipe timestamp skew — not yet measured beyond 30 s runs. | design settled, verify on long run |
| O3 | R2R/precompiled symbolisation: with the S2 in-session rundown the DC events cover loader/JIT knowledge at session start; whether every R2R method gets a `MethodDCStartVerboseV2` entry (so `FullMethodName` resolves) is [unverified] — resolve with a probe on a ReadyToRun-published process. | [unverified] |
| O4 | `CodeSymbols`(260) events are not enabled in S0 and were measured absent in a session with no JIT activity. Whether they would add coverage beyond the rundown is unmeasured. | [unverified] |
| O5 | `perfinfo-{pid}.map` producer in current CoreCLR: documented by `dotnet/docs`, no writer found in `perfmap.cpp`. Treat as optional; never required. | [unverified] |
| O6 | Out-of-process counter decode: provider `System.Runtime` + `EventCounterIntervalSec` as a *separate* session produced counter events (108 + 54 events/6 s from GUID `49592c0f-…`) but `EventPipeEventSource.AllEvents` exposes them with **empty** `PayloadNames`, so a raw `EventPipeEventSource` cannot decode them. The implemented route is the same provider inside the main session, decoded via `TraceLogEventSource.Dynamic` + `PayloadByName("Name"/"Mean")` (`EventPipeCollector.OnDynamic`), which is what the running code does; a standalone counters session would need the same `TraceLog`-backed decode. Decode `Increment` as well as `Mean` — `alloc-rate`, `gen-*-gc-count` and `total-pause-time-by-gc` are incrementing counters. | decode route settled; add `Increment` handling |
| O7 | `EnablePerfMap` on macOS: `EnablePerfMap` is a management IPC command; the macOS runtime honours it [unverified]. `PerfMapBootstrap` is Linux-gated today. | [unverified] |
| O8 | The per-run window jitter is held in `SampleModel.WindowJitterMs` (`WindowOf(t) = (t + WindowJitterMs) / 60_000`) but is **not** written to the artifact; window ids therefore cannot be reproduced from a `.sparkprofile` alone. Proposed metadata key: `dotspark.windowJitterMs`. | open |
| O9 | Degradation is currently silent in the artifact for `EventsLost`, perfmap enable failure and missing counters. Proposed: `dotspark.eventsLost`, `dotspark.perfmap.error`, `dotspark.counters.missing`. | open |

## 12. Evidence log (this workstation, .NET 10.0.12, linux-x64, 2026-10)

Measurements marked **[Main]** were taken out-of-repo by the coordinating agent against a CPU-busy target; the rest are from the probes described in the rows.

| probe | result used above |
|---|---|
| in-process `EventListener` over `System.Runtime` | event name `EventCounters`, `Payload[0] : EventPayload`, 27 counters, keys `Name/DisplayName/Mean/StandardDeviation/Count/Min/Max/IntervalSec/Series/CounterType/Metadata/DisplayUnits`; `Increment` for incrementing counters |
| self-pid EventPipe sample-profiler session, 6 s, keywords `GC\|JIT`, client 0.2.661903 (probe only — DotSpark never uses the convenience overload, §5) | 45 868 sample events, all with stacks (`data.CallStack()`), max depth 28; 5 529 each of `GCSuspendEEBegin/End`+`GCRestartEEBegin/End` ⇒ ~926 ticks/s; 68 086 total events; `TraceLog.Events` enumeration throws `NotSupportedException` and `SessionDuration` is meaningless on a real-time `TraceLogEventSource` |
| **[Main]** `ThreadStackWalk` census, .NET 10.0.12 | 19 268 `ThreadSample` (`Managed` + `External`) and **0** `ThreadStackWalk`, for `RequestStackwalk` true/false, `EventLevel` Informational/Verbose, and `DOTNET_EventPipeEnableStackwalk=1` |
| **[Main]** level sweep on the CLR provider | `MethodLoadVerbose`/`MethodDCStartVerboseV2`: 0 events at `Informational`, 257 at `Verbose` for the same keyword set |
| **[Main]** rundown provider ids | `Microsoft-Windows-DotNETRuntimeRundown` events observed as EventIDs 144/150/152/154/156/187; `ClrTraceEventParser` does not map that provider — `TraceLog` consumes it, which is why `FullMethodName` resolves without user code |
| **[Main]** frame naming | `Program.<Main>$`, `Program+<>c__DisplayClass0_0.<<Main>$>b__1`, `System.Number.NumberToString`, `System.String.JoinCore`; `ModuleName` = assembly (`busy`) for user code, synthetic `ManagedModule` for framework JIT code |
| **[Main]** sample loss | ~33% of `ThreadSample` events yield no usable stack ⇒ `dotspark.droppedSamples` |
| `TraceLog.CreateFromEventPipeSession` + `ClrTraceEventParser` | named events: `GC/SuspendEEStart`, `GC/Start`, `GC/HeapStats`, `GC/GlobalHeapHistory`, `GC/PerHeapHistory`, `GC/CreateSegment`, `Loader/ModuleLoad`, `Loader/AssemblyLoad`; `TraceCodeAddress.FullMethodName` empty when no symbol source covers the range |
| `DOTNET_PerfMapEnabled=3` / `=1` | `perf-{pid}.map` only / `perf-{pid}.map` + `jit-{pid}.dump`; line format, `[QuickJitted]` suffix, stub entries as quoted |
| `GC.GetGCMemoryInfo()` | `Index` +1 per GC, `GenerationInfo.Length=5`, `PauseDurations.Length=2` |
| AOT probe (see design/02 §12) | `EnablePerfMap`/`AttachProfiler`/`DOTNET_DiagnosticPorts` path independent of this doc; the profiler sidecar loaded at startup reports `iCorProfilerInfoVersion = 15` and `GarbageCollectionStarted` reasons 0/1 |
