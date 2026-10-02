# 04 — Symbolication

Everything in `src/DotSpark.Common/Symbolication/**`. Input: raw instruction pointers captured by the sampler
(`DotSpark.Sampling`) or handed out by the sidecar/EventPipe heap tables. Output: `DotSpark.Sampling.Frame`
values that the aggregation tree and the spark export build on.

Spark's stack nodes carry `class_name`, `method_name`, `method_desc`, `line_number`, `parent_line_number`
(`src/DotSpark.Common/Proto/spark_sampler.proto`, `StackTraceNode` fields 3,4,7,5,6). Symbolication is what
turns an address into those five strings/ints; a missing symbol is legal, a missing `method_name` is not
(the viewer's node identity is `(className, methodName, methodDesc)` — `sampler/data/SourcesMap.ts` keys
`methodSources` by `${className};${methodName};${methodDesc}`).

## 1. Invariants

| # | Invariant | Enforced by |
|---|---|---|
| I1 | Resolution is total: `SymbolResolverChain.Resolve` never returns `default` and never throws. | `Symbolication/SymbolResolverChain.cs` (`try/catch` per resolver, `SymbolResult.Unknown(query.Ip)` fallback) + `UnknownSymbolResolver` as the last element |
| I2 | A resolver that returns `false` is skipped, not consulted again; a resolver that throws does not take the chain down. | `SymbolResolverChain.Resolve` |
| I3 | A resolver that succeeds MUST set `MethodName` to a non-empty string; `MethodName` is the identity key. | `SymbolResolverChain.Resolve` checks `result.MethodName is not null`; `UnknownSymbolResolver` substitutes `0x{ip:X16}` |
| I4 | Readers never block: every mutable table is an immutable snapshot behind `Volatile.Read`/`Volatile.Write`. | `PerfMapResolver._table`, `NativeModuleMap._ranges`, `ManagedMethodTable._entries`, `ElfSymbolResolver._cache` |
| I5 | Resolvers are safe to call from the sampler thread and from the aggregating thread concurrently. | I4; no locks in `TryResolve` |
| I6 | Resolution failure is observable, never fatal: `SymbolKind.Unknown` + `Resolver == "unknown"` + `LineNumber == -1`. | `SymbolResult.Unknown`, `UnknownSymbolResolver` |

## 2. Contract (`Symbolication/ISymbolResolver.cs`)

```csharp
enum SymbolKind { Unknown = 0, Managed = 1, Native = 2, Jit = 3, Kernel = 4 }
readonly record struct SymbolQuery(nuint Ip, ulong ModuleBase, string? ModulePath, int Pid);
readonly record struct SymbolResult(string Module, string ClassName, string MethodName,
                                    string? MethodDesc, int LineNumber, SymbolKind Kind, string Resolver);
interface ISymbolResolver { string Name { get; } bool TryResolve(in SymbolQuery query, out SymbolResult result); }
```

* `SymbolQuery.ModuleBase`/`ModulePath` are optional hints. A resolver that needs them but finds them unset
  asks `NativeModuleMap.TryFindModule(query.Ip, out module)` itself (`ElfSymbolResolver.TryResolve`).
* `SymbolQuery.Pid` is the target process; zero means "this process" (self-sampling). Resolvers that read
  `/proc/{pid}` or `/tmp/perf-{pid}.map` resolve `pid <= 0` to `Environment.ProcessId` at construction, not
  per query.
* `SymbolResult.LineNumber == -1` means "no line information" — never `0`. That `-1` is the *internal*
  sentinel (spark calls it `NULL_LINE_NUMBER`, `StackTraceNode.java`); it must not reach the wire: upstream's
  exporter only calls `setLineNumber`/`setParentLineNumber` when the value is `>= 0`
  (`JavaNodeExporter.export`), so the viewer sees the proto3 default `0` for "unknown". The viewer's
  `sampler/components/tree/LineNumber.tsx` renders `parentLineNumber` behind a truthiness check, and `-1` is
  truthy in JavaScript — writing `-1` renders `:-1` beside every frame. Exporters therefore map unknown to `0`
  (see `design/11-verification.md` V15).
