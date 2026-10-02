# 02 — Profiler sidecar (`DotSpark.Profiler`)

Owner: `src/DotSpark.Profiler/**` + `src/DotSpark.Profiler.Abstractions/**`.
Consumers: `DotSpark.Common` (`Api/DotSparkSession.cs` → `ProfilerControlHost`), `DotSpark.Cli`/`DotSpark.Ipc` (launch or attach it).

## 0. Why a profiler at all

Everything in `01-collection.md` works without touching the target. Three things do not:

| fact only the profiling API has | where it comes from | why EventPipe cannot supply it |
|---|---|---|
| GC **reason** (`COR_PRF_GC_REASON`), generation bitmask, exact GC start/finish pairs | `GarbageCollectionStarted` / `GarbageCollectionFinished` | `GC.GetGCMemoryInfo()` has no reason (CoreCLR exposes it only on the GC event stream/profiler); the event stream's `GCStart.reason` only distinguishes induced/other at the runtime's discretion |
| JIT code range **at the moment of compilation** (address + size + function id) | `JITCompilationFinished` + `GetCodeInfo2/3` | EventPipe JIT events are level-filtered and their `MethodJITInformation` payloads are projection-dependent |
| allocation and root callbacks (`ObjectAllocated`, `SurvivingReferences2`, `RootReferences2`, `ConditionalWeakTableElementReferences`) | `ICorProfilerCallback*` | only exist on the profiling API |

Everything the sidecar records is *additive*: losing it degrades provenance and GC reasons but never the sample tree (design/01 §9).

## 1. Project

`src/DotSpark.Profiler/DotSpark.Profiler.csproj`:

```xml
<AssemblyName>DotSparkProfiler</AssemblyName>
<RootNamespace>DotSpark.Profiler</RootNamespace>
<PublishAot>true</PublishAot>
<NativeLib>Shared</NativeLib>
<EventSourceSupport>true</EventSourceSupport>
<IsPackable>false</IsPackable>
<InvariantGlobalization>true</InvariantGlobalization>
<_SuppressNativeLibEventSourceWarning>true</_SuppressNativeLibEventSourceWarning>
```

| setting | effect (verified on this workstation, linux-x64, .NET 10.0.12) |
|---|---|
| `PublishAot` + `NativeLib=Shared` | `dotnet publish -r linux-x64` emits a **shared library named `<AssemblyName>.so`** (`DotSparkProfiler.so`, plus `DotSparkProfiler.so.dbg`) — *not* `lib*.so` |
| exports | exactly three dynamic symbols: `DllGetClassObject` (Silhouette-generated), `DotSparkProfiler_GetControl` (ours), `DotNetRuntimeDebugHeader@V1.0` (AOT runtime header) — verified with `nm -D --defined-only` |
| `EventSourceSupport` | keeps `EventSource` alive under trimming (the AOT-safe code rule in AGENTS.md); `_SuppressNativeLibEventSourceWarning` silences the SDK's native-library warning about it |
| `InvariantGlobalization` | no ICU dependency in the target's profiler module |
| symbols | keep the `.dbg` file for post-mortem; ship it beside the `.so` (never stripped-only) |
| no reflection / no `dynamic` | Silhouette's source generator, `[GeneratedComInterface]`/`ComWrappers` and `[UnmanagedCallersOnly]` are all AOT-legal; the DllImport-free rule holds (the only pointer use is the host's single export call, §5) |

## 2. Silhouette wiring

```csharp
[Profiler("cf01371d-f5b9-4800-8e8c-c2a42425ec4c")]            // ABI: CORECLR_PROFILER value
internal sealed partial class DotSparkCorProfiler : CorProfilerCallback5Base
{
    protected override HResult Initialize(int iCorProfilerInfoVersion) { … }
}
```

