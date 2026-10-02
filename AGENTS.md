# DotSpark — Agent Guidance

DotSpark is a spark-compatible profiler for .NET applications. It collects CPU samples, CLR/GC/JIT
events, runtime counters and heap data, aggregates them into the spark data model, and produces
artifacts the spark web viewer understands: `.sparkprofile` (SamplerData), `.sparkheap` (HeapData),
`.sparkhealth` (HealthData) — plus the live viewer protocol (bytebin upload + bytesocks WebSocket).

## Layout

```
src/DotSpark.Common/            collection, aggregation, spark wire format, viewer clients
src/DotSpark.Profiler.Abstractions/  COM contracts shared with the NativeAOT sidecar
src/DotSpark.Profiler/          NativeAOT sidecar: ICorProfiler callbacks (Silhouette)
src/DotSpark.Ipc/               out-of-process attach executor (EventPipe/ClrMD/perfmap)
src/DotSpark.Cli/               dotspark CLI entry point
src/DotSpark.Bench/             synthetic game-like process + its IGameAdapter module
src/DotSpark.Se/                CringePlugin for the Space Engineers launcher (game adapter)
test/DotSpark.Tests/            unit + fidelity tests
design/                         design documents, one per subsystem (see design/00-overview.md)
```

`DotSpark.Common` contains no game knowledge. Everything game-specific arrives through
`IGameAdapter` (`Game/IGameAdapter.cs`). `DotSpark.Se` implements it for Space Engineers; its
game-specific members throw until implemented, and that is deliberate.

## Codestyle

- Concise and hot-path-first. No comments that narrate steps, progress or intent — only constraints
  that are not derivable from the code (invariants, ABI details, external format quirks).
- No progress/changelog files, no TODO files, no status documents. Design lives in `design/`.
- Prefer `Span<T>`/`stackalloc`/`ref` structs and pooled buffers over allocation. LINQ only in
  cold paths. `sealed` by default. `readonly` fields. No defensive copies.
- Types that cross the wire (protobuf, sockets) carry explicit field numbers/ABI facts — never
  renumber, never reuse.
- Wire format uses **Google.Protobuf** with the `.proto` files in `src/DotSpark.Common/Proto/`
  (generated at build by `Grpc.Tools`, `GrpcServices="None"`, never committed). Never hand-roll protobuf,
  never renumber a field, and keep the field-number table in `SparkFormatTests` in sync with upstream.
  No other new dependencies without a reason that survives review: no logging framework, no DI container
  in `DotSpark.Common`.
- NativeAOT-safe code in `DotSpark.Profiler` (no reflection, no dynamic, `EventSourceSupport=true`).
- Interop with the sidecar uses `[GeneratedComInterface]`/`ComWrappers`, not hand-written P/Invoke
  glue. One exported entry point (`DllGetClassObject` and the profiler GUID for the runtime, plus the
  control entry point) is the only function-pointer surface allowed.
- Warnings are errors. `net10.0` everywhere except `DotSpark.Se` (`net10.0-windows`, `win-x64`).

## Build & test

```sh
dotnet build DotSpark.slnx -c Release
dotnet test test/DotSpark.Tests -c Release
dotnet run --project src/DotSpark.Bench -c Release -- --ticks 1200 --out artifacts
dotnet run --project src/DotSpark.Cli -c Release -- collect --duration 30 --live
```

## Runtime traps (measured on .NET 10.0.12, do not rediscover)

- The CLR sample profiler does **not** emit `ThreadStackWalk` events. `ThreadSample` events carry only the
  sample kind; stacks are EventPipe stack blocks reachable only through the TraceLog cache:
  `TraceLog.CreateFromEventPipeSession(session)` → `ev.CallStack()` → `TraceCallStack.CodeAddress`/`.Caller`
  (`TraceCodeAddress.Address/FullMethodName/Method/ModuleName/ModuleFilePath/ILOffset`).
- The session must be built with `EventPipeSessionConfiguration(providers, circularBufferSizeMB, requestRundown: true,
  requestStackwalk: true)`; the legacy `StartEventPipeSession(providers, rundown, bufferMB)` overload requests no
  stackwalk and yields stack-less samples.
- `MethodLoadVerbose`/`MethodDCStartVerboseV2` need `EventLevel.Verbose` (zero events at Informational); the
  rundown provider (`Microsoft-Windows-DotNETRuntimeRundown`) is not mapped by `ClrTraceEventParser` — TraceLog
  consumes it internally, which is where `FullMethodName` comes from.
- A sleeping process produces no samples at all: benchmarks must burn CPU while collecting, or the artifact is
  legitimately empty.
- `DOTNET_PerfMapEnabled` defaults to off; R2R methods never reach the perfmap file (jitdump only), so request
  `PerfMapType.All` on demand.
- `GC.GetGCMemoryInfo().Index` (+1 per collection) is the only ETW-free per-GC detector; the GC *reason* exists
  only on the event stream or the profiler callback.
- Sidecar: AOT `dotnet publish src/DotSpark.Profiler -c Release -r linux-x64` produces `DotSparkProfiler.so`
  exporting `DllGetClassObject` (Silhouette, profiler GUID `cf01371d-f5b9-4800-8e8c-c2a42425ec4c`) and
  `DotSparkProfiler_GetControl`; a class implementing a `[GeneratedComInterface]` must be `[GeneratedComClass]`
  and partial or the host RCW fails to QueryInterface.

## Reference points

- `~/projects/ultra` — .NET profiler whose collection design (in-process sampler, EventPipe/diagnostic
  socket handling, perfmap usage, `DiagnosticsClient` shims) is the starting point for this project.
- `/tmp/spark` (lucko/spark) — authoritative source for the wire format (`spark-common/src/main/proto/spark/*.proto`),
  the aggregation model, thread grouping/dumping, windows, heap/health semantics. GPLv3: never copy
  its code or generated protobuf classes, only field numbers/types and observable behaviour.
- `/tmp/spark-viewer` (lucko/spark-viewer) — authoritative source for what the viewer actually reads:
  `proto/spark.proto`, `src/viewer/common/ws/*` (RawPacket framing, RSA verify, ClientConnect/ping),
  `src/viewer/sampler/data/Preprocessing.ts` (`childrenRefs` semantics), `useTimeSelector.ts`.
- `~/projects/EventPipe` — a *different* project (in-process event pipeline); do not confuse it with
  the .NET `EventPipe` diagnostic facility used here.
- `~/projects/Pillar.Demystifier` — layout/abstraction style to imitate for `Symbolication/`.
- `~/projects/se-launcher/preview` — CringePlugins host (`CringePlugins/Abstractions/*`), plugin
  packaging (`PackageType=CringePlugin`, `net10.0-windows`, `win-x64`, `NuGet.config` feed mapping).

## Non-negotiables

- Spark fidelity is verified, not assumed: field numbers are checked against the upstream protos, and
  generated artifacts are round-tripped in tests.
- The viewer is the client. If the viewer needs a field populated to render (for example
  `timeWindowStatistics` for every id in `timeWindows`), populate it — even when the source data is
  synthetic.
- A missing symbol is expected, never fatal: `Symbolication/` must always resolve to something
  (see `SymbolResult.Unknown`).