* `SymbolResult.Module` is the **short** module/assembly name (`System.Private.CoreLib`, `libcoreclr.so`,
  `Program`), never a path: it becomes `class_sources` values and the sources view list
  (`sampler/data/SourcesMap.ts`).

## 3. Chain

`SymbolResolverChain` holds `ISymbolResolver[]` behind a `Volatile` field; `Add` publishes a copy. Order is
fixed at construction, one chain per collection session (per target pid):

| Order | Resolver instance | `Name` | Source of names | Precision | Rationale |
|---|---|---|---|---|---|
| 1 | `ManagedMethodTable` (sidecar-fed) | `managed:sidecar` | `ICorProfilerCallback::JITCompilationFinished` + `GetFunctionInfo2`/`GetILToNativeMapping2` (see 06/02) | exact `[start,end)`, class/method/desc, IL→native→line | only available when the profiler was loaded at process start; when present it is gap-free from the first JIT |
| 2 | `ManagedMethodTable` (rundown/EventPipe-fed) | `managed:rundown` | `ClrRundownTraceEventParser.MethodDCStartVerbose`/`MethodDCStopVerbose`/`MethodILToNativeMapDCStop` | exact `[start,end)`, class/method/desc, line when the IL map is present | covers JIT stubs and code compiled before the sidecar latched; rundown is complete at session stop, partial while live |
| 3 | `PerfMapResolver` | `perfmap` | `/tmp/perf-{pid}.map` written by the runtime | exact `[start,end)`, `[Assembly] Ns.Type::Method(sig)`, no lines | cheapest exact-range source; parses names the runtime itself produced, but no IL map and no R2R entries |
| 4 | `ElfSymbolResolver` | `elf` | `.symtab`/`.dynsym` of the module file | nearest preceding symbol, tolerance 16 MiB, no lines | last resort for native frames: vague by construction, so never allowed to answer before an exact-range resolver |
| 5 | `MachOSymbolResolver` *(planned, see §5.4)* | `macho` | `LC_SYMTAB` of the Mach-O file | same as elf | same rationale as elf, macOS only |
| 6 | `UnknownSymbolResolver` | `unknown` | — | — | terminator; makes I1/I3 unconditional |

Why this order and not "managed first, native first":

* Exact-range resolvers (`ManagedMethodTable`, `PerfMapResolver`) can only answer for an address inside a
  known code range, so a false positive means the runtime itself attributed that address to that method.
  Gap-filling resolvers (`ElfSymbolResolver`, `MachOSymbolResolver`) answer from *the nearest preceding
  symbol*, tolerating up to 16 MiB of gap — a JIT stub living in an anonymous mapping that the ELF reader
  happens to reach would otherwise steal the query from the correct JIT table.
* The chain is asked in order **per address**, so cost is paid lazily: an address in a JIT range resolves on
  step 1–3 and never touches the file-backed readers.
* `UnknownSymbolResolver` is exclusive: it always returns `true`, so anything after it is dead. It must be
  appended last; `SymbolResolverChain` does not reorder.

Construction (per session, in `Collection/`):

```
var chain = new SymbolResolverChain(
[
    sidecarTable,        // when DotSparkOptions.EnableProfilerSidecar
    rundownTable,        // when the EventPipe/rundown channel is enabled
    new PerfMapResolver(options.Pid, perfMapPath),   // when EnablePerfMap
    new ElfSymbolResolver(NativeModuleMap.FromProcMaps(options.Pid)),  // Linux/macOS only
    new MachOSymbolResolver(),                                          // macOS only
    new UnknownSymbolResolver(),
]);
```

`Name` is duplicated ("managed" for both `ManagedMethodTable` instances in the landed code, `Symbolication/
ManagedMethodTable.cs`) — the table needs a distinguishing name so tests and logs can tell the two channels
apart: `ManagedMethodTable(string name = "managed")`, keeping the parameterless shape source-compatible.

## 4. Address → module

### 4.1 `NativeModuleMap` (`Symbolication/NativeModuleMap.cs`)

Snapshot of `/proc/{pid}/maps`, refreshed by `Refresh()`; `FromProcMaps(pid)` is the constructor.

