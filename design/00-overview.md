# DotSpark — overview

DotSpark is a spark-compatible profiler for .NET: it collects stack samples, CLR/GC/JIT events, runtime
counters and heap data, then emits artifacts the **spark web viewer** (`spark.lucko.me`) understands.

Established by reading (not guessing): lucko/spark `1.10-SNAPSHOT` (wire format in
`spark-common/src/main/proto/spark/*.proto`, aggregation model in `sampler/**`), lucko/spark-viewer
(what the viewer actually reads: `proto/spark.proto`, `src/viewer/common/ws/*`,
`src/viewer/sampler/data/Preprocessing.ts`, `src/viewer/sampler/hooks/useTimeSelector.ts`), and
`~/projects/ultra` (in-process sampling, diagnostic-socket handling, perfmap dead ends).

## Non-negotiables

- **Collect everything.** There is no reduced/basic mode: when DotSpark runs, every channel available to
  it runs too (EventPipe sample profiler + CLR events + rundown, `System.Runtime` counters,
  `GCMemoryInfo` polling, on-demand perfmap, sidecar profiler events, app tick annotations).
- **The viewer is the client.** A field the viewer indexes is a required field — `time_window_statistics`
  needs an entry for every id in `time_windows`, because `RefineGraph` and `useTimeSelector` index it
  without a guard.
- **Fidelity is verified.** Field numbers are asserted against upstream in tests
  (`test/DotSpark.Tests/SparkFormatTests.cs`), artifacts are round-tripped, and the live protocol is
  driven through a fake transport with real RSA validation.
- **No dead stubs in shared code.** Game-specific behaviour lives behind `IGameAdapter` and is the only
  place allowed to throw `NotImplementedException` in this iteration.

## Projects

| Project | Role | Artifacts |
|---|---|---|
| `DotSpark.Common` | collection, aggregation, spark wire format, viewer clients, symbolication | (library) |
| `DotSpark.Profiler.Abstractions` | `[GeneratedComInterface]` contract + host loader for the sidecar | (library) |
| `DotSpark.Profiler` | NativeAOT sidecar: `ICorProfilerCallback` in C# via Silhouette | `DotSparkProfiler.so`/`.dll` |
| `DotSpark.Ipc` | out-of-process attach: EventPipe profiling + ClrMD heap analysis | `.sparkprofile`, `.sparkheap` |
| `DotSpark.Cli` | `dotspark collect` self/attach entry point | `.sparkprofile`, `.sparkhealth` |
| `DotSpark.Bench` | synthetic game-like process + its `IGameAdapter` module | artifacts + run stats |
| `DotSpark.Se` | CringePlugin for the Space Engineers launcher (game adapter, stubs) | `.nupkg` |

## Data flow

```mermaid
flowchart LR
  subgraph inproc["in-process (self or attached pid)"]
    EP[EventPipe session: sample profiler + CLR events + counters]
    RC[EventListener on System.Runtime]
    GCI[GC.GetGCMemoryInfo polling]
    PM["perfmap on demand (EnablePerfMap All, Linux)"]
    SIDE[ICorProfiler sidecar: GC reason, JIT, module/assembly, line maps]
  end
  APP[IGameAdapter: ticks, world counts, sources, configs] --> TF[TickFilter only-ticks-over]
  EP --> AGG[SampleModel: threads -> frames -> per-60s-window times]
  SIDE --> MT[ManagedMethodTable]
  PM --> SYM[SymbolResolverChain]
  RC --> ENV[SparkEnvironment + MetricSeriesStore]
  GCI --> ENV
  MT --> SYM
  SYM --> AGG
  TF --> AGG
  AGG --> B[SparkDataBuilders]
  ENV --> B
  B --> SP[".sparkprofile (SamplerData)"]
  B --> SH[".sparkhealth (HealthData)"]
  B --> SHH[".sparkheap (HeapData)"]
  B --> LIVE["LiveSession: bytebin POST + bytesocks WS (RSA-signed packets)"]
  PH["IPhaseTimelineSource: per-tick phase stopwatches (bench / SE Harmony ReJIT)"] --> TL["TickTimelineModel: phases + gc_pause/ee_suspend bands, residual validation"]
  EP -->|"GCSuspendEEStart -> GCRestartEEStop"| TL
  SIDE -->|"suspend/resume log lines (SidecarLogTailer)"| TL
  TL --> B
```

## Key decisions

1. **EventPipe is the primary sampler, not an injected signal sampler.** `.NET`'s CLR sample profiler
   delivers managed stacks every ~1 ms through a session that works on a live pid as the same user, with
   no privilege, no injection and no `LD_PRELOAD`. It is the only channel that also gives CLR GC/JIT
   events in the same stream. The cost is no native/kernel frames and no off-CPU time — recorded as a
   known gap in `design/01-collection.md`, with the sidecar + perf routes as the escalation.
2. **`Google.Protobuf` with re-declared `.proto` files.** Our `Proto/*.proto` carry upstream's field
   numbers/types under our own namespace so the toolchain generates the classes; names are kept
   identical so diffs against upstream stay reviewable. Generated code lands in `obj/` via `Grpc.Tools`
   (`GrpcServices="None"`), never committed.
3. **The sidecar is a typed COM contract, not P/Invoke glue.** One exported entry point
   (`DotSparkProfiler_GetControl`) returning a `[GeneratedComInterface]` object consumed with
   `StrategyBasedComWrappers`; the runtime still loads the module as a profiler through the
   Silhouette-generated `DllGetClassObject`.
4. **Symbolication is a chain with an explicit unknown fallback** (`design/04-symbolication.md`):
   sidecar/rundown managed ranges → perfmap → ELF/Mach-O → `UnknownSymbolResolver`. A missing symbol is
   expected, never fatal.
5. **Window/times semantics follow spark exactly**: 60 s windows with a random phase offset, dense
   per-window `times` arrays re-encoded to the global sorted `time_windows` list at export, inclusive
   time on every node, milliseconds on the wire.

## Verified environment facts

- `DOTNET_PerfMapEnabled` defaults to **0** (off); a tool can request perf maps on demand since .NET 8
  (`DiagnosticsClient.EnablePerfMap`), and R2R methods only reach the jitdump, so we request
  `PerfMapType.All`.
- `GC.GetGCMemoryInfo().Index` increases once per GC (0 = none) and is the change detector; GC *reason*
  exists only on the event stream / profiler callback.
- A sleeping process produces **no** sample-profiler events; benchmarks and docs must keep the target
  busy (this bit the first smoke run and is why the bench burns CPU deliberately).
- `System.Runtime` is a real managed `EventSource`, so its counters are reachable in-process with no
  EventPipe session.

## Where the detail lives

`design/01` collection · `02` profiler sidecar · `03` IPC executor · `04` symbolication ·
`05` spark format fidelity · `06` live viewer protocol · `07` heap and health · `08` benchmark harness ·
`09` SE integration · `11` verification · `12` tick timeline (the DotSpark format extension).
