# Tick timeline (DotSpark extension)

Per-tick stacked breakdown of a game tick — *frame 16.66 ms = 5 ms physics + 0.1 ms mod X + 1 ms GC pause +
10.5 ms other* — as a timeseries with per-series filtering, plus a phase flow view. This is the one place
DotSpark drifts from spark's format, and the drift is designed so `spark.lucko.me` still renders our files.

## 0. Why the profiler must produce this

Sampling cannot answer this question correctly, and neither can a pure Harmony-style instrumentation plugin:

- **GC and EE suspension are process-wide, not components.** A full GC suspends the world; the sampler
  attributes the stall to whatever stack the interrupted thread happened to have. Charging it to a
  component is wrong, and it is wrong *differently* every occurrence.
- **Total GC work ≠ pause.** `GCStart`→`GCStop` includes concurrent phases while the mutator keeps running;
  only the suspend window stalls the app.
- **Phases have no stack.** `update_parallel_wait`, a lock wait, or a native join are not calls you can
  sample; they need a stopwatch or a runtime event.
- **Instrumentation alone has the mirror problem**: a hook cannot see a pause either, so a timeline built
  only from hooks reports the paused time as "inside whichever phase was running".

So the timeline is a **join of three measurement kinds**, and every series carries which kind it is
(`PhaseKindPb`). A stacked bar may only combine instrumented/band series; sampled shares are statistical and
are never summed with stopwatch values.