| Rule | Detail |
|---|---|
| Kept lines | `perms[3] == 'p'` (private) **and** (`perms[2] == 'x'` **or** `perms == "r--"`). Shared, writable and anonymous mappings are dropped: JIT code lives in anonymous mappings and is covered by the perfmap/managed tables instead. |
| Path | must be non-empty and start with `/` (skips `[heap]`, `[vdso]`, `[stack]`, `anon_inode:…`, deleted files end with ` (deleted)` and are kept verbatim, so the ELF read then fails cleanly) |
| Merge | sorted by start; equal-path ranges whose start `<=` the previous end are coalesced into one `ModuleRange(Base, End, Path)` |
| Lookup | binary search on `Base`; `Base <= ip < End` |
| Concurrency | `_ranges` published with `Volatile.Write`, read with `Volatile.Read` |

`ModuleRange.Base` is the **lowest kept mapped address of the path**, i.e. the load-bias anchor `l_addr`
that `dl_iterate_phdr` would report. It is not the ELF header's own `p_vaddr`; the difference is absorbed by
`ElfTable.LoadVaddr` (§4.2).

### 4.2 ELF: PT_LOAD `p_vaddr` base (`Symbolication/ElfSymbolResolver.cs`)

ELF64 little-endian only (`e_ident[4]==2`, `e_ident[5]==1`). Parse steps, all bounds-checked against the
file length (`InRange`):

1. Program headers at `e_phoff`/`e_phentsize`/`e_phnum`. For each `PT_LOAD` (`p_type == 1`):
   * executable (`p_flags & PF_X`, `PF_X = 1`): record first `p_vaddr` as `ExecVaddr`, and the byte range
     `[p_vaddr, p_vaddr + p_memsz)` in `ExecSegments`;
   * non-writable (`(p_flags & PF_W) == 0`): `LoadVaddr = min(p_vaddr)`.
   * If no non-writable `PT_LOAD` exists, `LoadVaddr = ExecVaddr`.
2. Symbol table: `SHT_SYMTAB` (`sh_type == 2`) preferred, `SHT_DYNSYM` (`sh_type == 11`) as fallback; the
   string table comes from `sh_link`. Entries are `Elf64_Sym` (24 bytes); kept are `st_info & 0xf` in
   `{0 (NOTYPE), 1 (OBJECT), 2 (FUNC)}` with `st_value != 0` and a non-empty name.
3. Convert the runtime address to a *linked* virtual address and binary-search the (sorted) symbol array for
   the last `st_value <= vaddr`:

   | Case | Formula | When |
   |---|---|---|
   | Full maps (typical) | `vaddr = (ip − ModuleRange.Base) + LoadVaddr` | `Base` anchors the lowest `r--` PT_LOAD |
   | Exec-only maps | `vaddr = (ip − ModuleRange.Base) + ExecVaddr` | only executable mappings were kept, so `Base` anchors the exec PT_LOAD |

   A hit is accepted if `vaddr` lies inside an `ExecSegments` range; if the primary formula fails and
   `ExecVaddr != LoadVaddr`, the exec-anchored formula is tried, and finally the primary formula without the
   exec-segment predicate. Gap cap: `vaddr − symbol.st_value > 0x1000000` → no match (`MaxForwardDistance`).
   Nearest-preceding with a 16 MiB cap mirrors `dladdr` semantics; both ultra's reader and this one use the
   same constant (`src/Ultra.Core/ElfSymbolReader.cs`, `src/Ultra.Core/MachO/MachOSymbolReader.cs`).

Result shape: `Module = Path.GetFileName(path)`, `ClassName = ""`, `MethodName = <symbol>`, `MethodDesc = null`,
`LineNumber = -1`, `Kind = Native`, `Resolver = "elf"`. Names are taken verbatim: C symbol names from
`.dynsym` are usually unmangled-ish (`_Z…` mangled C++ is left as-is; DotSpark does not demangle in this
iteration; ultra carries `Ultra.Core/MachO/CppDemangler.cs` if demangling is added later).

### 4.3 Module events during a session