| element | fact |
|---|---|
| GUID | `cf01371d-f5b9-4800-8e8c-c2a42425ec4c`. ABI: it is the `CORECLR_PROFILER`/`DOTNET_PROFILER` value, the `AttachProfiler` lookup key and the `[Profiler]` argument. Never change it without versioning the artifact metadata |
| base class | `CorProfilerCallback5Base`: `ICorProfilerCallback`(Suspend/Restart, ObjectAllocated, RootReferences) + 2 (GC start/finish, `SurvivingReferences`, `RootReferences2`) + 3 (`InitializeForAttach`, detach) + 4 (`MovedReferences2`, `SurvivingReferences2`) + 5 (`ConditionalWeakTableElementReferences`). It is the lowest version that carries every callback this design consumes; the `ICorProfilerInfoN` fields it exposes are independent of the callback version |
| base-class fields | `CorProfilerCallbackBase` queries `ICorProfilerInfo`…`ICorProfilerInfo15` in order and stops at the first unsupported version; upstream also exposes `ICorProfilerInfo`…`15` instances. **Measured on CoreCLR 10.0.12: all of `Info`, `Info2`, `Info5`, `Info9`, `Info15` are non-null and `Initialize` receives `15`** |
| generated export | `Silhouette.SourceGenerator.ProfilerAttributeSourceGenerator` emits a `file static class DllMain` with `[UnmanagedCallersOnly(EntryPoint = "DllGetClassObject")] static HResult DllGetClassObject(Guid* rclsid, Guid* riid, nint* ppv)`; a GUID mismatch returns `HResult.CORPROF_E_PROFILER_CANCEL_ACTIVATION`, otherwise `*ppv = ClassFactory.For(new DotSparkCorProfiler())` |
| class factory | `Silhouette.ClassFactory` wraps the profiler in `NativeObjects.IClassFactory` and hands back `ICorProfilerCallback` from `CreateInstance`. Nothing in this repo writes a vtable |
| regeneration | the generator runs from the `[Profiler]` attribute; adding a second `[Profiler]` class would emit a duplicate export and fail the AOT link |

`Silhouette` is pinned centrally (`Directory.Packages.props`, 4.2.0) and referenced by `DotSpark.Profiler` plus `DotSpark.Profiler.Abstractions` (the contract types are `[GeneratedComInterface]`, so the abstractions project must not be AOT-incompatible either).

## 3. `Initialize` / `InitializeForAttach` / shutdown

```csharp
private const COR_PRF_MONITOR EventMask =
    COR_PRF_MONITOR.COR_PRF_MONITOR_GC
    | COR_PRF_MONITOR.COR_PRF_MONITOR_JIT_COMPILATION
    | COR_PRF_MONITOR.COR_PRF_MONITOR_CLASS_LOADS
    | COR_PRF_MONITOR.COR_PRF_MONITOR_MODULE_LOADS
    | COR_PRF_MONITOR.COR_PRF_MONITOR_ASSEMBLY_LOADS;

protected override HResult Initialize(int iCorProfilerInfoVersion)
{
    if (iCorProfilerInfoVersion < 5) return HResult.E_FAIL;   // SetEventMask2 / GC + detach-era info APIs
    ProfilerState.Instance.Info = ICorProfilerInfo;            // used for module/method name lookups
    var r = iCorProfilerInfoVersion >= 5
        ? ICorProfilerInfo5.SetEventMask2(EventMask, COR_PRF_HIGH_MONITOR.COR_PRF_HIGH_MONITOR_NONE)
        : ICorProfilerInfo.SetEventMask(EventMask);
    if (!r.IsOK) return r;
    ProfilerState.Instance.Start();                            // opens the log, starts the flusher thread
    return HResult.S_OK;
}
```

