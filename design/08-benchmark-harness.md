# 08 — Benchmark harness (`DotSpark.Bench`)

A synthetic game-like process that exercises every collection channel and produces artifacts whose contents
are predictable enough to assert on. It is the only end-to-end target in the repo; `test/DotSpark.Tests`
asserts *contracts*, the bench asserts *the pipeline actually ran*.

Existing shape: `src/DotSpark.Bench/DotSpark.Bench.csproj` — `OutputType=Exe`, `net10.0`,
`AssemblyName=DotSpark.Bench`, project references `DotSpark.Common` and `DotSpark.Profiler.Abstractions`.
No other project references, no packages.

## 1. Two modes

| Mode | Invocation | Collector | Purpose |
|---|---|---|---|
| Target-only (default) | `dotnet run --project src/DotSpark.Bench -c Release -- --ticks 1200 --hold` | an external `dotspark collect --pid <bench>` (doc 03) | exercises the real attach/executor path, including out-of-process EventPipe, `EnablePerfMap`, optional `AttachProfiler` |
| Self-profile | `dotnet run --project src/DotSpark.Bench -c Release -- --ticks 1200 --self-profile --out artifacts` | in-process collectors from `DotSpark.Common` (doc 01) | CI-friendly: no second process, no ptrace, no root; writes `.sparkprofile`/`.sparkheap`/`.sparkhealth` itself |

`--hold` keeps the process alive after the loop (default 30 s, `--hold-seconds`) so an external collector can
attach and detach; without it the process exits at the last tick. Self-profile implies `--hold` for its
duration plus export time.