`NativeModuleMap.Refresh()` is called (a) at session start, (b) when the EventPipe rundown reports a module
load, (c) every `ModuleRefreshIntervalMs` (default 5000) while live. The refresh is a full re-read of
`/proc/{pid}/maps`; it is off the sampling hot path. `ElfSymbolResolver` re-parses a module file only once
per path: the copy-on-write dictionary `_cache` may hold an `ElfTable.Empty` entry for a file that failed to
parse, and that negative entry is never re-tried (documented behaviour; a deleted-then-restored module file
is therefore not picked up — acceptable, the managed table covers it).

### 4.4 Mach-O *(planned)*

Missing piece: `Symbolication/MachOSymbolResolver.cs`. Port of `src/Ultra.Core/MachO/MachOSymbolReader.cs`:

* fat binaries (`0xCAFEBABE`/`0xCAFEBABF`, big-endian): pick the slice for the running architecture
  (`CPU_TYPE_ARM64 0x0100000C`, `CPU_TYPE_X64 0x01000007`);
* `mach_header_64` (`0xFEEDFACF`), load commands from `+32`;
* `LC_SEGMENT_64` (`0x19`) named `__TEXT` → `vmaddr` at `cmd+24` is the load anchor (the Mach-O analogue of
  the ELF `PT_LOAD p_vaddr` base); `LC_SYMTAB` (`0x2`) → `symoff`/`nsyms`/`stroff`/`strsize`;
* `nlist_64` entries (16 bytes): keep `N_SECT` (`type & 0xE0 == 0`, `type & 0x0E == 0x0E`) with
  `n_value != 0`, strip one leading `_` unless the name starts `__Z`;
* `vaddr = ip − moduleBase + textVmaddr`, nearest preceding, 16 MiB cap; `Kind = Native`, `Resolver = "macho"`.
* Libraries served from the dyld shared cache have no file on disk and cannot be resolved: those frames stay
  native-unnamed unless the managed table covers them.

### 4.5 Windows

Out of scope for this iteration. There is no Windows equivalent of `/proc/maps` or perfmap in this design;
native frames resolve to `SymbolKind.Unknown`, and JIT names come from the profiler sidecar (§6.2).
DbgHelp/DIA integration would be a new resolver, not a change to the chain.

## 5. Providers

### 5.1 `PerfMapResolver`

File: `{DOTNET_PerfMapJitDumpPath | /tmp}/perf-{pid}.map`, write-once-append file created by the runtime
(`PerfMap::OpenFileForPid` formats `"%s/perf-%d.map"`, `src/coreclr/vm/perfmap.cpp`). The base path is the
`DOTNET_PerfMapJitDumpPath` directory override or the compile-time `TEMP_DIRECTORY_PATH`, which is the literal
`/tmp` (Android: `/data/local/tmp`) — **not** `$TMPDIR`.

Line format, written by `PerfMap::LogJITCompiledMethod`:

```
printf(FMT_CODE_ADDR " %zx %s\n", pCode, codeSize, name)   // FMT_CODE_ADDR = "%p"
→ 7f8a1c0000 1a4 [System.Private.CoreLib] System.String::Concat(System.String, System.String)
```

The name comes from `MethodDesc::GetFullMethodInfo` (`src/coreclr/vm/method.cpp`):

```
"[%s] %s::%s"   with  (assembly simple name, namespace-or-class, method name)  +  PrettyPrintSig
```

* `s_ShowOptimizationTiers` (`DOTNET_PerfMapShowOptimizationTiers`) appends a tier marker, e.g.
  `[OptimizedTier1OSR]`, `[QuickJitted]`, `[PreJit-cold]` — `PerfMapResolver.StripTierSuffix` removes a
  trailing bracket group whose content is alphanumeric/`-` only.
* `[Interpreter]` lines exist for Mono (`"%p %zx [Interpreter] %s"`); they parse as a "managed-shaped" name
  only if a `::` is present, otherwise the line resolves as `SymbolKind.Native` with the raw text.
