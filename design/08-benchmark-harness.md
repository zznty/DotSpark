# 08 — Benchmark harness (`DotSpark.Bench`)

A synthetic game-like process that exercises every collection channel and produces artifacts whose contents
are predictable enough to assert on. It is the only end-to-end target in the repo; `test/DotSpark.Tests`
asserts *contracts*, the bench asserts *the pipeline actually ran*.

Existing shape: `src/DotSpark.Bench/DotSpark.Bench.csproj` — `OutputType=Exe`, `net10.0`,
`AssemblyName=DotSpark.Bench`, project references `DotSpark.Common` and `DotSpark.Profiler.Abstractions`.
No other project references, no packages.

## 1. Modes

| Mode | Invocation | Collector | Purpose |
|---|---|---|---|
| Target-only (default) | `dotnet run --project src/DotSpark.Bench -c Release -- --ticks 100000` | an external `dotspark collect --pid <bench>` (doc 03) | exercises the real attach/executor path, including out-of-process EventPipe, `EnablePerfMap`, optional `AttachProfiler` |
| Self-profile | `dotnet run --project src/DotSpark.Bench -c Release -- --ticks 1200 --collect --out artifacts` | in-process collectors from `DotSpark.Common` (doc 01) | CI-friendly: no second process, no ptrace, no root; writes `.sparkprofile`/`.sparkhealth` itself |
| Background ring | `dotnet run --project src/DotSpark.Bench -c Release -- --ticks 400 --background --retain 60 --snapshot-every 5 --out artifacts/bench-bg` | in-process collectors, ring-retained (doc 01) | spark-style rolling profiler: a bounded ring of 60 s windows, snapshots exported *while* collection continues (§10) |

The loop is bounded by `--ticks`/`--duration` (a bare run without either stops after 30 s), so the process
exits at the last tick: to give an external collector time to attach, pass a long bound (`--ticks 100000`,
as in §6) so the loop is still running when it connects. A post-loop `--hold`/`--hold-seconds` hold is design
intent not yet built — see the candidates in §5.