| decision | reason |
|---|---|
| mask bits | GC (`0x80`) for GC start/finish/surviving/moved/root callbacks; JIT (`0x20`) for `JITCompilationFinished` code ranges; MODULE (`0x4`)/ASSEMBLY (`0x8`)/CLASS (`0x2`) loads for the module table and object type names |
| `COR_PRF_MONITOR_CACHE_SEARCHES` **excluded** | it fires on every NGEN/R2R cache lookup and roughly doubles callback volume for a signal the spark model does not consume. `JITCachedFunctionSearchFinished` stays implemented but inert so the signal can be turned on by mask change alone |
| no `COR_PRF_DISABLE_INLINING`/`_OPTIMIZATIONS`/`_ALL_NGEN_IMAGES` | they are `COR_PRF_MONITOR_IMMUTABLE` and would change the *target's* code generation. Never set them: profiling must not change what is measured |
| `SetEventMask2` when available | `ICorProfilerInfo5.SetEventMask2(COR_PRF_MONITOR, COR_PRF_HIGH_MONITOR)` is the only way to select high monitors; `COR_PRF_HIGH_MONITOR_NONE` today, `..._ALLOCATION_SAMPLING` when the allocation phase lands |
| attach mask restriction | after `AttachProfiler` the runtime rejects any bit outside `COR_PRF_ALLOWABLE_AFTER_ATTACH` (`COR_PRF_MONITOR_THREADS\|MODULE_LOADS\|ASSEMBLY_LOADS\|APPDOMAIN_LOADS\|ENABLE_STACK_SNAPSHOT\|MONITOR_GC\|MONITOR_SUSPENDS\|MONITOR_CLASS_LOADS\|MONITOR_EXCEPTIONS\|MONITOR_JIT_COMPILATION\|ENABLE_REJIT`). Every bit in `EventMask` is inside that set, so the same mask is legal for both load paths; `COR_PRF_ENABLE_OBJECT_ALLOCATED`/`COR_PRF_MONITOR_OBJECT_ALLOCATED` are **not** attach-legal and stay off |
| `InitializeForAttach(int iCorProfilerInfoVersion, ReadOnlySpan<byte> clientData)` | fires instead of `Initialize` on `AttachProfiler`; `clientData` is the `byte[] additionalData` the host passed. Today it just sets the same mask and returns `S_OK`; it is the designed carrier for attach-time options |
| `ProfilerAttachComplete` | return `S_OK`; this is the point at which the profiler may assume no further startup events are replayed |
| `Shutdown` | called on runtime shutdown (and before process exit); `ProfilerState.Stop()` joins the flusher (≤2 s), flushes and disposes the log |

## 4. Callbacks collected

| callback | mask bit | what is recorded | constraints honoured |
|---|---|---|---|
| `Initialize` | — | version, `Info` handle, `SetEventMask2` result | nothing heavy before the mask is set |
| `GarbageCollectionStarted(Span<bool> generationCollected, COR_PRF_GC_REASON reason)` | `MONITOR_GC` | `ProfilerEventKind.GcStarted`, `Flags` = generation bitmask, `Value` = reason, `GcCount++`, `_gcStartTicks` | **no allocation, no lock, no I/O** — the detail string stays null; the flusher renders it |
| `GarbageCollectionFinished()` | `MONITOR_GC` | `GcFinished`, `Value` = duration ms (`Environment.TickCount64` delta) | same |
| `JITCompilationFinished(FunctionId, HResult, bool)` | `MONITOR_JIT_COMPILATION` | `JitCompilationFinished`, `Address` = code start (`GetCodeInfo`/`GetCodeInfo2`), `Value` = code size, `Secondary` = function id, detail = `module!method` | metadata lookups happen here (JIT callbacks may allocate); exceptions are caught and downgrade the detail to null |
| `JITCachedFunctionSearchFinished(FunctionId, COR_PRF_JIT_CACHE)` | `MONITOR_CACHE_SEARCHES` (off) | `JitCachedFunctionSearchFinished`, `Value` = result | inert today |
| `ModuleLoadFinished(ModuleId, HResult)` / `ModuleUnloadFinished` | `MONITOR_MODULE_LOADS` | `ModuleLoaded`/`ModuleUnloaded`, `Address` = base load address, `Secondary` = module id, detail = module path | `GetModuleInfo` result cached in a 16-slot direct-mapped cache keyed by `ModuleId >> 4` |
| `AssemblyLoadFinished(AssemblyId, HResult)` | `MONITOR_ASSEMBLY_LOADS` | `AssemblyLoaded`, `Secondary` = assembly id, `Value` = HRESULT | no lookups |
| `Shutdown()` | — | stops the flusher, flushes, disposes the log | — |
| `JITCompilationStarted`, `ClassLoad*`, `ObjectAllocated`, `SurvivingReferences2`, `RootReferences2`, `ConditionalWeakTableElementReferences` | not overridden | phase 2 (allocation/root work): the ring kinds and the `COR_PRF_HIGH_MONITOR` slot already exist, but enabling them without a consumer would only add target overhead |

