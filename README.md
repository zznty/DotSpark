# DotSpark

A [spark](https://spark.lucko.me/)-compatible profiler for .NET 10 applications and game servers.

DotSpark collects CPU call-stack samples, CLR/GC/JIT events, runtime counters, heap histograms, and
per-tick phase timelines, aggregates them into the spark data model, and outputs standard
`.sparkprofile`, `.sparkhealth`, and `.sparkheap` artifacts alongside live bytebin/bytesocks viewer
sessions.

## Highlights

- **Spark wire-format fidelity**: Emits standard `SamplerData` (`.sparkprofile`), `HealthData`
  (`.sparkhealth`), and `HeapData` (`.sparkheap`) protobuf payloads that load directly in
  `spark.lucko.me` as well as the extended DotSpark viewer.
- **EventPipe sampling + CLR telemetry**: Uses the .NET EventPipe sample profiler (with stackwalks
  and rundown), `System.Runtime` counters, `GC.GetGCMemoryInfo()` polling, and on-demand Linux
  perfmaps — no privilege elevation or `LD_PRELOAD` required.
- **NativeAOT `ICorProfiler` sidecar**: Optional `DotSparkProfiler` shared library built with
  [Silhouette](https://github.com/kevingosse/Silhouette) and attached at runtime over the CLR
  diagnostics attach API for GC reasons, EE suspend/resume intervals, and JIT/module metadata.
- **Out-of-process attach & heap analysis**: `dotspark-ipc` attaches to live .NET PIDs over the
  diagnostics IPC socket for non-invasive profiling, runtime inspection, and ClrMD / `.gcdump` /
  dump-based `.sparkheap` generation.
- **Background ring buffer**: Spark-style rolling 60-second window retention (default 60 windows =
  1 hour) with non-disruptive point-in-time snapshots.
- **Live viewer protocol**: Publishes updates over bytebin + bytesocks with RSA-signed packets.
- **Per-tick phase timeline**: Optional `SamplerData.tick_timeline` extension joining instrumented
  host phases (`IPhaseTimelineSource`), profiler pause overlays (`gc_pause`, `ee_suspend`), and
  per-tick residual/idle validation while remaining backward-compatible with upstream `spark.lucko.me`.
- **Host-agnostic game integration**: Core profiling (`DotSpark.Common`) carries no game coupling;
  host ticks, world metrics, and phase timelines plug in via `IGameAdapter`. Includes `DotSpark.Se`
  for Space Engineers (CringePlugins / Torch).

## Repository Layout

| Project | Purpose |
| --- | --- |
| `src/DotSpark.Common` | Collection, ring-buffer aggregation, symbolication chain, spark protobuf builders, live viewer clients, `IGameAdapter` |
| `src/DotSpark.Profiler.Abstractions` | `[GeneratedComInterface]` contract and `ComWrappers` host bridge for the sidecar |
| `src/DotSpark.Profiler` | NativeAOT `ICorProfiler` sidecar (`DotSparkProfiler.so` / `.dll` / `.dylib`) |
| `src/DotSpark.Ipc` | Out-of-process attach CLI (`attach`, `heap`, `info`, `list`) over diagnostics IPC & ClrMD |
| `src/DotSpark.Cli` | `dotspark collect` CLI for self-profiling and live/background runs |
| `src/DotSpark.Bench` | Synthetic game-loop benchmark harness + `IGameAdapter` implementation |
| `src/DotSpark.Se` | Space Engineers plugin (`net10.0-windows`, `win-x64`) |
| `test/DotSpark.Tests` | Unit, wire-compatibility, and fidelity tests |
| `design/` | Subsystem architecture and design documents (`design/00-overview.md` index) |

## Requirements

- **.NET 10 SDK** (see `global.json`).
- **NativeAOT toolchain** (`clang` / linker on Linux, MSVC C++ build tools on Windows) to bundle the
  `DotSparkProfiler` sidecar. On Linux distros whose system SDK reports a flavoured RID (e.g.
  `arch-x64`), build with a portable .NET SDK (`~/.dotnet/dotnet`) so `DotSpark.Common` can publish
  the `linux-x64` sidecar into `runtimes/<rid>/native/`. If AOT publish is unavailable, builds still
  succeed and profiling runs without the sidecar.

## Building & Testing

```sh
dotnet build DotSpark.slnx -c Release
dotnet test test/DotSpark.Tests -c Release
```

## Usage

### `dotspark` CLI

Profile a workload and write `.sparkprofile` and `.sparkhealth` artifacts:

```sh
dotnet run --project src/DotSpark.Cli -c Release -- collect --duration 30 --out artifacts
```

Start a live viewer session or run a rolling background ring buffer with periodic snapshots:

```sh
# Live session (bytebin + bytesocks)
dotnet run --project src/DotSpark.Cli -c Release -- collect --duration 30 --live

# Rolling 1-hour ring buffer with snapshots every 5 minutes
dotnet run --project src/DotSpark.Cli -c Release -- collect --background --retain 60 --snapshot-every 300 --out artifacts
```

Key `collect` flags: `--pid <pid>`, `--duration <s>`, `--out <dir>`, `--live`, `--auto-trust`,
`--interval <micros>`, `--grouping by-pool|by-name|as-one`, `--only-ticks-over <ms>`,
`--comment <text>`, `--no-perfmap`, `--no-counters`, `--no-sidecar`, `--profiler <path>`,
`--sidecar-log <path>`, `--background`, `--retain <windows>`, `--snapshot-every <s>`,
`--timeline-ticks <n>`.

### Out-of-process attach (`DotSpark.Ipc`)

```sh
# List .NET processes exposing a diagnostics IPC endpoint
dotnet run --project src/DotSpark.Ipc -c Release -- list

# Profile a live process for 30s without injecting code
dotnet run --project src/DotSpark.Ipc -c Release -- attach --pid <pid> --duration 30 --out artifacts

# Generate a .sparkheap histogram from a live process, .gcdump, or memory dump
dotnet run --project src/DotSpark.Ipc -c Release -- heap --pid <pid> --out artifacts
dotnet run --project src/DotSpark.Ipc -c Release -- heap --gcdump capture.gcdump --out artifacts
dotnet run --project src/DotSpark.Ipc -c Release -- heap --dump core.dmp --out artifacts

# Inspect loaded modules, type/method counts, and heap size
dotnet run --project src/DotSpark.Ipc -c Release -- info --pid <pid>
```

> **Note:** The CLR EventPipe sample profiler only emits samples for CPU-active threads; an idle or
> sleeping target produces an empty profile.

### Benchmark Harness

Run the synthetic game loop to exercise sampling, GC pauses, stall filtering, and tick timelines:

```sh
dotnet run --project src/DotSpark.Bench -c Release -- --ticks 1200 --collect --out artifacts
```

### Embedding in a .NET Application or Game Server

Implement `IGameAdapter` (or pass `NullGameAdapter.Instance` for non-ticking apps) and drive a
`DotSparkSession`:

```csharp
using DotSpark;
using DotSpark.Game;

var options = new DotSparkOptions
{
    OutputDirectory = "artifacts",
    Grouping = ThreadGrouping.ByPool,
    Background = true,
};

using var session = new DotSparkSession(NullGameAdapter.Instance, options);
session.Start();

// Take non-disruptive snapshots while running:
string snapshotPath = session.TakeSnapshot();

session.Stop();
```

## Architecture & Design Docs

Detailed subsystem notes live under `design/`:

- `design/00-overview.md` — architecture, data flow, and key decisions
- `design/01-collection.md` — EventPipe sampling, CLR events, counters, and GC polling
- `design/02-profiler-sidecar.md` — NativeAOT `ICorProfiler` sidecar and COM control surface
- `design/03-ipc-attach-executor.md` — out-of-process attach and heap dumping
- `design/04-symbolication.md` — address-keyed symbol resolution chain
- `design/05-spark-format-fidelity.md` — upstream spark protobuf parity and viewer contracts
- `design/06-live-viewer-protocol.md` — bytebin upload, bytesocks WebSocket, RSA signing
- `design/07-heap-and-health.md` — `.sparkheap` and `.sparkhealth` generation
- `design/08-benchmark-harness.md` — synthetic workload runner
- `design/09-se-integration.md` — Space Engineers plugin integration
- `design/11-verification.md` — test strategy and payload verification
- `design/12-tick-timeline.md` — per-tick phase timeline extension

## Compatibility & Acknowledgements

DotSpark targets the wire format of [lucko/spark](https://github.com/lucko/spark) and
[lucko/spark-viewer](https://github.com/lucko/spark-viewer). Wire-format parity is validated against
a frozen upstream-compatible proto schema in `DotSpark.Tests` (`CompatSchemaTests` and
`SparkFormatTests`). No upstream code or generated classes are copied into this repository.

## License

Licensed under the [MIT License](LICENSE).
