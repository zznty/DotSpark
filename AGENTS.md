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
src/DotSpark.Se/                CringePlugin for the Space Engineers launcher (Plugin = host lifecycle +
                                 composition; the services are internal, nothing is public API but the host)
test/DotSpark.Tests/            unit + fidelity tests
design/                         design documents, one per subsystem (see design/00-overview.md)
```

The viewer fork lives **outside** this repository: `~/projects/dotspark-viewer` (branch `dotspark`, remote
`upstream` = `lucko/spark-viewer`). It carries the vendored schema and the two DotSpark views; its
`docs/dotspark-integration.md` is the merge-cost inventory and `npm run check:schema` is the wire-parity gate.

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

The sidecar is a NativeAOT shared library, so the build needs a **portable** runtime identifier: a distro SDK
reports a flavoured RID (Arch: `arch-x64`) and no runtime pack exists for it, so `dotnet publish` fails and the
bundle silently misses. `DotSpark.Common.csproj` therefore uses `$(NETCoreSdkPortableRuntimeIdentifier)`
(`linux-x64` on both the Arch and the portable SDK) and publishes through `$(DOTNET_HOST_PATH)`, i.e. the SDK
running the build. Building with the portable SDK (e.g. `~/.dotnet/dotnet`) is the recommended path;
`global.json` allows the 10.0.3xx band for it.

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
- The sidecar is bundled by `DotSpark.Common` (incremental publish target → `runtimes/<rid>/native/`) and
  loaded through `Collection/SidecarAttach` → `DiagnosticsClient.AttachProfiler`, so no `CORECLR_*`
  environment is needed. Silhouette's base `InitializeForAttach` returns `E_NOTIMPL` (= NOT_ATTACHABLE):
  the sidecar must override it, and the attach payload is a UTF-8, **absolute** log path resolved by the
  target process. A process carries the profiler once — re-attaching is refused; reuse `SidecarLogPath`.
  Loading the module to probe it does not make it active: "in-process" requires a non-empty log path from
  `ProfilerControlHost.TryConnect`.

## Ring buffer (background profiler)

- `SampleModel` is a **ring of `HistoryWindows` 60 s windows** (`DotSparkOptions.BackgroundWindows`, default 60 =
  one hour, spark's background-profiler retention). Exact-N, not N+1: `cutoff = newest - HistoryWindows + 1`.
- Pruning shifts node `times` arrays left, drops nodes/threads with no retained time, and drops stale window
  statistics. **A leaf node must never allocate a child map** — an empty map reads as "has children" and makes the
  leaf unevictable (unbounded leak in a long run). Interior frames own child maps; leaves do not.
- Game hosts prune on `TickCompleted`; tick-less hosts rely on the session prune timer
  (`PruneIntervalSeconds`, default 60). `DotSparkSession.Ring` = `(Windows, Nodes, Samples)`.
- **Every export prunes first** (`Stop` and `TakeSnapshot`): the prune timer only bounds memory between exports, so a
  window boundary can pass without a prune and an export would otherwise show `cap + 1` windows. Exports carry
  `dotspark.retainedWindows` / `dotspark.ringWindows` / `dotspark.nodes` / `dotspark.snapshotAgeMs`.
- The sidecar is attached at session start, so startup (process start → session start) is deliberately uncovered:
  pre-attach JIT/module *event records* are missing, while pre-attach managed code is still named through the
  EventPipe rundown. Do not add a startup-profiler path without an explicit decision.

## Tick timeline (the one place we drift from spark's format)

- Two proto sets: `Proto/compat/**` is the **frozen** upstream field set (never edited, never gains an
  extension) and `Proto/ext/**` is ours (`package dotspark.ext`, namespace `DotSpark.Spark.Proto`, today the
  compat set plus `SamplerData.tick_timeline = 9`). The compat set exists to be parsed by tests as the
  mechanical proof that `spark.lucko.me` still renders our files — `CompatSchemaTests` pins field-number
  parity, append-only numbering, and a byte-identical upstream projection.
- The timeline is a join of three measurement kinds and every series says which: instrumented (host
  stopwatch), profiler event (GC pause / EE suspension), sampled (never stacked). Residual
  `frame − Σtop-level phases − Σbands` is computed per tick and *reported*, never smoothed.
- Bands are ingested during the run (`SidecarLogTailer`, EventPipe suspend/restart pairs) and unioned per name
  so the same pause is never double counted; a band added after its tick would be invisible, hence the tailer.
- A tick has two windows: the **body** (`end − frame_ms`, phases + per-tick bands, drives `residual_ms`) and
  the **period** (since the previous tick end, drives pause attribution and `idle_ms`). Timestamped pauses
  belong to the period and are an overlay — never a body segment, or a pause inside the body is counted twice
  and the residual goes negative.
- Instrumented phases come from `IPhaseTimelineSource` (optional on `IGameAdapter`). No synthetic phase frames
  are ever injected into the sample tree: mixing kinds inside one tree is the misattribution this avoids.
- The viewer's fork renders the timeline from `SamplerData.tick_timeline` and feature-detects it: without the
  field the payload must behave exactly like upstream (that is also how third-party `.sparkprofile`s keep
  working). Payload-level verification is a real browser run against the fork (`scripts/dev-artifact-server.mjs`
  + `NEXT_PUBLIC_SPARK_BYTEBIN_URL`), not just a `protoc` decode: the first such run found two crashes
  (`system_statistics.disk` absent, `platform_statistics.mspt` without `last5M`) that no decode would show.
- The sidecar's location is resolved without guessing: `RuntimeInformation.RuntimeIdentifier` names the
  `runtimes/<rid>/native` folder (a distro runtime says `arch-x64` while a portable build lays the library out
  as `linux-x64`), and `SidecarAttach.Locate` falls back to the single rid folder when the runtime's own is
  absent. Two or more foreign rid folders are ambiguous and resolve to nothing rather than to a library for
  another libc. The application directory is tried first, then the directory our assembly was loaded from — a
  plugin host does not run from the plugin's directory.
- Rejit instrumentation creates versioned code ranges: keep symbolication address-keyed, retain old ranges,
  and never replace a method's ranges by `FunctionID`.

## Reference points

- `~/projects/ultra` — .NET profiler whose collection design (in-process sampler, EventPipe/diagnostic
  socket handling, perfmap usage, `DiagnosticsClient` shims) is the starting point for this project.
- `~/projects/dotspark-viewer` — the fork; contains upstream's schema and the viewer code that actually reads
  it: `proto/spark.proto`, `src/viewer/common/ws/*` (RawPacket framing, RSA verify, ClientConnect/ping),
  `src/viewer/sampler/data/Preprocessing.ts` (`childrenRefs` semantics), `hooks/useTimeSelector.ts`, and the
  widget components whose input contract design/05 pins. Re-vendor with `bash scripts/sync-protos.sh`.
- Upstream spark itself (the producer side: aggregation model, thread grouping/dumping, windows, heap/health
  semantics) is reachable on demand — `git -C ~/projects/dotspark-viewer fetch upstream` then `git show
  upstream/master:proto/spark.proto` — and its protos are GPLv3: never copy its code or generated protobuf
  classes, only field numbers/types and observable behaviour.
- `~/projects/EventPipe` — a *different* project (in-process event pipeline); do not confuse it with
  the .NET `EventPipe` diagnostic facility used here.
- `~/projects/Pillar.Demystifier` — layout/abstraction style to imitate for `Symbolication/`.
- `~/projects/se-launcher/preview` — CringePlugins host (`CringePlugins/Abstractions/*`), plugin
  packaging (`PackageType=CringePlugin`, `net10.0-windows`, `win-x64`, `NuGet.config` feed mapping).

## Non-negotiables

- Spark fidelity is verified, not assumed: field numbers are checked against the upstream protos, and
  generated artifacts are round-tripped in tests.
- A lock must name the second thread. Shared state touched from one thread only gets none: the SE plugin is
  main-thread-only (`PluginWrapper` drives `Init`/`Update`/`Dispose` from the game's plugin loop), so its
  services hold no locks; `DotSpark.Common` locks only what is reached from an EventPipe/EventSource callback
  thread, one of the session's own timers, or the exporter thread of an out-of-process collector. A lock around a
  read of state that one thread writes is ceremony and will be deleted in review.
- The viewer is the client. If the viewer needs a field populated to render (for example
  `timeWindowStatistics` for every id in `timeWindows`, or `system_statistics.disk`, which `DiskWidget`
  dereferences unconditionally), populate it — even when the source data is synthetic. Where we cannot fill a
  message honestly (no rolling mspt/tps statistics yet), omit the message entirely: a skeleton makes the viewer
  throw and a sentinel makes it lie (design/05 "Viewer widget input contract").
- A missing symbol is expected, never fatal: `Symbolication/` must always resolve to something
  (see `SymbolResult.Unknown`).