* The first token is `%p` (no `0x` prefix); `TryParseHex` accepts both.
* R2R/precompiled methods are **not** logged to the perfmap, only to the jitdump path (`perfmap.cpp`,
  `PerfMap::LogPreCompiledMethod`); consequently `dotnet publish`-ed R2R bodies have no perfmap entry.

Parsing rules in `PerfMapResolver`:

| Rule | Value |
|---|---|
| Comment/blank lines | skipped (`line[0] == '#'`, empty after trim) |
| Malformed line | skipped silently (no `,`-tolerant parse; `ulong.TryParse(HexNumber)`) |
| `size == 0` or `start + size <= start` | skipped |
| Table | three parallel arrays `Starts`/`Ends`/`Symbols`, sorted by start, published atomically |
| Lookup | binary search for last `Starts[i] <= ip`; hit iff `ip < Ends[i]` (exact range, no tolerance) |
| Managed parse | last `::`; assembly tag is the last standalone `[…]` group in the head (a group preceded by
  whitespace/start and followed by a space — generic args attached to a type name never qualify);
  `methodDesc` is the parenthesised tail |
| Kind | `Jit` when the managed parse succeeds, otherwise `Native` with `Module = ""` and `MethodName = raw text` |
| Line | always `-1` |

Enablement:

| Situation | Mechanism |
|---|---|
| Target started by DotSpark | `DOTNET_PerfMapEnabled=1` (perfmap + jitdump) or `=3` (perfmap only) in the child env; `DotSparkOptions.EnablePerfMap` defaults to `true` |
| Already-running target, .NET 8+ | `DiagnosticsClient.EnablePerfMap(PerfMapType.PerfMap)` (`Microsoft.Diagnostics.NETCore.Client` 0.2.745401, `PerfMapType { None, All, JitDump, PerfMap }`); `DisablePerfMap()` on stop |
| Same process (self-profile) | set the env var before the runtime starts, or call the diagnostics command on self |

Refresh policy: the file is append-only, so `Refresh()` is guarded by a length check (`FileInfo.Length`); on
growth the whole file is re-read into a new table (cost O(lines), off the sampling path). `PerfMapResolver.Count`
exposes the table size for tests. Known caveat: `PerfMap::WriteLine` uses `fprintf` without an explicit flush
(`perfmap.cpp`), so the last few compiled methods can be missing from the file until libc flushes; DotSpark
therefore treats the perfmap as *eventually* complete and keeps the rundown/sidecar table ahead of it.

### 5.2 `ManagedMethodTable` feeders

`ManagedMethodTable` itself is just an address→name table with exact `[start,end)` ranges (copy-on-write
sorted `Entry[]`, `Add(start,end,module,className,methodName,methodDesc,lineNumber)`). Two feeders exist:

**(a) EventPipe/rundown feeder.** In-process: `ClrTraceEventParser` (`ClrTraceEventParser.ProviderName` =
`Microsoft-Windows-DotNETRuntime`) with the keywords ultra uses for the CLR channel
(`JITSymbols | Jit | JittedMethodILToNativeMap | Loader | Stack | Exception | GC | GCHeapAndTypeNames |
Interop | StartEnumeration`) at `EventLevel.Verbose`. Out-of-process: the same provider name/keywords via
`EventPipeSessionConfiguration(providers, circularBufferSizeMB, requestRundown, requestStackwalk)` with
`requestRundown: true` (the rundown is what makes the table complete for a process observed mid-flight).
Events consumed (TraceEvent API names, as used in `~/projects/ultra/src/Ultra.Core/Parser/UltraEventProcessor.cs`):

| Event | Payload used | Fed |
|---|---|---|
| `Clr.MethodLoadVerbose` / `MethodDCStartVerboseV2` / `ClrRundownTraceEventParser.MethodDCStartVerbose` | `MethodStartAddress`, `MethodSize`, `ModuleID`, `MethodID`, `MethodNamespace`, `MethodName`, `MethodSignature`, `MethodFlags` | `Add(start, start+size, module, @namespace, name, signature, -1)` |
| `Clr.MethodUnloadVerbose` / `MethodDCStopVerboseV2` | same | range retired (remove or leave; the table is rebuilt per session) |
| `Clr.MethodILToNativeMap` / `ClrRundownTraceEventParser.MethodILToNativeMapDCStop` | `MethodID`, `CountOfMapEntries`, `ILOffset(i)`, `NativeOffset(i)` | line attribution: native offset → IL offset → source line (requires a PDB, §6) |