| Series | Kind | Source |
|---|---|---|
| `Update`, `Update/Network`, `Physics`, `Scripts`, … | `PHASE_INSTRUMENTED` | host stopwatch around the phase (Harmony prefix/finally on the patched runtime; the bench's own loop) |
| `gc_pause` | `PHASE_PROFILER_EVENT` | `GCSuspendEEStart`→`GCRestartEEStop` (EventPipe) **or** sidecar `suspend-started`→`resume-finished` with reason `gc`; unioned so the same pause counted by both sources is counted once |
| `ee_suspend` | `PHASE_PROFILER_EVENT` | sidecar `suspend-started` with a non-GC reason (`debugger`, `other`, `escalation`) |
| `parallel_wait` | `PHASE_PARALLEL_WAIT` | host stopwatch around the wait/join the ticking thread owns; deliberately **not** stacked with CPU-time series (a join's wall time is not work) |
| *(not exported as a series)* | `PHASE_UNACCOUNTED` | the wall remainder is exported per tick as `idle_ms`, and the instrumentation residual as `residual_ms`; neither is invented as a named series |

### Two windows, two partitions (measured, not assumed)

A tick has **two** windows and mixing them was a real bug caught by the tests:

| Window | Span | What lives in it |
|---|---|---|
| **body** | `[end − frame_ms, end]` | the measured tick body: instrumented phases plus the host's per-tick bands (`parallel_wait`) |
| **period** | `[end − (end − previous tick end), end]` | the wall slot the tick occupied: the body, any pause that fell outside the body, and idle time |

- **Timestamped pauses are attributed to the period**, not to the body. They usually land in the gap after the
  body finished: attributing them to the body window silently dropped most of them (observed: a run whose
  tailer reported thousands of suspend bands produced `gc_pause` = 0.000 ms; after the fix a pause lands in
  the tick whose period contains it).
- **Pauses are an overlay, not a body segment.** A blocking GC can suspend the tick thread mid-body, and the
  phase stopwatch keeps running, so that time is *already inside* `frame_ms` — charging it again to the body
  partition double counts and pushes the residual negative. Per tick the model therefore reports `gc_pause`
  (and `ee_suspend`) as the overlay for that period while the body partition stays phases + per-tick bands.
- `idle_ms = period − frame_ms − (pauses outside the body)`, so a viewer can stack
  **phases + per-tick bands + idle = period** with the pauses drawn over it, and it says "the slot was 50 ms,
  of which 0.6 ms of work, 1 ms of GC pause, the rest idle".
- `parallel_wait` is a per-tick band, not a phase: a parallel phase's CPU time exceeds its wall contribution,
  so folding it into the phase stack would make the stack not sum. It *is* part of the body, which is why only
  top-level phases plus per-tick bands count towards the instrumentation residual.

## 1. Residual validation (the honesty device)

```
residual_ms[tick] = frame_ms − Σ(top-level phases) − Σ(per-tick bands)      # instrumentation check
idle_ms[tick]     = period   − frame_ms − (Σ pauses outside the body)       # wall remainder
```

- Computed per tick, exported per tick, plus `worst_residual_ms`, `residual_tolerance_ms` and
  `residual_violation_ticks` (indices into the retained ticks).
- Tolerance defaults to `max(TimelineToleranceMs = 0.5 ms, 2 % of frame)`.
- Nested phases are inclusive, so only **top-level** phases count towards the sum; a child's time is inside
  its parent's, and the UI derives exclusive time by subtraction.
- Ticks with no instrumented phases produce a frame-time point but are never counted as violations
  (nothing was measured, so nothing is missing).

A violation is reported, never smoothed: `dotspark.timeline.violations` and `worstResidualMs` travel in
`extra_platform_metadata`, and the fork must surface them (a red band on the timeline, not a silent gap).

## 2. Carrier: who measures the phases

`IPhaseTimelineSource` (`src/DotSpark.Common/Game/IPhaseTimelineSource.cs`) is an optional capability of
`IGameAdapter` (`PhaseTimeline => null` by default, so the SE adapter and `NullGameAdapter` need no change):

```csharp
IReadOnlyList<PhaseDefinition> Phases { get; }      // Name, Parent, Kind, Order, ColorHex → Path = "Update/Physics"
event Action<TickPhaseSample>? TickPhases;          // once per completed tick
IReadOnlyDictionary<string, string> InstrumentationProvenance { get; }
```

The carrier is **in-process by construction**: the hooks (or stopwatches) live in the host, so an
out-of-process `dotspark-ipc attach` run cannot produce a timeline — it profiles another process and has no
phase source. In-process hosts are the SE plugin and the benchmark; the CLI's self-profile has no phase source
either, and the timeline is simply absent there (the payload then stays byte-identical to a spark payload).

Two implementations exist/are planned:

| Host | Carrier |
|---|---|
| `DotSpark.Bench` | stopwatches around its own simulated phases (the harness that proves the format end to end) |
| `DotSpark.Se` | Harmony prefix + **finally** exit hooks applied through the `harmony-rejit-prototype` runtime's managed ReJIT (`RequestPatch`); hook `Component.Update`-style methods, not the loop that calls them |

Why hooking the callee is enough for "measure each `component.Update()` in the loop": each invocation gets
its own span, and the per-thread nesting stack attributes it to the calling phase — no callsite rewriting.

Deliberately **not** implemented: instruction-range instrumentation inside a method (branches out of the
region, EH, `switch` — the untested part of the serializer) and per-callsite rewriting. If a region must be
measured, move it into a method and hook that.

### 2.1 Provenance the host must publish

`InstrumentationProvenance` is folded into `extra_platform_metadata` as `dotspark.instrument.<method>`, with
outcomes `measurable`, `unsupported: <reason>`, `skipped: <reason>` (validated up front, not discovered at
runtime). The request envelope is narrower than "any method": the ReJIT serializer rejects filter clauses,
`calli`, generic method calls, custom modifiers and multi-dim arrays with bounds; EnC is excluded; R2R images
built by an old crossgen need re-crossgenning. Silently unmeasured methods are the failure mode to design out.

### 2.2 Measurement perturbation that must be disclosed

- `MarkModulePatchable` lifts the inlining block for the whole module → record
  `dotspark.instrumentation.inlining = lifted`.
- A patched `ILVersion` restarts at Tier0 and re-learns PGO → the first seconds after a patch wave are
  unoptimized. Sequence: session load → mark patchable → patch → **wave settles** → start the ring, so the
  wave does not own the first window.
- Patching changes code ranges (see §5).

## 3. Wire format

Two schema sets in `src/DotSpark.Common/Proto/`, generated into one assembly:

| Set | Package / C# namespace | Rule |
|---|---|---|
| `Proto/compat/*.proto` (`compat_spark.proto`, …) | `dotspark.compat` / `DotSpark.Spark.Compat` | **frozen** copy of the upstream field set; never edited, never gains an extension |
| `Proto/ext/*.proto` | `dotspark.ext` / `DotSpark.Spark.Proto` | evolves; today it is the compat set **plus** `SamplerData.tick_timeline = 9` and `dotspark_timeline.proto` |

Extension messages (`Proto/ext/dotspark_timeline.proto`):

- `TickTimeline` — `start_timestamp_ms`, `tick_deltas_ms` (parallel), `frame_ms`, `residual_ms`,
  `series_names`, `series_kinds`, `series_parents`, `series_offsets` (length series+1, flat `values`),
  `residual_tolerance_ms`, `worst_residual_ms`, `residual_violation_ticks`, `flow`.
  Flat parallel arrays rather than nested messages: cheaper to build, walk and parse in a browser.
- `TickFlow` / `FlowNode` — the whole-capture distribution behind the timeline: `name`, `parent`, `kind`,
  `total_us`, `p50_us`, `p95_us`, `ticks`, `source`. This is the "flowchart of a game tick" the flow view
  renders; containment is the parent link, so no edges are needed.

Rules:

1. Extensions are **appended**: never renumber, never reuse, never insert.
2. `PlatformMetadata.spark_data_version` (field 7, the upstream viewer's version gate) stays `2`; DotSpark
   versioning uses `extra_platform_metadata`, so an upstream viewer cannot be tripped by our drift.
3. A payload with no timeline is byte-identical to a payload produced before this feature existed.
4. Capacity: `DotSparkOptions.TimelineTicks` (default 18 000 ticks ≈ five minutes at 20 TPS). The timeline is
   a *recent* view; long retention belongs in a metrics store, not in a shareable profile.

Enforced by `test/DotSpark.Tests/CompatSchemaTests.cs`:

| Test | Assertion |
|---|---|
| `SharedMessagesKeepIdenticalFieldNumbers` | every `*FieldNumber` constant of every compat message (incl. nested, ≥60 fields) equals its extended counterpart |
| `ExtendedSchemaOnlyAppendsFields` | `ext.SamplerData.tick_timeline == 9`, compat has no such field, shared numbers unchanged |
| `UpstreamParserProjectionIsIdenticalWithAndWithoutTheTimeline` | the upstream-visible bytes are a **prefix** of the extended payload, and the known projection of the timeline-bearing payload re-serialises byte-identically to the timeline-free one (the upstream parser preserves the unknown field, so the projection drops it explicitly) |

## 4. Collection path

| Piece | Where |
|---|---|
| band ingestion (EventPipe) | `EventPipeCollector.OnGcSuspendEeStart/OnGcRestartEeStop` → `TickTimelineModel.AddBand("gc_pause")` |
| band ingestion (sidecar) | `SidecarLogTailer` tails the profiler log during the run (`suspend-started`/`resume-finished`), so bands land while ticks are still being added; a tailer, not a post-mortem read, because a band added after its tick would be invisible. Verified in the sidecar slice: 37 real pauses over a forced-collection workload, reason `gc`, bands 11–224 ms tracking the blocking collections |
| band ingestion (EventPipe) | `GCSuspendEEStart`→`GCRestartEEStop`, the mutator-stopped window; this is what makes the timeline work with **no profiler attached** (measured: 152 GC records, 1 pause band on a bench run — gen0 collections do not suspend the EE, which is the correct signal) |
| tick ingestion | `DotSparkSession` subscribes `IPhaseTimelineSource.TickPhases` → `AddTick` |
| residual bookkeeping | `TickTimelineModel` |
| export | `SparkDataBuilders.BuildSampler(..., TickTimeline?)` sets field 9 for `SaveSampler`, `TakeSnapshot` and the live payload alike |

Sampling is untouched: the sampler keeps producing real stacks, and the timeline adds a parallel channel. No
synthetic phase frames are injected into the stack tree — mixing measurement kinds inside one tree is exactly
the misattribution this design avoids.

## 5. Interaction with the sampler (rejit)

Instrumentation creates **multiple native code versions per method** and keeps pre-patch bodies alive for
frames still executing them. Requirements for the symbolication path:

- ranges stay **address-keyed**; never replace a method's ranges by `FunctionID`;
- old ranges are retained until they fall out of the ring;
- rejitted ranges arrive as additional `MethodLoadVerbose` events (`ReJITID`);
- regression test: a frame from a pre-patch body and a frame from a post-patch body resolve to the **same**
  method name, otherwise the flame graph silently splits one method in two and disagrees with the timeline.

## 6. Viewer fork (spec, implemented in `~/projects/dotspark-viewer`)

Fork `spark-viewer` (GPLv3 — keep it a separate repository/artifact from the BSD `DotSpark.Common`, and state
the licence in the fork's README).

Views:

1. **Tick timeline** — stacked bars from `tick_deltas_ms`/`frame_ms`/`series_*`, with a per-series tree
   (parent links) and toggles for stack/overlay; a filter menu per series; the residual drawn as a hatched
   band when above tolerance, with `worst_residual_ms` in the header. Frames from code, TPS/MSPT from the
   existing metrics widgets, aligned on the same time axis.
2. **Tick flow** — `TickFlow` nodes as a tree/Sankey-ish distribution with total/p50/p95 per phase, coloured by
   `series_kinds`; clicking a node sets the committed range and filters the flame graph, which is the
   drill-down from "physics is 5 ms on average" to "these frames inside physics".
3. Existing views unchanged; the timeline is additive.

Compatibility policy for the fork:

- feature-detect: no `tick_timeline` field → behave exactly like upstream (that is also how third-party
  `.sparkprofile`s keep working);
- keep upstream files untouched wherever possible and confine changes to new directories
  (`src/viewer/dotspark/{timeline,flow}`) plus a short list of integration points (payload parse, view
  registry, timeline controls). **That list is the per-release merge cost** and must be documented in the fork;
- the proto in the fork is generated from `DotSpark.Common/Proto` (both sets) so the compat tests stay
  meaningful for the viewer too.

## 7. Verification status

| Level | Status |
|---|---|
| schema contract (field-number parity, append-only, byte-identical upstream projection) | unit-tested (`CompatSchemaTests`) |
| timeline semantics (band intersection, union dedupe, residual/violation, nesting, padding, retention, flow percentiles) | unit-tested (`TimelineModelTests`, 8 tests) |
| end-to-end producer (bench phases + GC bands → artifact with `tick_timeline`) | `DotSpark.Bench`, asserted in-process and by decoding the artifact: 300 ticks × 8 series = 2400 values, `worst|residual| = 0.0000`, 0 violations, `gc_pause` non-zero on the tick whose period contained the pause, `idle` ≈ the sum of the tick gaps (14.8 s of a 15 s run) |
| SE instrumentation (Harmony prefix/finally on the patched runtime) | requires `harmony-rejit-prototype` on the runtime the game runs; not exercised here |
| viewer fork (`~/projects/dotspark-viewer`, branch `dotspark`) | **built and driven in a real browser** against a real bench artifact: header stats 300 ticks / body 154.50 ms / pause 5.00 ms / idle 14794.05 ms / residual 0.00 ms (tolerance 0.50) with 0 violations — every number cross-checked against the `protoc` decode of the same payload, which matches to 0.01 ms; the timeline renders 300 bars with 300 hover targets, 8 legend series and a working `stacked`/`lines` toggle (8 polylines); clicking the tick with the largest period (tick 24, 59.00 ms) surfaced the bench's stall (`Frame/Update/Scripts` 7.16 ms of a 9.60 ms body) and narrowed the sampler's time selection to 1 time window via the shared `useTimeSelector`; the flow view renders the same capture as a 7-node tree with per-node total/p50/p95/share whose numbers match the payload |
| upstream compatibility | the **pristine upstream build** (branch `master` at 05d68bd, same pinned toolchain) renders the same payload with 12 widgets, no timeline/flow buttons and no console errors — the feature-detect and the "unknown field 9 is skipped" claim are now measured on the real client, not inferred (`@protobuf-ts/runtime` 2.9.4 defaults `readUnknownField: true`, and the generated reader's `UnknownFieldHandler.onRead` is a no-op) |
| payload defects found by that run | the first fork run (and the pristine build) crashed on our payload: `system_statistics.disk` was absent (`DiskWidget` dereferences it unconditionally) and `platform_statistics.mspt` was emitted without `last5M` (`MsptWidget` reads `mspt.last5M!.min`). Fixed in `SparkMetadataBuilders` (real disk probe, mspt/tps only when real) and pinned by `SamplerExportSatisfiesTheWidgetInputContract` — see design/05 "Viewer widget input contract" |

Deliberately out of scope: instruction-range instrumentation, callsite rewriting, long-retention storage of
the timeline, and any timeline series derived from samples (statistical shares never join the stack).