Metadata discipline (from `ProfilerState.ResolveMethodName`): `GetModuleMetaDataImport2(..., CorOpenFlags.ofRead)` hands out an **AddRef'd** interface; `Release()` is called in a `finally` and the import is never cached across callbacks. Name resolution failures return `null` and never fault the profilee.

## 5. Host ↔ sidecar contract

Two surfaces, both in `DotSpark.Profiler.Abstractions`:

**a) The module's only non-profiler export** (`ProfilerExports`):

```csharp
[UnmanagedCallersOnly(EntryPoint = "DotSparkProfiler_GetControl")]
public static nint GetControl()          // returns a CCW for the control singleton, cached in a static
```

**b) A `[GeneratedComInterface]` control object** (`DotSpark.Profiler.Abstractions/IDotSparkProfilerControl.cs`):

```csharp
[GeneratedComInterface(StringMarshalling = StringMarshalling.Utf8)]
[Guid("fd288b03-99a5-40bd-a87c-9f9b8d59f2f4")]
public partial interface IDotSparkProfilerControl
{
    long GetEventCount();
    long GetGcCount();
    long GetJitMethodCount();
    string GetLogPath();
    NativeBuffer GetEventBuffer();
}
```

implemented by `[GeneratedComClass] ProfilerControl` over `ProfilerState.Instance`, and exposed as a CCW with `new StrategyBasedComWrappers().GetOrCreateComInterfaceForObject(control, CreateComInterfaceFlags.None)`.

Host side (`ProfilerControlHost`, one static connection per process):

```csharp
s_moduleHandle = NativeLibrary.Load(modulePath);                     // resolves to the already-mapped profiler module
NativeLibrary.TryGetExport(s_moduleHandle, "DotSparkProfiler_GetControl", out s_entryPoint);
instance = ((delegate* unmanaged<nint>)s_entryPoint)();               // the single function-pointer surface
s_wrappers = new StrategyBasedComWrappers();
s_control  = (IDotSparkProfilerControl)s_wrappers.GetOrCreateObjectForComInstance(instance, CreateObjectFlags.None);
```

Rules that are ABI, not style:

| rule | why |
|---|---|
| exactly one exported control entry point, no arguments, `nint` return | AGENTS.md: the only allowed function-pointer surface. No IID negotiation at the export: the CCW is created for the single interface the generator emitted |
| everything else goes through the generated COM interface | the vtable is produced by the source generator on both sides; there is no hand-written vtable, no `Marshal.GetDelegateForFunctionPointer` per method, no `[DllImport]` glue |
| the module handle, the export pointer, the `ComWrappers` instance and the RCW are pinned in statics and **never freed** | the CCW is refcounted; releasing the RCW would destroy the control object while the profilee is still running. `NativeLibrary.Load` on an already-loaded path returns the existing handle, so the profiler's own runtime-loaded mapping is the one used |
| one sidecar per process | the export returns a process-wide singleton; a second module path is rejected with `already connected to '<path>'` rather than silently aliasing state |
| **no callbacks from sidecar into host** | there is deliberately no `IDotSparkEventSink`. Cross-runtime CCW↔RCW calls in that direction (sidecar calling a host-implemented object from a profiler callback thread) are unverified here and would put host code inside a GC callback. Events travel by the ring instead; the host polls. Adding a sink later requires its own validation item |
| no P/Invoke, no `Marshal.GetObjectForIUnknown` | classic COM activation is Windows-only; `ComWrappers` + `StrategyBasedComWrappers` is fully managed and works on Linux/macOS |

## 6. ABI of the ring