Module id → module name comes from `LoaderModuleDCStart`/`LoaderModuleDCStop`
(`ModuleLoadUnloadTraceData.ModuleILPath`, `AssemblyID`, `ManagedPdbSignature`, `ManagedPdbBuildPath`).

**(b) Sidecar feeder.** The NativeAOT profiler publishes a method table (address ranges + names) that
DotSpark.Common reads out of the profiler's shared control block (the producer side is the host↔sidecar
contract in `design/02-profiler-sidecar.md`; this document fixes only the consumer's expectations):

| Expectation | Value |
|---|---|
| Range semantics | `[start, start+size)` in the *target's* address space, monotone non-overlapping after merge |
| Publication | a whole snapshot becomes visible with one release store; readers may observe either the old or the new snapshot, never a torn one |
| Fields | module (assembly short name), class/namespace, method name, signature, optional line number (`-1` when the IL→native map or PDB is unavailable) |
| Refresh | reader polls on the same cadence as the perfmap refresh; the table is never mutated in place |

The feeder maps each published entry onto `ManagedMethodTable.Add` with `Name = "managed:sidecar"`.

### 5.3 Line numbers

`line_number` is only produced where an IL→native map meets a PDB:

1. The profiler sidecar's `GetILToNativeMapping2` yields `(ILOffset, nativeOffset)` pairs; the IL offset maps
   to `(document, line)` through `ISymUnmanagedReader`/`ISymUnmanagedMethod`, or through a managed portable
   PDB reader when the sidecar only exports IL offsets.
2. The EventPipe path yields the same pairs from `MethodILToNativeMap`; the PDB is opened by DotSpark from
   `ModuleLoadUnloadTraceData.ManagedPdbBuildPath` (available in the trace) or side-by-side next to the
   module. The reader to imitate is `~/projects/Pillar.Demystifier/src/Pillar.Demystifier/Internal/
   PortablePdbReader.cs` (Portable PDB parsing, no reflection).
3. When neither is available the entry is written with `LineNumber = -1`, and `parent_line_number` on the
   parent node is written as `-1` (`SparkDataBuilders.ExportNode` hardcodes `ParentLineNumber = -1`).

Line numbers are per-method static data, never per-sample: the sampler resolves a frame to
`(method, nativeOffset)`, then uses the map to obtain the line for that offset. A method body with no map
entry uses `-1`.

## 6. Result → `Frame`

`DotSpark.Sampling.Frame` (`Sampling/SampleModel.cs`) is the aggregation key:

```csharp
readonly record struct Frame(string Module, string ClassName, string MethodName, string? MethodDesc,
                             int LineNumber, FrameCategory Category);
enum FrameCategory { Other = 0, Kernel = 1, Native = 2, Managed = 3, Gc = 4, Jit = 5, Clr = 6 }
```

The bridge is `Symbolication/SymbolicatedFrameFactory.cs` *(new)*: `static Frame Create(in SymbolResult r)`:

| `SymbolResult.Kind` | `FrameCategory` | Notes |
|---|---|---|
| `Managed` | `Managed` | module/class/method/desc/line copied verbatim |
| `Jit` | `Jit` | `LineNumber = -1`; `MethodDesc` from the perfmap's parenthesised tail when present |
| `Native` | `Native` | `ClassName` may be empty; `Module` is the ELF/Mach-O short file name |
| `Kernel`, `Unknown` | `Kernel` / `Other` | `MethodName` for `Unknown` is already `0x{ip:X16}` |

`Frame.Source` (used for `class_sources` and the sources view) is `Module` when non-empty, else the category
label `kernel|native|gc|jit|clr|unknown`. `SparkDataBuilders.ExportNode` writes `class_sources[className] = Frame.Source`
only for frames with a non-empty `ClassName`, so native frames never pollute the sources view.

## 7. Caching, refresh and lifecycle