Self-profile wiring: the bench passes its `BenchModule` and a `DotSparkOptions` (`EnablePerfMap`,
`EnableRuntimeCounters`, `EnableProfilerSidecar`, grouping, `OnlyTicksOverMs`) to `DotSparkSession`, which
starts the in-process channels defined in doc 01 (an `EventListener` over `RuntimeEventSource` for counters,
`GC.GetGCMemoryInfo()` polling, the sampling thread) and turns on `/tmp/perf-{pid}.map` for the current
process (the runtime's on-demand path, .NET 8+). Artifacts are written by `DotSparkSession.SaveSampler` and
`SaveHealth` (doc 07). Target-only mode starts none of that: the loop simply runs while an external
`dotspark collect` attaches.

## 2. Tick loop

Defaults: `--tps 20` → `TargetTickMs = 50` (`TickBudgetTicks = Stopwatch.Frequency / 20`). A single
`Thread` (not the thread pool) owns the loop so tick timing is not perturbed by pool work.

```
var budget = Stopwatch.Frequency / tps;          // 50 ms in Stopwatch ticks
long start = Stopwatch.GetTimestamp(), next = start;
long tick = 0;
while (tick < maxTicks)                       // or until --duration elapses
{
    long tickStart = Stopwatch.GetTimestamp();
    RunWorkload(tick);                        // §3
    long tickEnd = Stopwatch.GetTimestamp();

    tick++;
    adapter.PublishTick(new TickRecord(tick, (tickEnd - tickStart) * 1000.0 / Stopwatch.Frequency,
                                       DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
    if (--ticksUntilStall == 0)                // §3.3
        Stall();

    next += budget;
    long now = Stopwatch.GetTimestamp();
    if (now < next - SpinThresholdTicks/* ≈ 2 ms */) Thread.Sleep(/* down to the spin threshold */);
    while (Stopwatch.GetTimestamp() < next) { }
    if (now > next + budget) next = now + budget;   // skip, never catch up in a burst (20 tps stays 20 tps)
}
```

| Behaviour | Rule |
|---|---|
| Tick budget | `Thread.Sleep` for the bulk of the wait, busy-spin (`Stopwatch` poll) for the last ~2 ms so the tick boundary is not up to a scheduler quantum late |
| Overrun | when a tick exceeds the budget (`--stall-every`), the loop *does not* re-run skipped ticks; `CurrentTick` advances by exactly one per iteration, so `ticks` in `WindowStatistics` is the real number of executed ticks and the deficit shows up in `tps`/`mspt` |
| Clock | `Stopwatch.GetTimestamp()` for durations, `DateTimeOffset.UtcNow` only for `TickRecord.EndUnixMs` and window attribution |
| Reporting | `IGameAdapter.TickCompleted` fires once per iteration with `TickRecord(tick, durationMs, endUnixMs)`; `CurrentTick` and `LastTickDurationMs` are updated *before* the event so a subscriber reading the adapter from another thread never sees a stale value |
| `--tps` clamp | 0..200; `--tps 0` = free-running (no wait, useful only with `--ticks` small) |

## 3. Workload

### 3.1 Entity and world simulation

`SimEntity` structs in a pre-sized array (`--entities`, default 4000): per-tick integration
(`Position += Velocity * dt`, bounce at the 256-unit world bounds, health decay) runs through
`IntegrateRange`, which recurses until a slice is ≤ 64 entities. A spatial hash — `Dictionary<long,int>` of
21-bit cell keys at 0.25-unit resolution plus an `int[]` bucket chain — is cleared and rebuilt every tick;
a collision pass then walks each bucket chain and bumps the velocity of pairs closer than one unit.

Per-tick allocations, all deliberate:

| Allocation | When |
|---|---|
| `TickReport` (5-field class) | every tick |
| cell-bucket dictionary + bucket-chain rebuild | every tick |
| `List<int>` of dirty (colliding) indices, cleared and refilled | every tick |
| status string via `$"tick … entities=… collisions=… sink=…"` | every 16 ticks |
| `Dictionary<int,int>` entity-index rebuild | every 100 ticks |
| `byte[64 KiB]` × `--gc-pressure` | every tick (§3.4) |
| `byte[4 MiB]` LOH buffer | every 100 ticks |
| thread-pool burst | every 25 ticks (§3.2) |

There is no LINQ in the loop.

### 3.2 Thread-pool job bursts

Every 25 ticks the tick thread runs a thread-pool burst: `Jobs.StartBurst(max(4, 2 * Environment.ProcessorCount), 400)`
starts that many `Task.Run` jobs, each doing 400 iterations of a 128-byte allocation and an index read, and
`Jobs.BurstWaitAll(tasks)` joins them with a blocking `Task.WaitAll` — deliberately *not* awaited asynchronously,
so the burst shows up inside the tick duration when the pool is cold (that is the point: it produces
`ThreadPool`/worker threads for the thread-grouper). The start/join split exists so the tick thread can measure
the join gap itself: that gap is the timeline's `parallel_wait` band (§3.5), and folding it into `Burst` would
have hidden it. Two `TaskCreationOptions.LongRunning` workers (`Jobs.StartWorkers(…, 2)`) run recursive
world-maintenance passes for the whole run, sleeping 2–8 ms between rounds, so pool threads stay in the profile.
`--burst-size`/`--burst-every` are candidates (§5).

### 3.3 The 300 ms stall

`--stall-every 500 --stall-ms 300` (defaults): the loop burns `--stall-ms` of CPU **inside a tick** through a
deep recursive `DeepChain` (20 levels × 2048 iterations per round — no sleeps, no allocation), so the stalled
tick's `DurationMs` is ≥ 300 ms and the profiler sees a distinct hot subtree.

The stall runs inside the `Frame/Update/Scripts` phase (§3.5) and before the tick's `TickRecord` is published,
so the stalled tick's `DurationMs` is ≥ 300 ms and the timeline attributes that time to a phase instead of
leaving it unaccounted in a band — which is what the `--only-ticks-over 200` aggregation path is verified
against (`DotSparkOptions.OnlyTicksOverMs`). A second, sleep-only stall kind (`--stall-kind sleep`) is a
candidate (§5).

### 3.4 GC pressure

`--gc-pressure <MB>` (default `2`) is a per-tick churn budget: `MB` × 64 KiB `byte[]` allocations are dropped
each tick, plus one 4 MiB (LOH) buffer every 100 ticks; `0` disables the extra churn. It drives gen-0 churn
and `alloc-rate`; gen-2 and `time-in-gc` move only through the LOH buffer and natural promotion. A named
`off|low|medium|high` profile with an induced `GC.Collect(2, Forced, blocking)` is a candidate (§5).

### 3.5 Tick phase timeline (`IPhaseTimelineSource`)

`BenchModule.PhaseTimeline` returns the bench's `TickPhaseTimeline` (`src/DotSpark.Bench/TickPhaseTimeline.cs`),
so the bench is the reference producer of the tick timeline the SE adapter fills in later (doc 09). One
`TickPhaseSample` is raised per completed tick, after the tick ends, carrying the same tick number and end-ms as
the `TickRecord` on `TickCompleted`: both come out of one `BenchModule.PublishTick` call, which refuses a sample
whose tick/end/frame disagree with the record.

The phase tree (`Parent` is the parent's `Path`; `Order` is the declaration index):

| Phase | Parent | Kind | Measured by |
|---|---|---|---|
| `Frame` | — | `Instrumented` | `Stopwatch` around the tick body |
| `Frame/Update` | `Frame` | `Instrumented` | `Stopwatch` around the whole world update |
| `Frame/Update/Physics` | `Frame/Update` | `Instrumented` | `Stopwatch` around `IntegrateRange` + spatial hash + `ResolveCollisions` |
| `Frame/Update/Scripts` | `Frame/Update` | `Instrumented` | `Stopwatch` around per-tick bookkeeping, the §3.3 stall and `ApplyGcPressure` |
| `Frame/Update/Network` | `Frame/Update` | `Instrumented` | `Stopwatch` around the §3.2 burst (dispatch → last join return) |

Bands: `parallel_wait` — the tick thread's join gap around the §3.2 `Task.WaitAll`.

Semantics, in the order they matter for the host's residual check:

- Every phase value is **wall-clock on the ticking thread** (`Stopwatch.GetTimestamp()`), and nesting is
  **inclusive**: `Physics` + `Scripts` + `Network` ⊆ `Update` ⊆ `Frame`. A child's ms is inside its parent's.
- `parallel_wait` is a **band, never a phase**: the thread is blocked in a join, which is a gap in the tick's
  work rather than work. It is carved out of every phase that contains it (`Frame`, `Frame/Update`,
  `Frame/Update/Network`), so a tick satisfies `FrameMs == sum(top-level phases) + sum(bands)` exactly — the
  residual is 0 up to double rounding, and `Frame` is the only top-level phase.
- GC and EE-suspension bands are **not** produced here: the bench cannot measure a process-wide pause, so those
  come from the host's GC events. A pause that suspends the ticking thread inflates `FrameMs` *and* the phase
  containing it by the same amount, so the host's residual goes negative by that pause — that is what the
  tolerance and the per-tick violation list are for, and the bench never duplicates those bands.
- `InstrumentationProvenance` carries one entry per phase path, each `instrumented: <where the stopwatch runs>`;
  the timeline report prints it as its provenance column.

The timeline is produced in **every** mode — target-only, `--collect` and `--background` — because the tick loop,
not the session, does the measuring; nothing about the ring or snapshots changes. `TickTimelineCheck` subscribes
for the whole run and throws **on the ticking thread** (process exit non-zero) when an invariant breaks, so a
broken timeline cannot be published quietly:

| Check | Failure |
|---|---|
| one sample per tick, tick numbers consecutive | out-of-order/duplicate/missing sample |
| every declared phase present exactly once, no undeclared path | declaration and sample disagree |
| no negative phase or band | negative time |
| child ≤ parent (+ 0.05 ms rounding) | nesting violated |
| `abs(FrameMs - sum(top-level) - sum(bands)) <= 15 % of FrameMs` | residual outside the published tolerance |
| on a stall tick: a non-root phase ≥ 85 % of `--stall-ms` and bands ≤ 15 % of it | the stall leaked into a band or into no phase of the tick's work |

After the loop it prints the per-phase totals with their share of the summed frame time, the worst residual, the
violation count and the number of stall ticks checked:

```
tick timeline: 200 samples of 5 declared phases, worst residual 0.0000 ms, residual violations 0, stall ticks checked 0
phase                         total ms    share  provenance
Frame                            120.5   97.7 %  instrumented: Server.Run stopwatch around the tick body (parallel_wait carved out)
  Frame/Update                   119.8   97.1 %  instrumented: Server.Workload stopwatch around the world update
    Frame/Update/Physics          72.1   58.4 %  instrumented: Server.Workload stopwatch around integrate + spatial hash + collisions
    Frame/Update/Scripts          46.0   37.3 %  instrumented: Server.Workload stopwatch around report/GC-pressure/stall work
    Frame/Update/Network           1.7    1.4 %  instrumented: Server.Workload stopwatch around the thread-pool burst (parallel_wait carved out)
parallel_wait                      2.9    2.3 %  band: host-independent tick-thread gap
```

## 4. `IGameAdapter` (`BenchModule.cs`)

Implements `DotSpark.Game.IGameAdapter` (`src/DotSpark.Common/Game/IGameAdapter.cs`) exactly; the bench is
the reference implementation every other adapter is compared against.

| Member | Value in the bench |
|---|---|
| `Name` | `"DotSpark.Bench"` (fixed; `--name` is a candidate, §5) |
| `Version` | `AssemblyInformationalVersionAttribute` of `DotSpark.Bench`, falling back to `AssemblyVersion` |
| `PlatformType` | `PlatformType.Application` (never `Server`/`Client`: there is no proxy/client split) |
| `KnownSources` | exactly one `SourceEntry("DotSpark.Bench", version, null, "synthetic game benchmark", Builtin: true)` (`--source` is a candidate, §5) |
| `CurrentTick` | `Interlocked.Read(ref _tick)` |
| `LastTickDurationMs` | `BitConverter.Int64BitsToDouble(Interlocked.Read(ref _lastDurationBits))` (published with `Interlocked.Exchange` on the bit pattern) |
| `TickCompleted` | `event Action<TickRecord>?`; raised on the tick thread, `null`-checked; a slow subscriber therefore slows the loop (documented, intentional: the collector must not do work on this thread — it enqueues) |
| `PollWorldInfo()` | `WorldInfo` snapshot published by the tick thread **every tick**: `Players` = simulated connected players, `Entities` = entity count, `TileEntities` = `entities / 8`, `Chunks` = `entities / 64 + 1`. Returns the last published snapshot (never blocks, never allocates) |
| `PlayerCount` | current simulated player count (same snapshot) |
| `ServerConfigurations` | the fixed bench config: `level-name`, `view-distance`, `simulation-distance`, `max-players`, `tick-rate` (`--config` is a candidate, §5) |
| `ExtraMetadata` | `scenario`, `ticks`, `durationSeconds`, `tps`, `entities`, `stallEvery`, `stallMs`, `gcPressureMb`, `assembly` |
| `PhaseTimeline` | the bench's own `TickPhaseTimeline` (§3.5): always present, one sample per tick with the same tick/end-ms as `TickCompleted` |
| `Dispose()` | stops the loop thread and joins the two pool workers with a 1 s timeout |

`Players` is `1 + (int)(3 + 3 * sin(tick / 60.0))`, i.e. it already varies per tick so
`WorldInfoMetricSeries` and `WindowStatistics.players` are non-constant — a constant series cannot catch an
off-by-one in window attribution. A configurable `--players 12 --players-curve step|sine|ramp` is a candidate
(§5).

## 5. CLI

The table is exactly the argument switch in `Program.cs` — every flag below parses and nothing parses that is
not below (the only other accepted arguments are `--help`/`-h`, handled before the switch: they print usage
and return `0`). A flag's default applies when it is absent.

| Flag | Default | Meaning |
|---|---|---|
| `--ticks N` | — | number of ticks to execute |
| `--duration S` | — | wall-clock bound in seconds; `--ticks`/`--duration`, whichever hits first, stops the loop; **with neither the loop stops after 30 s** |
| `--tps N` | `20` | target ticks per second, `0..200` (0 = free-run) |
| `--entities N` | `4000` | simulated entity count, `>= 0` |
| `--stall-every T` | `500` | inject the §3.3 stall every T ticks (0 disables), `>= 0` |
| `--stall-ms M` | `300` | stall length in ms (CPU burn, §3.3), `>= 0` |
| `--gc-pressure <MB>` | `2` | per-tick churn budget in MiB, `>= 0` (§3.4) |
| `--out DIR` | `artifacts` | artifact output directory; ring snapshots go to `<out>/snapshots` |
| `--collect` | off | start an in-process session and write `.sparkprofile` (+ `.sparkhealth`) |
| `--live` | off | also open the live viewer socket (doc 06); implies a session |
| `--grouping by-pool\|by-name\|as-one` | `by-pool` | `DotSparkOptions.Grouping` |
| `--only-ticks-over MS` | `-1` (off) | keep only ticks longer than MS — `DotSparkOptions.OnlyTicksOverMs` |
| `--profile-out FILE` | — | explicit final `SamplerData` path; honored by `--collect` and by a `--background`-only session |
| `--background` | off | start the session in ring mode (`DotSparkOptions.Background = true`): collection runs with no deadline and `--collect` is not required |
| `--retain <windows>` | `60` | ring size in 60 s windows (`DotSparkOptions.BackgroundWindows`), minimum 2; 60 = one hour of history |
| `--snapshot-every <s>` | off | export a snapshot every S seconds *while the tick loop runs*, plus one after it ends; each prints the path plus `windows/nodes/samples`; needs `--background`, `--collect` or `--live` |

### Candidates (designed, not implemented)

Design intent that does not parse today — using one of these exits `2`. Each line says what the flag
*would* do; the ones the workload sections rely on are called out there.

| Flag | Intent |
|---|---|
| `--seed N` | `Random` seed for entity placement (today hard-coded `12345`) |
| `--players N` / `--players-curve step\|sine\|ramp` | scripted player-count curve (today a fixed sine, §4) |
| `--alloc-mb-per-tick X` | extra per-tick `byte[]` churn on top of `--gc-pressure` |
| `--burst-size N` / `--burst-every T` | tune the thread-pool burst (today `max(4, 2·ProcessorCount)` jobs every 25 ticks, §3.2) |
| `--stall-kind alloc\|sleep` | a sleep-only stall instead of the CPU-burn stall (§3.3) |
| `--gc-pressure off\|low\|medium\|high` (named profiles) | the numeric MiB form parses today; named profiles with LOH churn and an induced full GC do not (§3.4) |
| `--self-profile` | alias for `--collect` (the name doc 11 uses) |
| `--hold` / `--hold-seconds S` | stay alive after the loop so an external collector can attach (§1) |
| `--name S` | artifact base name (today `SaveSampler`/`SaveHealth` use timestamped names in `--out`) |
| `--interval-us N` | sampling-interval override (today fixed at 4000 µs) |
| `--heap` | also emit `.sparkheap` (needs the doc 07 heap-consent path; today only `.sparkprofile`/`.sparkhealth`) |
| `--config k=v` (repeatable) | override the bench's server configurations (§4) |
| `--source n=v` (repeatable) | extra `SourceEntry`s (§4) |
| `--json` | machine-readable stdout summary in the `run.json` shape (§7) |

Exit codes: `0` success; `2` bad arguments/usage (`ArgumentException` from the parser — `--help`/`-h` print
usage and return `0`); anything else (artifact write failure, unhandled workload exception) surfaces as an
unhandled exception, i.e. non-zero but not a fixed code.

## 6. Scenario matrix

| Scenario | Flags | Exercises |
|---|---|---|
| `steady` | `--ticks 1200` | steady-state tps/mspt, entity churn, window boundaries |
| `stall` | `--ticks 1200 --stall-every 500 --stall-ms 300` | tick outliers, `--only-ticks-over`, `mspt_max` in window stats |
| `gc-heavy` | `--ticks 1200 --gc-pressure 64` | GC counters, `GCMemoryInfo` polling, allocation charts |
| `long` | `--ticks 7200 --tps 20` | two windows, multi-window `times[]` arrays, refine-graph support (`timeWindows.length > 1`) |
| `ring` | `--ticks 400 --background --retain 60 --snapshot-every 5 --out artifacts/bench-bg` | ring retention without rotation, snapshots exported while collection continues (sample count must keep growing) |
| `ring-rotation` | `--background --retain 2 --snapshot-every 45 --duration 200 --out artifacts/bench-bg` | window eviction: retained windows never exceed the cap, node count plateaus/drops instead of growing (§10) |
| `slow-tps` | `--ticks 600 --tps 5 --gc-pressure 64` | windows where ticks ≪ duration, tps < 20 rendering |
| `timeline` | `--ticks 400 --collect --gc-pressure 8 --profile-out artifacts/bench-timeline/last.sparkprofile` | tick timeline in collect mode (§3.5, T1–T6); `--stall-every 25` adds the stall attribution rows |
| `attach` | `--ticks 100000` | external attach path (doc 03): the loop outlives the collector's `collect --duration` |

There is no CI workflow in the repo yet; `steady`, `stall`, `gc-heavy` and `long` are the CI-shaped
scenarios and the rest are manual/diagnostic. The scenarios that need candidate flags — `alloc-churn`
(`--alloc-mb-per-tick`), `burst` (`--burst-size`/`--burst-every`), `heap` (`--heap`) and the post-loop hold
in `attach` (`--hold`) — cannot run until those flags land (§5).

## 7. Artifacts

A self-profile (`--collect`) writes into `--out`; a `--background` run writes snapshots and, when
`--profile-out` is set, one final profile:

| File | Content | Producer |
|---|---|---|
| `<out>/dotspark-<timestamp>.sparkprofile`, or `--profile-out` | `SamplerData` | `DotSparkSession.SaveSampler` |
| `<out>/dotspark-<timestamp>.sparkhealth` | `HealthData` | `DotSparkSession.SaveHealth` |
| `<out>/snapshots/snapshot-NNN.sparkprofile` | retained `SamplerData` snapshot, collection uninterrupted (§10) | `DotSparkSession.TakeSnapshot` |
| `<out>/dotspark-sidecar-<pid>.log` | profiler sidecar attach log | `Collection/SidecarAttach` |

`.sparkheap` (`--heap`), `run.json` and `--json` are candidates (§5): no `.sparkheap` is written today and no
run manifest is emitted.

The manifest below is the **intended** `run.json` shape (schema v1, times unix ms), kept for the day `--json`
lands; it is not produced by the current bench:

```json
{
  "schema": 1,
  "name": "bench-4711",
  "pid": 4711,
  "startedAt": 1760000000000,
  "endedAt": 1760000060000,
  "scenario": "stall",
  "seed": 1,
  "tps": 20,
  "ticksRequested": 1200,
  "ticksExecuted": 1200,
  "stallEvery": 500, "stallMs": 300, "stallKind": "alloc",
  "gcPressure": "medium",
  "entities": 2000, "players": 12, "allocBytesPerTick": 0,
  "windows": [28333329, 28333330],
  "stalledTicks": [500, 1000],
  "expected": {
    "minWindowTicks": 1180,
    "perfmapLines": ">0",
    "managedFrameRatio": 0.95,
    "stalledTickMinDurationMs": 300,
    "artifacts": ["bench-4711.sparkprofile", "bench-4711.sparkhealth"]
  }
}
```

The manifest's purpose, when it lands, is what doc 11 §8 assumes: the verification harness (doc 11) asserts
against *recorded* facts rather than hard-coded numbers — the tick counts, the window ids the run actually
produced and the stalled tick indices — and those are written by the same process that produced the profile.

## 8. Acceptance criteria (what makes a run meaningful)

A run counts as verified end to end only when **all** of the following hold; doc 11 owns the assertions and
the commands, this is the contract they assert against. A1/A5/A6 cite the run manifest and A7/A8 the
`--heap` artifact — neither is emitted yet (§5 candidates), so until those flags land their evidence is the
profile itself (window statistics, `metrics`) or the criterion is explicitly skipped, never silently passed:

| # | Criterion | Evidence |
|---|---|---|
| A1 | Every requested tick executed and `run.json.ticksExecuted == ticksRequested` | `run.json` |
| A2 | The sampler profile contains ≥ 1 thread node and > 0 samples (sum of every `ThreadNode.times`) | parsed `SamplerData` |
| A3 | At least one managed frame resolves through the perfmap/managed table: `resolver != "unknown"` for ≥ 95 % of frames whose IP is inside a perfmap range | doc 11 §Symbolication |
| A4 | Windows: `time_windows` non-empty and, for every id, `time_window_statistics[id]` exists (`ticks`, `duration > 0`, `start_time < end_time`) | parsed `SamplerData` |
| A5 | Tick channel: `Σ window.ticks` is within `ticksRequested ± (tps)` (window edges) | `run.json` + profile |
| A6 | Stall detection: for each `t` in `run.json.stalledTicks`, a tick duration ≥ 300 ms was recorded, and `metrics.tick_duration` (when present) has `max ≥ 300` | manifest + profile metrics |
| A7 | Allocation channel: `metrics.memory_allocation` present with ≥ 2 samples and increasing values for `--gc-pressure > 0` | profile |
| A8 | Health artifact: metadata present, one window entry, non-empty `platform_metadata.name`; with `--heap`, `HeapData.entries` sorted descending by size with `order = index + 1` | parsed artifacts |
| A9 | Viewer contract: the profile's `class_sources` is non-empty, every node's `times` array length equals `time_windows.length`, no node has an empty `times` array, and no node carries a negative `line_number`/`parent_line_number` | doc 11 |
| A10 | Artifacts re-serialise identically (`ParseFrom(ToByteArray())` byte-equal) and `dotspark` exits 0 | doc 11 |

## 9. Failure modes

| Failure | Symptom | Handling |
|---|---|---|
| Cannot hold the tick budget (overloaded CI box) | `mspt` > budget for many ticks | the loop skips rather than bursts and prints every tick more than 2× over budget; there is no failure code for an overloaded box, and no manifest records the deficit yet |
| Node pins to one core | timing variance | not detectable in-process; nothing records `ProcessorCount`/affinity yet |
| perfmap unavailable (self-profile on a runtime where `EnablePerfMap` fails) | A3 cannot be satisfied | the export metadata carries `dotspark.perfmap = off` and A3 is skipped with a warning, not silently passed |
| Heap collection without `--heap` | no `.sparkheap` | `--heap` is a candidate (§5): no `.sparkheap` is produced at all today |
| Loop thread dies (unhandled workload exception) | process exits non-zero with the exception | the benchmark never swallows workload exceptions: a broken scenario must be loud |
| `--collect` export throws | no artifact (or a partial one — `SaveSampler` writes the target directly, there is no `.tmp`+rename staging yet) | the exception escapes `Main`, so the process exits non-zero |

## 10. Background ring mode (`--background`)

`--background` starts the in-process session in ring mode (`DotSparkOptions.Background = true`) and is
sufficient on its own — `--collect` is no longer required to start collection. `--retain <windows>` sets
the ring size (`DotSparkOptions.BackgroundWindows`, minimum 2 windows; `SampleModel.WindowSizeMs = 60_000`).
`--snapshot-every <s>` exports the retained history every S seconds *while the tick loop runs* and once
more after it ends, through `DotSparkSession.TakeSnapshot(path)`, which returns the path it wrote.

Snapshot semantics (verified against the bench, not assumed):

- Snapshotting does not stop collection: the ring keeps filling while the file is written, so the sample
  count strictly increases across snapshots.
- Each snapshot is a self-contained `SamplerData`: non-empty `time_windows`, and a
  `time_window_statistics` entry for every id in `time_windows` (`uncoveredStats=0`).
- The ring is an exact N-window ring pruned by the tick loop *and* by the session timer
  (`DotSparkOptions.PruneIntervalSeconds`, default 60 s), so it stays bounded even without game ticks.
  `DotSparkSession.Ring` exposes `(Windows, Nodes, Samples)` and `DotSparkSession.Background` mirrors the
  option.
- Snapshots land in `<out>/snapshots/snapshot-<n>.sparkprofile`; `--profile-out <file>` is honored for a
  final export even without `--collect` (and still writes no `.sparkhealth`, which stays `--collect`-only).

The bench checks the invariants below in-process and fails loudly (non-zero exit) if one breaks. It prints
one line per snapshot, the `(windows,nodes,samples)` series, and a final ring summary:

```
snapshot 2: windows=2/2 nodes=3001 samples=124456 timeWindows=2 uncoveredStats=0 newestWindow=... newestTicks=203 path=...
ring series (windows,nodes,samples) x5: (2,3001,124456) (2,3019,180223) ...
ring: retainedWindows=2 cap=2 nodes=3090 samples=291560 snapshots=5 background=True
```

### Acceptance (ring)

| # | Criterion | Evidence |
|---|---|---|
| R1 | Exit code 0 and ≥ 2 snapshots printed | stdout |
| R2 | Sample count strictly increases between snapshots (snapshotting does not interrupt collection) | per-snapshot `samples` |
| R3 | Every snapshot parses as `SamplerData` with non-empty `time_windows` and a statistics entry per window id (`uncoveredStats=0`) | parsed snapshots |
| R4 | Retained windows never exceed `--retain`, and the final snapshot's newest window has `ticks > 0` | per-snapshot `windows`/`newestTicks` |
| R5 | Under rotation, `nodes` does not grow monotonically — it plateaus or drops as old windows are evicted | `(windows,nodes,samples)` series |

**Rotation is a multi-minute run**: a window is 60 s of wall clock, so a `--retain 2` ring starts evicting
only after the third window boundary (> 120 s), and the harness cannot compress that. R1–R3 hold for any
`--snapshot-every` run (the `ring` scenario in §6, ~20 s of ticks); R4–R5 need the rotation scenario,
which is manual rather than CI. Command (≈ 4 minutes):

```sh
dotnet run --project src/DotSpark.Bench -c Release -- \
  --background --retain 2 --snapshot-every 45 --duration 200 \
  --out artifacts/bench-bg --profile-out artifacts/bench-bg/ring.sparkprofile
```

### Acceptance (timeline)

The timeline's invariants are checked in-process on the ticking thread (§3.5), so a violation is a non-zero exit
before any artifact is trusted; the exported `dotspark.ext.SamplerData.tick_timeline` field is a separate
verification owned by the format side.

| # | Criterion | Evidence |
|---|---|---|
| T1 | Exit 0, and the report prints one sample per executed tick | stdout `tick timeline:` line vs `ticks executed:` |
| T2 | Every declared phase appears in every sample, exactly once, and no undeclared path does | in-process check (throws) |
| T3 | A child phase is never larger than its parent | in-process check (throws) |
| T4 | `abs(FrameMs - sum(top-level phases) - sum(bands)) <= 15 % of FrameMs` on every tick, and `worst residual` is ~0 for the bench's own bands | in-process check (throws) + report |
| T5 | A stall tick (`--stall-ms 300`) carries the stall in a non-root phase and ≤ 15 % of it in bands | in-process check (throws), `stall ticks checked` non-zero |
| T6 | The timeline is produced in `--collect` and `--background` runs unchanged (ring/snapshot assertions still hold) | T1–T5 plus R1–R5 |

Commands:

```sh
dotnet run --project src/DotSpark.Bench -c Release -- \
  --ticks 400 --collect --gc-pressure 8 \
  --out artifacts/bench-timeline --profile-out artifacts/bench-timeline/last.sparkprofile

dotnet run --project src/DotSpark.Bench -c Release -- \
  --ticks 200 --stall-every 25 --stall-ms 300 --collect --out artifacts/bench-timeline-stall
```