`ProfilerEvent` (48 bytes, `Pack = 8`, `LayoutKind.Sequential`) and `NativeBuffer` are declared in the abstractions assembly. Field order, meaning and kind numbering are ABI: never reorder, never renumber, never reuse a retired kind.

```csharp
[StructLayout(LayoutKind.Sequential, Pack = 8)]
public struct ProfilerEvent
{
    public long TimestampUnixMs;   // 0  wall clock at the callback
    public long Sequence;          // 8  1-based monotonic write counter
    public int  Kind;              // 16 ProfilerEventKind
    public int  Flags;             // 20 GC start: generation bitmask (bit i = gen i); otherwise 0
    public long Value;             // 24 GC start: reason (0 other, 1 induced); GC finish: duration ms;
                                   //    JIT: native code size; module/assembly: HRESULT
    public long Address;           // 32 JIT: code start; module: base load address; otherwise 0
    public long Secondary;         // 40 JIT: FunctionId; module: ModuleId; assembly: AssemblyId
}

public struct NativeBuffer        // descriptor returned by GetEventBuffer()
{
    public nint Pointer;          // pinned ProfilerEvent[4096]
    public int  Length;           // number of live entries (min(head, 4096))
    public int  Stride;           // Marshal.SizeOf<ProfilerEvent>()
    public int  Offset;           // index of the oldest live entry; entries are chronological from here, wrapping
    public int  Reserved;         // 0
}
```

| property | value |
|---|---|
| storage | `ProfilerEvent[4096]` allocated once, pinned with `GCHandle.Alloc(ring, GCHandleType.Pinned)` in the `ProfilerState` constructor |
| writer | `Record()`: `Interlocked.Increment(ref _head)`, slot = `(sequence - 1) & 4095`, single struct assignment. No lock, no allocation, no I/O — safe from a GC callback |
| reader | `GetEventBuffer()` snapshots `head`, derives `Length`/`Offset`; the host reads slots by index. Slots are read without synchronisation: a reader may observe a torn or overwritten slot, which is why `Sequence` exists |
| loss | more than 4096 events between polls overwrites the oldest. `GetEventCount()` still returns the true monotonic total, so the host reports `dropped = EventCount - consumed` |
| details | per-slot `string?` (`_details[]`) is written from the JIT/module callbacks and consumed by the **log flusher only**; it is never handed across COM. GC slots always have `null` details |
| thread-safety rule for implemented kinds | a reader that wants only durable data reads `Sequence` before and after the struct copy and discards the slot when it changed (exactly what `Flush()` does) |

`ProfilerEventKind`: `None=0, GcStarted=1, GcFinished=2, JitCompilationFinished=3, JitCachedFunctionSearchFinished=4, ModuleLoaded=5, ModuleUnloaded=6, AssemblyLoaded=7`.

### 6.1 Text log (the only cross-process-visible output)

`ProfilerState` also drains the ring into a line-oriented log so a host that cannot reach the COM object (i.e. an attach from another process) still gets the profiler's knowledge:

| property | value |
|---|---|
| path | `DOTSPARK_PROFILER_LOG` if set, else `/tmp/dotspark-profiler-{pid}.log`; reported through `GetLogPath()` |
| format | one line per event, UTF-8, TSV: `<unixMs>\t<kind-name>\t<detail>\n`; `kind-name` ∈ `none|gc-started|gc-finished|jit|jit-cached|module-loaded|module-unloaded|assembly-loaded` |
| detail | `module!method` when a detail string exists (JIT); otherwise rendered from the numeric fields: `induced|other gen=<g0..g4>`, `durationMs=<n>`, `addr=0x<hex>`, `length=<n> path` |
| stream | `FileMode.Create`, `FileAccess.Write`, `FileShare.ReadWrite`, `FileOptions.WriteThrough` — a reader can tail it while the profilee runs |
| cadence | background `Thread` named `DotSparkProfiler.Log`, every 250 ms; runs `Flush()` on shutdown too |
| tear handling | a slot whose `Sequence` does not equal `expected + 1`, or whose `Sequence` changed between copy and detail read, is skipped |
| failure | an unwritable path ⇒ `_log = null`, `LogPath = ""`; a write failure ⇒ log stops, ring keeps working. Never retried, never rethrown: logging must not become a retry storm or fault the profilee |
| truncation | 512-char line buffer; details longer than that are truncated, never split across lines |