| Object | Mutability | Publication | Readers |
|---|---|---|---|
| `PerfMapResolver._table` | replaced | `Volatile.Write` | `TryResolve` via `Volatile.Read` |
| `NativeModuleMap._ranges` | replaced | `Volatile.Write` | `TryFindModule` |
| `ElfSymbolResolver._cache` | copy-on-write `Dictionary<string,ElfTable>` | `Volatile.Write` | `TryGetTable` |
| `ManagedMethodTable._entries` | copy-on-write sorted `Entry[]` | `Volatile.Write` | `TryResolve` |
| `SymbolResolverChain._resolvers` | copy-on-write array | `Volatile.Write` | `Resolve` |

`ManagedMethodTable.Add` is O(n) per insert (full array copy + sort). The rundown/sidecar feeders therefore
either (a) batch — build a temporary list and publish once per rundown batch — or (b) accept the cost for
live `MethodLoad` events, which arrive at JIT rate, not sample rate. The table is rebuilt, not patched, at
session boundaries.

Lifecycle: `Collection/` creates the map, the tables and the chain when a session starts, refreshes the
perfmap/table/maps on its own timer and at export, and drops the whole chain when the session ends. Nothing
in `Symbolication/` owns a thread, a timer or a process handle.

## 8. Costs

| Operation | Cost | Frequency |
|---|---|---|
| `PerfMapResolver.TryResolve` | O(log n) comparisons, no allocation | per unknown address |
| `ManagedMethodTable.TryResolve` | O(log n) | per address on the sidecar/rundown path |
| `ElfSymbolResolver.TryResolve` | O(log n) after the first touch; first touch = read + parse of the module file (tens of µs to ms) | per native address in an unseen module |
| `PerfMapResolver.Refresh` | O(lines) parse + allocation of 3 arrays | on length change, at most once per refresh tick |
| `NativeModuleMap.Refresh` | `File.ReadLines(/proc/pid/maps)`, typically < 1 ms | at start, on module events, 1/5 s live |
| `ManagedMethodTable.Add` | O(n) copy + sort | per method load (JIT rate) |
| `SymbolResolverChain.Resolve` | sum of the above until first hit | per unresolved address, memoised by the caller |

Caller-side memoisation is required: the sampler keeps a per-thread-frame cache keyed by IP
(`Dictionary<nuint, Frame>` or an open-addressed table with a generation counter) so a repeated address costs
one dictionary probe, not a chain walk. The cache is invalidated when a refresh publishes a new table (a
monotonic `version` on `PerfMapResolver`/`ManagedMethodTable` is the invalidation key).

## 9. Failure modes

| Failure | Effect | Detection | Mitigation |
|---|---|---|---|
| `/tmp/perf-{pid}.map` absent (perfmap disabled, or R2R-only process) | perfmap step skipped | `Refresh()` sees no file → empty table | managed tables still cover JIT; native frames go to ELF |
| perfmap path different (`DOTNET_PerfMapJitDumpPath`) | perfmap step skipped | empty table | honour the env var when the target's env is readable (`DiagnosticsClient.GetProcessEnvironment()`); CLI `--perfmap-path` override |
| File split mid-write (partial last line) | last line dropped | parse failure on that line | line-at-a-time parse; next refresh picks it up |
| `/proc` not mounted (container) | `NativeModuleMap.Count == 0`, `ElfSymbolResolver` cannot locate modules | count == 0 | managed tables remain; unresolved → `Unknown` |
| Module file deleted/renamed after load | ELF parse fails, or reads the wrong bytes | `File.ReadAllBytes` throw → `null` table → cached empty | accepted: managed table covers JIT; native frames degrade to `Unknown` |
| ELF symbol gap > 16 MiB | no match | `MaxForwardDistance` | fall through to `Unknown` |
| Resolver throws (I/O, OOM) | that resolver skipped | `catch` in `SymbolResolverChain.Resolve` | remaining resolvers still run |
| Pointer into a JIT stub with no perfmap/table entry | `Unknown` | `Resolver == "unknown"` | acceptable; the flame graph still shows the address |
| NativeAOT target | no JIT, no perfmap, no managed table, no sidecar | all ranges empty | ELF names only; documented for the CLI (see `design/03-ipc-attach-executor.md`) |
| Kernels frames (perfmap-less native) | `Kernel` only when the sidecar/EventPipe supplies a kernel module marker | — | [unverified] no kernel resolver is implemented in this iteration |