Self-profile wiring: the bench starts the in-process channels defined in doc 01 (an `EventListener` over
`RuntimeEventSource` for counters, `GC.GetGCMemoryInfo()` polling, the sampling thread), calls
`new DiagnosticsClient(Environment.ProcessId).EnablePerfMap(PerfMapType.PerfMap)` to turn on
`/tmp/perf-{pid}.map` for itself (the runtime's on-demand path, .NET 8+), resolves symbols through
`SymbolResolverChain` (doc 04) and writes artifacts with `SparkArtifactWriter` (doc 07 §2.6). Setting
`DOTNET_PerfMapEnabled=3` in the environment before launch is the equivalent fallback and is what the CLI
does for the target-only mode.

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
| Overrun | when a tick exceeds the budget (`--stall`), the loop *does not* re-run skipped ticks; `CurrentTick` advances by exactly one per iteration, so `ticks` in `WindowStatistics` is the real number of executed ticks and the deficit shows up in `tps`/`mspt` |
| Clock | `Stopwatch.GetTimestamp()` for durations, `DateTimeOffset.UtcNow` only for `TickRecord.EndUnixMs` and window attribution |
| Reporting | `IGameAdapter.TickCompleted` fires once per iteration with `TickRecord(tick, durationMs, endUnixMs)`; `CurrentTick` and `LastTickDurationMs` are updated *before* the event so a subscriber reading the adapter from another thread never sees a stale value |
| `--tps` clamp | 1..200; `--tps 0` = free-running (no wait, useful only with `--ticks` small) |

## 3. Workload

### 3.1 Entity simulation (per-tick allocations)

`--entities 2000` (default 2000) `SimEntity` structs in a pre-sized array: position/velocity integration,
a per-tick `Vector3`-shaped `Vec3` value type, and collision-cheap distance checks against a spatial hash.
Per-tick allocations are deliberate and sized by intent, not accident:

| Allocation | When | Typical size |
|---|---|---|
| `EntitySnapshot[]` (record struct) built from the live array | every tick | `entities * 32 B` |
| scoreboard/status string via `string.Create`/`$""` | every tick | ~120 B |
| `List<Vec3>` neighbourhood buffer | every tick | 1 list + backing array |
| `Dictionary<ulong, GridState>` rebuild | every 20 ticks | moderate |
| LINQ query (`Where(...).OrderByDescending(...).Take(10)`) over the snapshot | every 100 ticks | cold path only, as `AGENTS.md` requires LINQ in cold paths |
| `--alloc-mb-per-tick X` — extra `byte[]` churn dropped immediately | every tick | `X` MiB; drives `alloc-rate`/`alloc_bps` |

### 3.2 Thread-pool job bursts

`--burst-size 64` `Task.Run` jobs every `--burst-every 100` ticks, each doing a short CPU-bound merge over a
slice of the entity array, then `Task.WaitAll` — deliberately *not* awaited asynchronously, so the burst shows
up inside the tick duration when the pool is cold (that is the point: it produces pool threads with
`ThreadPool`/`worker` names for the thread-grouper). The pool is left warm by the burst cadence, so
`--burst-every` also controls whether the profile shows thread creation.

### 3.3 The 300 ms stall

`--stall-every 500 --stall-ms 300` (defaults): the loop suspends **inside a tick** for 300 ms. Two
`--stall-kind` values:

| Kind | Implementation | What it simulates |
|---|---|---|
| `alloc` (default) | allocate `--stall-mb 64` MiB in 1 MiB chunks and drop it, then `Thread.Sleep(remaining)` | a GC pause / world save spike: real CPU burn plus a real allocation spike |
| `sleep` | `Thread.Sleep(stallMs)` only | a lock/IO stall: tick duration spike with no CPU or allocation signal |

The stall runs before the tick's `TickRecord` is published, so the stalled tick's `DurationMs` is ≥ 300 ms,
which is what the `--only-ticks-over 200` aggregation path is verified against
(`DotSparkOptions.OnlyTicksOverMs`).

### 3.4 GC pressure

`--gc-pressure low|medium|high|off` (default `medium`) sets the allocation profile: `low` = 1 MiB/tick
gen-0 churn, `medium` = 8 MiB/tick plus a 2 MiB LOH (85 000 `double`) every 50 ticks, `high` = 64 MiB/tick
LOH churn plus an induced `GC.Collect(2, GCCollectionMode.Forced, blocking: true)` every 200 ticks.
This is the knob that makes gen-0/gen-1/gen-2 counters, `gc-heap-size`, `time-in-gc`,
`total-pause-time-by-gc` and `GCMemoryInfo` polling move visibly.

## 4. `IGameAdapter` (`Game/BenchGameAdapter.cs`)

Implements `DotSpark.Game.IGameAdapter` (`src/DotSpark.Common/Game/IGameAdapter.cs`) exactly; the bench is
the reference implementation every other adapter is compared against.

| Member | Value in the bench |
|---|---|
| `Name` | `"DotSpark.Bench"` (or `--name`) |
| `Version` | `AssemblyInformationalVersionAttribute` of `DotSpark.Bench`, falling back to `AssemblyVersion` |
| `PlatformType` | `PlatformType.Application` (never `Server`/`Client`: there is no proxy/client split) |
| `KnownSources` | one `SourceEntry("DotSpark.Bench", version, null, "synthetic game benchmark", Builtin: true)` plus one `SourceEntry` per `--source name=version` flag |
| `CurrentTick` | `Interlocked.Read(ref _tick)` |
| `LastTickDurationMs` | `Volatile.Read(ref _lastDurationMs)` (double, published with `Interlocked.Exchange` on a `long` bit pattern) |
| `TickCompleted` | `event Action<TickRecord>?`; raised on the tick thread, `null`-checked; a slow subscriber therefore slows the loop (documented, intentional: the collector must not do work on this thread — it enqueues) |
| `PollWorldInfo()` | immutable `WorldInfo` snapshot published by the tick thread every `--world-poll-every 20` ticks: `Players` = simulated connected players, `Entities` = live entity count, `TileEntities` = simulated terminal-block count, `Chunks` = simulated loaded chunks. Returns the last published snapshot (never blocks, never allocates) |
| `PlayerCount` | current simulated player count (same snapshot) |
| `ServerConfigurations` | from repeated `--config key=value`; deterministic order (sorted) |
| `ExtraMetadata` | `scenario`, `seed`, `ticks`, `tps`, `stallEvery`, `stallMs`, `gcPressure`, `assembly` |
| `Dispose()` | stops the loop thread, joins with a 5 s timeout |

Player count follows a scripted curve (`--players 12 --players-curve step|sine|ramp`) so
`WorldInfoMetricSeries` and `WindowStatistics.players` are non-constant — a constant series cannot catch an
off-by-one in window attribution.

## 5. CLI

| Flag | Default | Meaning |
|---|---|---|
| `--ticks N` | `1200` (60 s at 20 tps) | number of ticks to execute |
| `--duration S` | — | alternative to `--ticks`; the effective tick target is `S * tps` |
| `--tps N` | `20` | target ticks per second (0 = free-run) |
| `--seed N` | `1` | `Random` seed for entity placement/curves; the same seed reproduces the same workload sizes |
| `--entities N` | `2000` | simulated entity count |
| `--players N` / `--players-curve k` | `12` / `step` | player count base and shape |
| `--alloc-mb-per-tick X` | `0` | extra per-tick churn |
| `--gc-pressure k` | `medium` | `off|low|medium|high` |
| `--burst-size N --burst-every T` | `64` / `100` | thread-pool burst (`--burst-size 0` disables) |
| `--stall-every T --stall-ms M --stall-kind k` | `500` / `300` / `alloc` | stall injection (`--stall-every 0` disables) |
| `--self-profile` | off | collect in-process and write artifacts |
| `--out DIR` | `artifacts` | artifact output directory (self-profile only) |
| `--name S` | `bench-<pid>` | artifact base name |
| `--interval-us N` | `4000` | sampling interval for self-profile (propagated to `DotSparkOptions.IntervalMicros`) |
| `--heap` | off | also produce a `.sparkheap` (self-profile only; triggers the heap-consent rules of doc 07 §1.4) |
| `--hold` / `--hold-seconds S` | off / `30` | stay alive after the loop for attach |
| `--config k=v` (repeatable) | — | server configurations |
| `--source n=v` (repeatable) | — | extra `SourceEntry`s |
| `--json` | off | machine-readable stdout summary (mirrors `run.json`) |

Exit codes: `0` all ticks executed and all requested artifacts written; `1` a requested artifact failed to
write; `2` bad arguments; `3` the loop could not sustain `--tps` at all (all ticks over budget by > 10×).

## 6. Scenario matrix

| Scenario | Flags | Exercises |
|---|---|---|
| `steady` | `--ticks 1200` | steady-state tps/mspt, entity churn, window boundaries |
| `stall` | `--ticks 1200 --stall-every 500 --stall-ms 300` | tick outliers, `--only-ticks-over`, `mspt_max` in window stats |
| `gc-heavy` | `--ticks 1200 --gc-pressure high` | GC counters, `GCMemoryInfo` polling, allocation charts |
| `alloc-churn` | `--ticks 600 --alloc-mb-per-tick 64` | `alloc-rate`, `alloc_bps_last1m`, LOH/POH sizes |
| `burst` | `--ticks 600 --burst-size 256 --burst-every 50` | thread-pool threads in the profile, `BY_POOL` grouping |
| `long` | `--ticks 7200 --tps 20` | two windows, multi-window `times[]` arrays, refine-graph support (`timeWindows.length > 1`) |
| `slow-tps` | `--ticks 600 --tps 5 --gc-pressure high` | windows where ticks ≪ duration, tps < 20 rendering |
| `heap` | `--ticks 300 --heap` | `.sparkheap` + heap consent + gen2 GC pause attribution |
| `attach` | `--ticks 100000 --hold --hold-seconds 120` | external attach path (doc 03), live viewer socket |

`steady`, `stall`, `gc-heavy` and `long` run in CI; the rest are manual/diagnostic.

## 7. Artifacts

Self-profile writes into `--out`:

| File | Content | Producer |
|---|---|---|
| `<name>.sparkprofile` | `SamplerData` | `SparkDataBuilders.BuildSampler` |
| `<name>.sparkheap` | `HeapData` (only with `--heap`) | `SparkDataBuilders.BuildHeap` |
| `<name>.sparkhealth` | `HealthData` | `SparkDataBuilders.BuildHealth` |
| `run.json` | the run manifest, below | `BenchReport` |

`run.json` (schema v1, all times unix ms unless stated):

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

`run.json` exists so the verification harness (doc 11) asserts against *recorded* facts rather than
hard-coded numbers: the tick counts, the window ids the run actually produced and the stalled tick indices
are the only ground truth, and they are written by the same process that produced the profile.

## 8. Acceptance criteria (what makes a run meaningful)

A run counts as verified end to end only when **all** of the following hold; doc 11 owns the assertions and
the commands, this is the contract they assert against:

| # | Criterion | Evidence |
|---|---|---|
| A1 | Every requested tick executed and `run.json.ticksExecuted == ticksRequested` | `run.json` |
| A2 | The sampler profile contains ≥ 1 thread node and > 0 samples (sum of every `ThreadNode.times`) | parsed `SamplerData` |
| A3 | At least one managed frame resolves through the perfmap/managed table: `resolver != "unknown"` for ≥ 95 % of frames whose IP is inside a perfmap range | doc 11 §Symbolication |
| A4 | Windows: `time_windows` non-empty and, for every id, `time_window_statistics[id]` exists (`ticks`, `duration > 0`, `start_time < end_time`) | parsed `SamplerData` |
| A5 | Tick channel: `Σ window.ticks` is within `ticksRequested ± (tps)` (window edges) | `run.json` + profile |
| A6 | Stall detection: for each `t` in `run.json.stalledTicks`, a tick duration ≥ 300 ms was recorded, and `metrics.tick_duration` (when present) has `max ≥ 300` | manifest + profile metrics |
| A7 | Allocation channel: `metrics.memory_allocation` present with ≥ 2 samples and increasing values for `--gc-pressure != off` | profile |
| A8 | Health artifact: metadata present, one window entry, non-empty `platform_metadata.name`; with `--heap`, `HeapData.entries` sorted descending by size with `order = index + 1` | parsed artifacts |
| A9 | Viewer contract: the profile's `class_sources` is non-empty, every node's `times` array length equals `time_windows.length`, no node has an empty `times` array, and no node carries a negative `line_number`/`parent_line_number` | doc 11 |
| A10 | Artifacts re-serialise identically (`ParseFrom(ToByteArray())` byte-equal) and `dotspark` exits 0 | doc 11 |

## 9. Failure modes

| Failure | Symptom | Handling |
|---|---|---|
| Cannot hold the tick budget (overloaded CI box) | `mspt` > budget for many ticks | the loop skips rather than bursts; exit code `3` when *all* ticks are over budget by > 10×; `run.json` still records what happened |
| Node pins to one core | timing variance | not detectable in-process; `run.json` records `Environment.ProcessorCount` and `Process.ProcessorAffinity` is left untouched |
| perfmap unavailable (self-profile on a runtime where `EnablePerfMap` fails) | A3 cannot be satisfied | the bench records `"perfmap": false` in `run.json` and A3 is skipped with a warning, not silently passed |
| Heap collection without `--heap` | no `.sparkheap` | by design (doc 07 §1.4) |
| Loop thread dies (unhandled workload exception) | process exits non-zero with the exception | the benchmark never swallows workload exceptions: a broken scenario must be loud |
| `--self-profile` export throws | partial artifacts | artifacts are written to `.tmp` and renamed; a failure leaves no half artifact and exits `1` |
