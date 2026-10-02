# 03 — IPC attach executor (`DotSpark.Ipc`)

Owner: `src/DotSpark.Ipc/**` (assembly `dotspark-ipc`). Consumes `DotSpark.Common` (`DotSparkSession`, `SparkDataBuilders`) and `Microsoft.Diagnostics.Runtime` (ClrMD).
Related: `01-collection.md` (channels), `02-profiler-sidecar.md` (the module this executor can also attach), `07-heap-and-health.md` (artifact contents), `11-verification.md`.

## 0. Position

`dotspark-ipc` is the **out-of-process** half of DotSpark: it profiles and inspects processes it does not own, without injecting code into them. Two kernels:

* **EventPipe** (`Microsoft.Diagnostics.NETCore.Client`) — samples, CLR events, counters; works as the same user on Linux/macOS/Windows, no ptrace, no root.
* **ClrMD** (`Microsoft.Diagnostics.Runtime` 4.1) — runtime facts and heap histograms from a live process (which *does* need ptrace) or from a dump/`.gcdump` file (no ptrace).

It never writes into the target: no `LD_PRELOAD`, no signal injection, no startup hook, no `WriteDump` unless a future flag asks for one.

## 1. Commands

| command | arguments | kernel | outputs | exit |
|---|---|---|---|---|
| `attach` | `--pid <pid>` (required), `--duration <s>` (default 30), `--out <dir>`, `--grouping by-pool\|by-name\|as-one`, `--only-ticks-over <ms>`, `--live` | EventPipe session via `DotSparkSession` | `<out>/dotspark-<pid>-<ts>.sparkprofile`, `.sparkhealth`, stdout summary | 0, 2, 3, 4 |
| `heap` | exactly one of `--pid <pid>`, `--gcdump <file>`, `--dump <file>`; `--out <dir>` | ClrMD live / `dotnet-gcdump` reader / ClrMD dump | `<out>/dotspark-<label>-<ts>.sparkheap` | 0, 2, 4 |
| `info` | `--pid <pid>` | ClrMD live | runtime/module/type/method/heap facts on stdout | 0, 2, 4 |
| `list` | none | diagnostics sockets (`DiagnosticsClient.GetPublishedProcesses()`) + socket scan | `pid  name` lines | 0, 2 |
| `help` | — | — | usage | 0 |

Exit codes are constants on `Program`: `ExitOk = 0`, `ExitUsage = 2` (bad command line, `UsageException`), `ExitNoSamples = 3` (capture ran, sample profiler produced nothing — an idle target), `ExitAttachFailed = 4` (could not attach or read the target: permission, missing runtime, unreadable file, unwritable output).

`--only-ticks-over` on `attach` is accepted but warns: out-of-process has no `IGameAdapter` tick source, so a tick filter would discard every sample. Tick-filtered profiling is a `dotspark collect` (in-target) feature.

## 2. Channel map