## 10. Verification hooks

* `PerfMapResolver.Count`, `ElfSymbolResolver.CachedFiles`, `ManagedMethodTable.Count`, `NativeModuleMap.Count`
  exist for tests (`Symbolication/*.cs`).
* Unit fixtures: a synthetic perfmap body (including a tier suffix, a generic type with `[…]` arguments, a
  `[Interpreter]` line, a truncated line) parsed through `TryResolve`; a hand-built ELF64 fixture with two
  PT_LOADs (one `r--`, one `r-x`) to pin both anchor formulas; a `/proc/self/maps` line parser fixture.
* End-to-end: `design/11-verification.md` §"Symbolication" runs the benchmark process with perfmap enabled
  and asserts that ≥ 95 % of sampled managed frames (frames whose address lies in a perfmap range) have
  `Resolver != "unknown"` and that no `method_name` is empty.

## 11. Layout conventions

Mirrors `~/projects/Pillar.Demystifier/src/Pillar.Demystifier`: public types at the folder root, a folder per
concern once it owns more than a couple of types, `Internal/` for helpers that never appear in a public
signature, one type per file, `sealed` by default, no attributes/DI/logging.

```
src/DotSpark.Common/Symbolication/
  ISymbolResolver.cs          contract: SymbolKind, SymbolQuery, SymbolResult, ISymbolResolver   (exists, frozen)
  SymbolResolverChain.cs      ordered chain                                                        (exists)
  UnknownSymbolResolver.cs    terminator                                                           (exists)
  PerfMapResolver.cs          JIT perfmap                                                          (exists)
  ManagedMethodTable.cs       managed ranges (rundown + sidecar fed)                               (exists)
  NativeModuleMap.cs          /proc/{pid}/maps module extent index                                 (exists)
  ElfSymbolResolver.cs        ELF .symtab/.dynsym                                                  (exists)
  MachOSymbolResolver.cs      Mach-O LC_SYMTAB                                     (new, §4.4)
  SymbolicatedFrameFactory.cs SymbolResult → DotSpark.Sampling.Frame               (new, §6)
  Sidecar/
    MethodTableSnapshot.cs    immutable published snapshot + version                                (new)
    SidecarMethodTableReader.cs reads the profiler's table, drives ManagedMethodTable.Add             (new)
  Internal/
    Bytes.cs                  shared hex/`ulong` parsing for perfmap + maps lines                    (new)
    Elf/ElfImage.cs           PT_LOAD/section/string-table parsing split out of ElfSymbolResolver    (new)
    MachO/MachOImage.cs       fat-slice/LC_SEGMENT_64/LC_SYMTAB parsing                              (new)
    Pdb/PortablePdbReader.cs  IL offset → (document, line)                                           (new)
```

Rules:

* `ISymbolResolver.cs` stays in the root and keeps its exact shape — it is the seam referenced by
  `design/01-collection.md` and `design/03-ipc-attach-executor.md`.
* Nothing under `Internal/` may be referenced from a public signature (Pillar's rule); `ElfTable`,
  `MachOTable`, `MethodTableSnapshot` internals stay `internal`/private.
* A concern that grows a second public type gets its own folder (`Sidecar/` already does: the reader is public
  because the collector constructs it, the snapshot record is public because the reader returns it).
* Moving the landed root files into folders is optional churn; the binding rules are the folder choice for
  new code and the `Internal/` boundary.
* Namespaces follow the folders: `DotSpark.Symbolication` (project root namespace is `DotSpark`),
  `DotSpark.Symbolication.Sidecar`, `DotSpark.Symbolication.Internal.*`.
* No resolver owns a thread, timer, process handle or log sink; `TryResolve` allocates nothing on the hot
  path (a hit returns a `SymbolResult` with strings that are already materialised in the table).