## 7. Load paths

### 7.1 Startup (launcher env)

| variable | value |
|---|---|
| `CORECLR_ENABLE_PROFILING` (or `DOTNET_ENABLE_PROFILING` on .NET 11+) | `1` |
| `CORECLR_PROFILER` (or `DOTNET_PROFILER`) | `{cf01371d-f5b9-4800-8e8c-c2a42425ec4c}` |
| `CORECLR_PROFILER_PATH` (or `DOTNET_PROFILER_PATH`, `_32`/`_64`/`_ARM32`/`_ARM64`) | absolute path to `DotSparkProfiler.so`/`.dll` |
| `DOTSPARK_PROFILER_LOG` | optional log path override |
| `DOTNET_PerfMapEnabled` | optional C7/C8 without IPC (`3` perfmap, `2` jitdump, `1` both) |

Verified: CoreCLR 10.0.12 loaded the AOT library from these variables, called `Initialize(15)` and delivered `ModuleLoadFinished`, `JITCompilationFinished`, `GarbageCollectionStarted`/`Finished`.

### 7.2 Attach to a running process

```csharp
new DiagnosticsClient(pid).AttachProfiler(TimeSpan.FromSeconds(15), ProfilerGuid, "/abs/DotSparkProfiler.so", additionalData);
```