| of `01-collection.md` | used by | how |
|---|---|---|
| C1 sample profiler | `attach` | same session as C2/C5 (`EventPipeCollector`) |
| C2 runtime events | `attach` | provider `Microsoft-Windows-DotNETRuntime`, `Verbose`, mask `0x10A8019` |
| C3 rundown | `attach` | `requestRundown: true` on that session |
| C5 counters (remote) | `attach` | provider `System.Runtime`, `EventCounterIntervalSec=10` |
| C4 counters (in-process) | `dotspark collect` only | `RuntimeCounterListener` is constructed only when `Pid == Environment.ProcessId` |
| C6 `GCMemoryInfo` | `dotspark collect` only | remote `GC.GetGCMemoryInfo()` is meaningless (it reads the *caller's* heap) |
| C7/C8 perfmap | both | `PerfMapBootstrap.TryEnable(pid, …)` → `EnablePerfMap(PerfMapType.All)`; the map file lives in the **target's** `TMPDIR` |
| C9 sidecar | both (in-process connect) | `ProfilerControlHost.TryConnect(path, …)`; an out-of-process attach can only tail the sidecar's text log (`GetLogPath`) |
| C11 heap census | `heap` | ClrMD live/dump, or the `dotnet-gcdump` reader |
| C12 OS stats | host-side | `Process.GetProcessById` (name, start time), `NullGameAdapter` for everything game-shaped |
| C13 perf_events | not wired | needs root + kernel ≥ 6.4; documented as an escalation, not implemented |

`attach` runs with `NullGameAdapter.Instance`: tps/mspt/world/players are absent by construction, `cpu_system` is zero, and the artifact says so (`design/06`/`07` own the metadata keys).

## 3. Discovery (`list`)

```csharp
foreach (var pid in DiagnosticsClient.GetPublishedProcesses()) pids.Add(pid);
```

`GetPublishedProcesses()` is the only public enumeration in the pinned client (0.2.745401; verified: `public static IEnumerable<int> GetPublishedProcesses()`; `GetProcessInfo()` is `internal`, so process *facts* come from `/proc` or ClrMD, not from the client).

Two robustness rules, both learned from the client's implementation:

1. The enumeration reads `/proc/<pid>/environ` for every candidate pid and throws `IOException` if a process dies mid-scan, aborting the whole list. `ListCommand` therefore catches `IOException`/`UnauthorizedAccessException`/`InvalidOperationException`, keeps whatever was yielded, and **re-runs** — `GetPublishedProcesses()` yields incrementally, so the retry completes the part the failed pass never reached.
2. If the enumeration still yields nothing (or failed), it scans the diagnostics sockets directly: `dotnet-diagnostic-<pid>-<seq>-socket` under `Path.GetTempPath()` and `/tmp`; the pid is `parts[2]` of the file name split on `-`, and liveness is confirmed with `Process.GetProcessById(pid).HasExited`. A residual failure degrades to a stderr warning, never a crash.

The socket scan is also the portability seam: the socket directory is the target's `TMPDIR`, so a container/`TMPDIR` mismatch shows up here as an empty list (see §6).

## 4. `attach` — EventPipe-only profiling

```csharp
var options = new DotSparkOptions { Pid = targetPid, OutputDirectory = outDir, Grouping = grouping, OnlyTicksOverMs = onlyTicksOver };
using var session = new DotSparkSession(NullGameAdapter.Instance, options);
session.Start();                 // throws -> AttachFailure -> exit 4
await Task.Delay(…);             // --duration, 1 s ticks, optional PublishLiveAsync
session.Stop();
session.SaveSampler(<out>/dotspark-<pid>-<ts>.sparkprofile);
session.SaveHealth(<out>/dotspark-<pid>-<ts>.sparkhealth);
```

| property | value |
|---|---|
| what the target sees | one diagnostics-IPC connection and an EventPipe session; no module loaded, no thread injected, no ptrace |
| privilege | same uid as the target (or root); `DOTNET_EnableDiagnostics` must not be `0` |
| artifacts | `.sparkprofile` + `.sparkhealth` written into `--out` (created if missing); a write failure is `exit 4` |
| summary lines | `samples` (+ dropped), `gc records` (+ pause ms), `managed mthds`, `profile`, `health` — each also in the artifact's `extra_platform_metadata` via design/01 §8 |
| idle target | `samples == 0` ⇒ explanatory message + `exit 3`. The sample profiler only emits stacks while managed code runs; a sleeping process produces nothing (this is a property of the runtime, not of DotSpark — documented in `00-overview.md`) |
| live viewer | `--live` starts a `LiveSession` (bytebin + bytesocks, `design/06`) and publishes once per second; a failure downgrades to a warning and the capture continues |
| cancellation | none beyond `--duration`; Ctrl-C stops the process and leaves no artifact (the session is `using`) |
| timeouts | `EventPipeCollector.Stop()` waits ≤5 s for the reader task before dropping it |

### 4.1 What the event stream can and cannot name

`attach` inherits every property of C1 in `01-collection.md`: names come from the in-session rundown (S2) consumed by `TraceLog`, plus `MethodLoadVerbose`/`MethodDCStartVerboseV2` into `ManagedMethodTable`, plus the on-demand perfmap. Without the perfmap (non-Linux, or `DISABLE_PERFMAP`) an attach to an already-warm process can produce samples whose frames the rundown did not cover; the drop is counted, never faked (`design/04` keeps `UnknownSymbolResolver` as the terminal case).

### 4.2 Attaching the profiler sidecar (available, not wired)

`DiagnosticsClient.AttachProfiler(TimeSpan, Guid, string, byte[])` can load `DotSparkProfiler.so` into a running CoreCLR process (design/02 §7.2). Constraints that decide when `attach` should use it:

* `ProfilerAlreadyActiveException` if any profiler is attached — including a previous DotSpark session that was never detached (DotSpark never requests detach, design/02 §8);
* `UnsupportedCommandException` on runtimes without the attach command; NativeAOT targets have no profiling API at all;
* only `COR_PRF_ALLOWABLE_AFTER_ATTACH` mask bits are legal, and no startup events are replayed;
* the sidecar's COM control object is unreachable from another process, so the only data an out-of-process host gets is the text log (`dotspark-profiler-<pid>.log`) — enough for GC reasons and JIT ranges, not for the ring.

If `attach` grows a `--sidecar` flag it must (a) pass the log path in `additionalData` (design/02 §13 P2), (b) tail that log, and (c) refuse to attach when a profiler is already active instead of failing late.

## 5. `heap` — three sources, one artifact

| source | trigger | reader | notes |
|---|---|---|---|
| live process | `--pid` | `ClrMdHeap.CollectLive` → `DataTarget.AttachToProcess(pid, suspend: true)` → `ClrInfo.CreateRuntime()` → `ClrHeap.EnumerateObjects()` | suspends the target for the walk; `pauseMs` is reported and stored as `dotspark.heap.pause_ms`; needs ptrace |
| `.gcdump` | `--gcdump` (or `--dump` on a file that smells like one) | `GcDumpReader.Read` | the file is PerfView `Graphs.MemoryGraph` FastSerialization; ClrMD cannot open it, so the `dotnet-gcdump` tool assembly is loaded and driven through reflection (`GCHeapDump` + `MemoryGraph.HistogramByTypeXml`); bucket names (`Foo (Bytes > 1M)`) are folded onto the bare type so totals match the graph's own `TotalSize` |
| core/minidump | `--dump` | `ClrMdHeap.CollectDump` → `DataTarget.LoadDump(path)` | produced by `dotnet-dump collect`; no ptrace |

Source dispatch: `GcDumpReader.IsGcDumpFile(path)` sniffs `!FastSerialization` in the first 32 bytes; a `--gcdump` that fails the sniff is a hard error (with the hint to use `--dump`), not a silent fallback.

### 5.1 Walk and ranking

* Objects are grouped by `ClrType` **identity** during the walk (`Dictionary<ClrType,(count,bytes)>`) and only converted to names at the end, so two modules defining the same type name cannot collide mid-walk.
* `obj.IsValid`/`obj.IsFree` objects are skipped; `obj.Size` is the shallow size (`ClrObject.Size`).
* Ranking is `bytes desc, instances desc, type ordinal` — because `SparkDataBuilders.BuildHeap` assigns `order` from stream position (`HeapHistogram` doc comment; viewer renders `order|instances|size|type`).
* Cap: `ClrMdHeap.MaxEntries = 10_000`; `TypeCount` before the cap is reported so truncation is visible (`types … (cap 10000, truncated)`), and `dotspark.heap.types` carries it.
* `ClrHeap.CanWalkHeap == false` (the dump was taken while the GC mutated the heap) is **not** fatal: the walk runs (SOS needs `-ignoreGCState` for the same data) and the result is flagged `dotspark.heap.gc_state=invalid` plus a stderr warning. A walk that finds zero objects *is* fatal — with the GC-state distinction in the message.
* `HeapAnalysisException(message, permission)` carries the permission flag so the command can print the ptrace hint instead of guessing (§7).

### 5.2 Artifact and metadata

`SparkDataBuilders.BuildHeap(histogram.Entries, environment)` → `File.WriteAllBytes(outPath + ".tmp")` then `File.Move(tmp, outPath, overwrite: true)`: the artifact is never half-written in place. Metadata keys written by the command: `dotspark.heap.source` (`clrmd-live`/`clrmd-dump`/`gcdump`), `dotspark.heap.pause_ms`, `dotspark.heap.objects`, `dotspark.heap.types`, `dotspark.heap.gc_state`. `environment.PlatformName` comes from `Process.GetProcessById(pid).ProcessName` for live sources and the file name otherwise; `PlatformVersion`/`RuntimeVersion` from ClrMD's runtime version with the shared-framework-directory fallback (`.../Microsoft.NETCore.App/<ver>/libcoreclr.so`) when ClrMD returns its unknown sentinel.

## 6. Permissions and containers

| constraint | applies to | symptom | remedy |
|---|---|---|---|
| same uid as the target (or root) | EventPipe attach, `EnablePerfMap` | `ServerNotAvailableException` / no socket in `list` | run as the target's user, or `sudo` |
| `DOTNET_EnableDiagnostics=0` | all managed channels | target never appears in `list` | re-launch with diagnostics enabled |
| ptrace (`/proc/sys/kernel/yama/ptrace_scope`, `PR_SET_PTRACER`) | `heap --pid`, `info` | `UnauthorizedAccessException` wrapped in `HeapAnalysisException(Permission=true)` | `echo 0 > /proc/sys/kernel/yama/ptrace_scope` (or run as root), or use `--dump` |
| `TMPDIR` must be the target's | diagnostics socket discovery, perfmap file location | `list` empty / no `/tmp/perf-<pid>.map` | share `/tmp` between host and target; in Docker `--pid=host` + same `TMPDIR` |
| pid namespace | any pid-based command | host pid ≠ namespace pid | run the tool inside the same namespace, or `--pid=host` |
| DAC availability | ClrMD live/dump | `could not create a .NET <ver> runtime … (missing/mismatched DAC?)` | matching runtime installed/visible to the host; ClrMD caches/downloads by build id where it can |
| root | `collect-linux` perf_events (C13) | exit non-zero | root, kernel ≥ 6.4, glibc ≥ 2.27 — or stay with EventPipe |
| output directory writability | all commands | `IOException`/`UnauthorizedAccessException` → `exit 4` | `--out <writable>` |

Nothing in `attach` needs ptrace; nothing in `heap --pid` works without it. That asymmetry is the reason both a `--pid` and a `--dump` path exist.

## 7. Failure taxonomy

| condition | detection (real types) | exit | message / hint |
|---|---|---|---|
| target has no diagnostics endpoint | `Microsoft.Diagnostics.NETCore.Client.ServerNotAvailableException` (nested) from `StartEventPipeSession` | 4 | `could not attach to pid N: …`; ptrace hint only when `IsPermissionFailure` matches (`UnauthorizedAccessException`, `ptrace`, `Permission`, `Operation not permitted`, `Access is denied`) |
| target exited mid-capture | reader task ends, `EventPipeSession.Stop()` throws, or the writer fails | 0 or 4 | artifacts are written with what was collected; the summary shows the sample counts |
| runtime without the command (e.g. `EnablePerfMap`) | `UnsupportedCommandException` | 0 (attach continues) | `PerfMapBootstrap.TryEnable` returns false; symbolication falls back to the rundown |
| unknown command on an old runtime | `UnsupportedCommandException : ServerErrorException : DiagnosticsClientException` | 0 or 4 | `Flatten()` prints the whole inner chain, never a bare stack trace |
| malformed request payload | `BadEncodingException` | 4 | the pinned client raises this when the target rejects the session options |
| protocol mismatch | `UnsupportedProtocolException` | 4 | client/target version skew |
| profiler already loaded | `ProfilerAlreadyActiveException` (only if `--sidecar`) | 4 | nothing else may be profiled until that profiler detaches |
| not a managed process / NativeAOT | `heap`/`info`: `no managed runtime in pid N (NativeAOT or native process)`; `list` may still show the pid | 4 | use `perf`/`perfcollect` for native processes |
| DAC missing/mismatched | `could not create a .NET <ver> runtime over … (missing/mismatched DAC?)` | 4 | install the matching runtime, or use `--dump` |
| gcdump without the tool | `reading a .gcdump needs the dotnet-gcdump tool …` | 4 | `dotnet tool install -g dotnet-gcdump`, or `dotnet-dump collect` + `--dump` |
| heap walk found nothing | `the heap walk found no objects[ and the GC structures are not in a valid state for traversal]` | 4 | retry against a dump taken at a quiescent point |
| unusable `--dump` file | `could not read dump '<path>': …` | 4 | verify the file is a minidump/core, not a `.gcdump` |
| bad command line | `UsageException` | 2 | `error: <message>` + usage |
| idle target | `samples == 0` | 3 | "the sample profiler only emits stacks while the target is executing managed code" |

## 8. Artifact staging

| item | rule |
|---|---|
| naming | `dotspark-<pid>-<yyyy-MM-dd_HH-mm-ss>.sparkprofile` / `.sparkhealth`; heap: `dotspark-<label>-<ts>.sparkheap` where `label` is the pid or the dump/gcdump file stem |
| atomicity | heap writes `.tmp` then `File.Move(overwrite: true)`; sampler/health are written by `DotSparkSession.Save*` into the same directory |
| directory | `--out` created if missing (`Directory.CreateDirectory`) |
| staging for the sidecar | the sidecar's text log stays where the *target* wrote it (`DOTSPARK_PROFILER_LOG` or `/tmp/dotspark-profiler-<pid>.log`); the host only reads it, never moves it (it may still be open for writing) |
| perfmap | the target's `/tmp/perf-<pid>.map`/`jit-<pid>.dump` are read in place by `PerfMapResolver`; they must not be deleted by the tool unless `PerfMapBootstrap.Disable` closed them |
| transfer to a different host | none in this iteration: `dotspark-ipc` writes into a local directory. A remote host must copy the artifacts, because the target's `/tmp` and the host's `--out` are the only shared state (and the ring is in-process, design/02 §6) |

## 9. Timeouts, cancellation, cleanup

| path | behaviour |
|---|---|
| `attach` | `--duration` bounds collection; the loop sleeps 1 s and can be interrupted by the process being killed; `using var session` disposes the EventPipe session and (on Linux) disables the perfmap |
| `EventPipeCollector.Stop()` | `session.Stop()` then `_reader.Wait(5 s)`; a stuck reader is abandoned, not joined forever |
| `ProfilerState.Stop()` (if the sidecar is present) | join the flusher ≤2 s, final flush, dispose the log |
| ClrMD | `DataTarget`/`ClrRuntime` are `using`; the target resumes when `DataTarget` is disposed (suspend-attach) |
| live viewer | publish failures are warnings; a failed `--live` start downgrades the run to offline |
| exit cleanup | no temp files are left behind: `.tmp` is only created immediately before a rename, and a failed rename leaves a `.tmp` next to the target path (last-resort residue; acceptable, and never a partial artifact under the final name) |

## 10. Validation plan

| id | test | expected |
|---|---|---|
| I1 | `dotspark-ipc list` with a live .NET target | target pid + name; exit 0 |
| I2 | `dotspark-ipc list` with a dying/zombie process in the mix | list still completes, at most a warning on stderr |
| I3 | `dotspark-ipc attach --pid <busy> --duration 5 --out /tmp/x` | `.sparkprofile`+`.sparkhealth` written, `samples > 0`, `gc records ≥ 0`; exit 0 |
| I4 | `dotspark-ipc attach --pid <idle>` | `exit 3`, explanatory message, artifacts still written with zero samples |
| I5 | `dotspark-ipc attach --pid <pid of a process in another user's session>` | `exit 4`, message contains the diagnostics client's inner exception, no stack trace |
| I6 | `dotspark-ipc attach --pid <native process>` | `exit 4` (no diagnostics endpoint) — asserts the message names the pid |
| I7 | `dotspark-ipc heap --pid <busy>` | `.sparkheap` written, entries ranked by bytes, `dotspark.heap.source=clrmd-live`, `dotspark.heap.pause_ms > 0` |
| I8 | same with `ptrace_scope=1` and a non-descendant target | `exit 4`, `Permission=true` message + the yama/ptrace hint |
| I9 | `dotspark-ipc heap --dump <core>` | `.sparkheap` written, `source=clrmd-dump`, no ptrace needed |
| I10 | `dotspark-ipc heap --gcdump <file.gcdump>` with `dotnet-gcdump` installed | `.sparkheap` written, `source=gcdump`, printed `heap reader: dotnet-gcdump <ver>`; totals match the graph |
| I11 | `dotspark-ipc heap --gcdump <file.gcdump>` without the tool | `exit 4` with the install hint |
| I12 | `dotspark-ipc heap --gcdump <a core dump>` | `exit 4` "not a dotnet-gcdump file … use --dump" |
| I13 | `dotspark-ipc info --pid <busy>` | runtime version, modules, types, methods, heap bytes; exit 0 |
| I14 | `dotspark-ipc heap --pid X --dump Y` | `exit 2`, "requires exactly one of" |
| I15 | unknown option | `exit 2`, no partial artifact |
| I16 | heap artifact self-check | the written `.sparkheap` re-parses, `order` is 1..N contiguous (viewer contract) |

## 11. Evidence and open items

Verified while writing this design (this workstation, linux-x64, .NET 10.0.12):

| fact | source |
|---|---|
| `DiagnosticsClient.GetPublishedProcesses()` is `public static`; `GetProcessInfo()` is `internal` in the pinned 0.2.745401 | `ilspycmd` over the pinned package |
| the enumeration reads `/proc/<pid>/environ` and aborts on a dying process | `ListCommand` doc comment + the client's implementation |
| ClrMD 4.1 API shapes used here exist: `DataTarget.AttachToProcess(int, bool, DataTargetOptions)`, `DataTarget.LoadDump(string, DataTargetOptions)`, `ClrInfo.CreateRuntime()`, `ClrHeap.EnumerateObjects()`, `ClrHeap.CanWalkHeap`, `ClrObject.Size/IsValid/IsFree`, `ClrRuntime.EnumerateModules()` | package XML docs (4.1.745802) |
| socket naming `dotnet-diagnostic-<pid>-<seq>-socket` | MS docs (`docs/core/diagnostics/`) + client implementation |
| attach needs no ptrace; `heap --pid` does | MS docs (EventPipe privilege table) + ClrMD's ptrace-based reader |

Open items:

| id | item | status |
|---|---|---|
| J1 | `--sidecar` for `attach` (design/02 §13 P2 dependency: attach options blob) | not implemented; log-tailing design sketched in §4.2 |
| J2 | `heap` from an **EventPipe** heap-dump session (mask S1 + `BulkType`/`GCBulkRootEdge`/`GCSampledObjectAllocation`) for the no-ptrace case | not implemented; `01-collection.md` S1 reserves the mask |
| J3 | `attach` against a target in another pid namespace/container: today only `--pid=host`-style setups work | documented limitation, no code |
| J4 | Very large heaps: the live walk holds `Dictionary<ClrType,(count,bytes)>`; at 10⁸ objects this is the memory peak, not the artifact | unmeasured; `heavy-dependency-phase-profile-and-memory-bound` class of work |
| J5 | `.gcdump` via reflection depends on the installed `dotnet-gcdump` internals (`GCHeapDump`, `MemoryGraph.HistogramByTypeXml`) | works today; version-fragile by construction, guarded by the "tool missing" error path |
| J6 | `ExitNoSamples` = 3 is only meaningful for `attach`; `collect` in-target should use the same code for consistency | convention to confirm in `design/05`/CLI |