* The runtime calls `DllGetClassObject` with the profiler GUID, then `InitializeForAttach(version, clientData)` and finally `ProfilerAttachComplete`.
* `AttachProfiler` throws `ProfilerAlreadyActiveException` when any profiler is already loaded, and `UnsupportedCommandException` on runtimes without the attach command; NativeAOT targets have no CLR profiling API at all (design/03 D3).
* Attach cannot replay startup events: only module/method knowledge created *after* attach (plus the runtime's `*DCStart*` replay for the module table) is visible. `InitializeForAttach` must therefore set the same mask and return `S_OK` without depending on any pre-attach callback having run.
* Status: the code path exists in the sidecar (`InitializeForAttach`); end-to-end attach of *this* module has not been re-measured since the mask was fixed — see §11 V5.

### 7.3 Startup with the runtime suspended (deterministic alternative)

For a launcher that must know the profiler is in place before the first user code runs:

1. target env `DOTNET_DiagnosticPorts=/path/sock,suspend` and `DOTNET_EnableDiagnostics=1`;
2. host hosts a diagnostic-port server, waits for the connection (`DiagnosticsClientConnector.FromDiagnosticPort`, `DiagnosticsClient.WaitForConnectionAsync`);
3. host calls `DiagnosticsClient.SetStartupProfiler(guid, path)` while the runtime is paused;
4. host calls `DiagnosticsClient.ResumeRuntime()`.

This is the only way to get gap-free `JITCompilationStarted`/`ModuleLoadStarted` coverage of startup, because a later `AttachProfiler` misses everything compiled before it. Not wired in this iteration (no consumer yet).

## 8. Lifetime and shutdown hazards

| hazard | reality | rule |
|---|---|---|
| **detach** | `ICorProfilerInfo3.RequestProfilerDetach(int expectedCompletionMilliseconds)` exists and the runtime calls `ProfilerDetachSucceeded` | DotSpark **never** requests detach. Ending a session is `ProfilerState.Stop()` + the host dropping the reference; a half-detached profiler is a worse failure mode than a stopped one, and re-attach after detach risks `ProfilerAlreadyActiveException` |
| **a faulting profiler kills the target** | an unhandled exception or AV in a callback is a target crash | every callback body is allocation-free and wrapped where it touches metadata; catches downgrade to "no detail", never propagate. The GC callbacks in particular touch only pre-allocated arrays and `Interlocked` |
| **reentrancy** | `GarbageCollectionStarted` runs inside a runtime suspension | no locks, no allocation, no I/O, no `Debug`-only string formatting, no calls that can trigger a GC |
| **duplicate activation** | Silhouette's generated `DllGetClassObject` constructs a *new* callback object per activation | all state lives in the `ProfilerState.Instance` static, so a second instance shares one ring, one log and one counter set |
| **module loaded twice** | the launcher loads the profiler via env; `DotSparkSession` then loads the same path via `NativeLibrary.Load` | `dlopen` returns the existing handle; the host must never `Free` it (pinned statics) and must not load a *different* path (rejected) |
| **shutdown ordering** | `Shutdown` may run on a different thread than callbacks | `_shutdown = true`, join the flusher (≤2 s), final `Flush()`, dispose the stream. `Volatile`/`Interlocked` only |
| **overhead creep** | every enabled bit is a per-event cost on the target's threads, and D9 (ring wrap) loses data silently | mask change is a review item; the ring is fixed-size and the flusher is best-effort |
| **`Info` validity** | the `ICorProfilerInfo*` pointers come from the `IUnknown` passed to `Initialize` and stay valid for the process | store `ICorProfilerInfo` in `ProfilerState.Info` once, never re-query per callback |

## 9. Overhead budget

| callback | measured/expected |
|---|---|
| GC start/finish | one struct write + `Interlocked` ≈ tens of ns; no allocation |
| JIT finished | one metadata lookup (`GetModuleMetaDataImport2` + `GetMethodProps` + `Release`) + name concat; the only allocating path, and it is per compiled method |
| module load | one `GetModuleInfo` per module + cached by `ModuleId` (16 slots) |
| flusher | 4 wakes/s, drains ≤4096 slots, writes UTF-8 lines; runs on its own background thread |
| memory | ring 4096 × 48 B = 192 KB pinned, plus the detail strings for the live window |

## 10. Threading model

| thread | work |
|---|---|
| runtime callback threads (JIT, GC, loader) | `Record*` only |
| `DotSparkProfiler.Log` (ours, background) | drain ring → text log |
| host thread | `GetEventCount()`/`GetGcCount()`/`GetJitMethodCount()`/`GetLogPath()`/`GetEventBuffer()` on demand |

No profiler-owned thread calls into the runtime except the flusher's `FileStream` writes.

## 11. Validation plan

| id | test | expected (RED before / GREEN after) |
|---|---|---|
| V1 | `nm -D --defined-only DotSparkProfiler.so` | exactly `DllGetClassObject`, `DotSparkProfiler_GetControl`, `DotNetRuntimeDebugHeader` |
| V2 | run a target with `CORECLR_ENABLE_PROFILING=1 CORECLR_PROFILER={cf01371d…} CORECLR_PROFILER_PATH=$PWD/DotSparkProfiler.so` | log exists, first line `Initialize`-equivalent state: version ≥ 5 (measured **15** on 10.0.12), `SetEventMask2` `S_OK` |
| V3 | same run with a GC-forcing target | ≥1 `gc-started` with `induced`/`other` and a 5-generation mask, then `gc-finished` with a duration |
| V4 | same run with JIT activity | ≥1 `jit` line with `addr=0x…`, size > 0 and a `module!method` detail |
| V5 | `AttachProfiler` at a live target, then force GCs | `InitializeForAttach` state logged, `ProfilerAttachComplete`, GC lines start appearing **only after** attach |
| V6 | in-process host: `ProfilerControlHost.TryConnect(soPath, …)` in a process that already has the profiler mapped | `GetEventCount()`/`GetGcCount()` non-zero, `GetLogPath()` non-empty, `GetEventBuffer().Length > 0` |
| V7 | control call with the profiler *not* activated (host loads the `.so` without the env vars) | `TryConnect` succeeds on the export, but counts stay 0 and `GetLogPath()` is empty — must be reported as "sidecar not initialized", never as a crash |
| V8 | ring wrap: force >4096 events | `GetEventCount() > 4096`, `NativeBuffer.Length == 4096`, `Offset` advanced; no torn slot is reported (sequence check) |
| V9 | log robustness: `DOTSPARK_PROFILER_LOG=/proc/nonexistent/x.log` | `GetLogPath()` empty, collection continues, process does not fault |
| V10 | crash containment: force an exception inside a callback in a scratch build | target survives, event recorded without detail |

Regression shape: V2–V4 are one command each against `DotSpark.Bench` (which JITs and GCs on purpose, `design/08-benchmark-harness.md`); V6 is a unit test that needs the built `.so`, so it belongs in an `[Explicit]`/skippable fixture rather than the default run.

## 12. Evidence (this workstation, .NET 10.0.12, linux-x64)

| probe | result |
|---|---|
| `PublishAot` + `NativeLib=Shared`, `AssemblyName=X` | emits `X.so` + `X.so.dbg`; `nm -D` shows `DllGetClassObject` and the custom export as `@@V1.0` |
| Silhouette 4.2.0 profiler loaded by CoreCLR via `CORECLR_*` env vars | `Initialize(iCorProfilerInfoVersion = 15)`; `Info`, `Info2`, `Info5`, `Info9`, `Info15` all non-null; `SetEventMask2(0x2AC, NONE)` → `S_OK` |
| mask `GC\|JIT\|MODULE_LOADS\|ASSEMBLY_LOADS\|THREADS` = `0x2AC` | 16 `JITCompilationFinished` callbacks with `GetFunctionInfo` + `GetModuleMetaDataImport` + `GetMethodProps` names (`<Main>$`, `.cctor`, `GetThreadStaticsBase`); 5 `ModuleLoadFinished` with `GetModuleInfo2().ModuleName` |
| GC-forcing target | 11 × `GarbageCollectionStarted` with `generationCollected.Length == 5` and reasons `0` (other) / `1` (induced), 11 × `GarbageCollectionFinished` |
| single `.so` carrying both exports | `DllGetClassObject@@V1.0` **and** `DotSparkProfiler_GetControl@@V1.0` in one shared library |
| managed host calling the export in a process where the same `.so` is the profiler | `NativeLibrary.Load` + `GetExport` + function pointer → `[GeneratedComInterface]` object; `Pid()` returned the calling process, `Ping(41)` → `42`, profiler callbacks kept firing |
| baseline for the ring constants | `ProfilerEvent` = 8+8+4+4+8+8+8 = 48 B, `Pack = 8`; 4096 slots = 192 KB pinned |

## 13. Open items

| id | item | status |
|---|---|---|
| P1 | `GetEventBuffer()` is read-only and lossy on wrap; the host learns about the loss only by comparing `GetEventCount()` with what it consumed. Add a `GetDroppedCount()` or embed the head sequence in `NativeBuffer.Reserved` when a consumer needs exact provenance. | design gap, cheap to close |
| P2 | `InitializeForAttach` currently ignores `clientData`; the attach path has no way to receive options (allocation sampling, log path). Define a versioned blob (first 4 bytes = version) before the first release that uses it. | **ABI decision pending** |
| P3 | The class/type bit (`COR_PRF_MONITOR_CLASS_LOADS`) is enabled but nothing consumes `ClassLoadFinished`; either wire the type table or drop the bit (it costs a callback per loaded type). | open |
| P4 | `GetCodeInfo2`/`GetCodeInfo3` for the JIT code range: the sidecar records `Address`/`Value` today; whether `GetCodeInfo3` (rejit-aware) is needed to stay correct with tiered compilation and OSR is [unverified]. | [unverified] |
| P5 | Whether a warmed-up process delivers `JITCompilationFinished` for tier-1 re-jits with the same `FunctionId` (`GetCodeInfo2` would then return several ranges) — validate with a tiered-compilation probe before the sidecar's ranges are trusted as unique. | [unverified] |
| P6 | Detaching cleanly (and re-attaching in the same process) is deliberately unsupported; if a long-lived launcher needs it, `RequestProfilerDetach` + `ProfilerDetachSucceeded` must be implemented together with a fresh-activation test. | deferred by design |
