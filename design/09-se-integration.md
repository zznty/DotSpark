# 09 — Space Engineers integration (`DotSpark.Se`)

`DotSpark.Se` is the CringePlugin that hosts DotSpark inside Space Engineers. It owns **no** collection logic:
it implements `IGameAdapter`, drives the collector host, and exposes start/stop/export through the launcher.

As built: `src/DotSpark.Se/DotSpark.Se.csproj` (`net10.0-windows`, `win-x64`, `EnableWindowsTargeting`,
`EnableDynamicLoading`, `PackageType=CringePlugin`, `IsPackable=true`, `PackageReference CringePlugins` with
`ExcludeAssets="runtime;native"`, `PackageReference CringePlugins.MSBuild PrivateAssets="All"`,
`ProjectReference DotSpark.Common`) plus `Plugin.cs` (lifecycle), `SeChannelAdapter.cs` (channel degradation,
§5), `SeGameAdapter.cs` (the `IGameAdapter` implementation), `SeConfig.cs` and `SeProfilerTargets.cs`.

Ground truth for the host: `~/projects/se-launcher/preview` (`CringePlugins/Abstractions/*`,
`CringePlugins/Loader/*`, `CringeLauncher/Launcher.cs`, `TestPlugin/Plugin.cs`,
`CringePlugins.Templates/content/templates/Plugin/$projectName$.csproj`).

## 1. Package shape

### 1.1 Project

| Property | Value | Why |
|---|---|---|
| `TargetFramework` | `net10.0-windows` | `VRage.Plugins.IPlugin` and the SE assemblies are Windows-only; `DotSpark.Common` is `net10.0` and is referenced normally |
| `RuntimeIdentifier` | `win-x64` | SE dedicated + client are x64 |
| `EnableWindowsTargeting` | `true` | lets Linux CI build the project |
| `EnableDynamicLoading` | `true` | produces `DotSpark.Se.deps.json` so the loader's `DerivedAssemblyLoadContext` can resolve the plugin's own dependencies (`PluginMetadata` + `DerivedAssemblyLoadContext`) |
| `PackageType` | `CringePlugin` | the launcher's `IPluginProvider.PackageTypes` set drives which loader handles the package |
| `IsPackable` | `true` (as built) | the template plugin (`CringePlugins.Templates/.../Plugin/$projectName$.csproj`) is packable and carries `PackageId`, `Title`, `Description`; the launcher's package list is fed by nupkgs, so `false` would mean "builds, not installable" |
| `PackageId` | `DotSpark.Se` | key under which the plugin appears in the launcher's `packages.json`/plugin list |
| `AssemblyName` | `DotSpark.Se` | `PluginMetadata.ReadFromEntrypoint` uses the assembly name as `Id` |
| `Title` | `DotSpark` | shown in the launcher's plugin list (`PluginMetadata.Name` from `AssemblyTitleAttribute`); falls back to the assembly name when absent |
| `Version` | the release version | parsed as `NuGetVersion` by the loader; an unparseable value silently becomes `0.0.0.0` |
| `LangVersion` | `latest` | repository default (the template uses `preview`) |
| `Description` / `PackageIcon` | required by the template shape | launcher UI metadata; a missing icon is not fatal |

Package references (already present, keep as-is):

```xml
<PackageReference Include="CringePlugins" ExcludeAssets="runtime; native" />
<PackageReference Include="CringePlugins.MSBuild" PrivateAssets="All" />
```

`ExcludeAssets="runtime;native"` keeps the launcher's own assemblies out of the plugin output: the plugin runs
in the launcher process and must bind against the host's loaded `CringePlugins` assembly, not ship a second
copy. `CringePlugins.MSBuild` only adds a `launchSettings.json` generator (`CringePlugins.MSBuild/build/
CringePlugins.MSBuild.targets`, Windows-only, `AfterTargets="CollectPackageReferences"`) and must not flow to
consumers, hence `PrivateAssets="All"`.

### 1.2 Feeds

`DotSpark.slnx`-level `NuGet.config` maps package IDs to sources:

```xml
<packageSource key="zznty">
  <package pattern="CringePlugins" />
  <package pattern="CringePlugins.MSBuild" />
  <package pattern="CringeBootstrap.Abstractions" />
  <package pattern="SharedCringe" />
  <package pattern="SpaceEngineersDedicated.ReferenceAssemblies" />
  ...
</packageSource>
```

`CringePlugins`, `CringePlugins.MSBuild`, `SharedCringe` and the SE reference assemblies come from
`https://ng.zznty.ru/v3/index.json` (the same feed the launcher consumes); everything else, including the
plugin's runtime dependencies dragged in by `DotSpark.Common` (`Google.Protobuf`,
`Microsoft.Diagnostics.NETCore.Client`, `Microsoft.Diagnostics.Tracing.TraceEvent`), comes from nuget.org
through the `*` pattern. `DotSpark.Se` itself is published to the zznty feed when packable.

### 1.3 Entrypoint discovery rules (from the loader)

| Rule | Source |
|---|---|
| The assembly must contain **exactly one** type deriving from `VRage.Plugins.IPlugin` | `PluginMetadata.ResolveEntrypointTypeName`: zero → `InvalidOperationException("Entrypoint does not contain any plugins")`, more than one → `"...multiple plugins"` |
| The type is instantiated by the loader's DI container, not by `new` | `PluginInstance.RegisterServices` does `services.AddSingleton(typeof(IPlugin), entrypointType)` |
| `PluginMetadata` = `(Id = assembly name, Name = [AssemblyTitle], Version = [AssemblyVersion] or [AssemblyFileVersion], Source = "Local" for a local DLL)` | `PluginMetadata.ReadFromEntrypoint` |
| Only ONE plugin type may exist in the assembly → DotSpark.Se must not ship a second `IPlugin` implementation (not even a test double) | same |

## 2. Host API surface (what the plugin implements)

```csharp
// CringePlugins/Abstractions/IPluginWithServices.cs
public interface IPluginWithServices : VRage.Plugins.IPlugin
{
    void Init(IPluginContext context);
    void IPlugin.Init(object gameInstance) => Init((IPluginContext)gameInstance);
    static abstract void RegisterServices(IServiceCollection services);
}
```

| Member | Who calls it | Semantics |
|---|---|---|
| `static RegisterServices(IServiceCollection)` | `PluginInstance.RegisterServices` via reflection (`RegisterServicesMethod.MakeGenericMethod(entrypointType).Invoke(null, [services])`) before the container is built | register the plugin's own services; the plugin instance itself is registered by the loader |
| `Init(IPluginContext)` | `PluginWrapper.Init` → `plugin.Init(plugin is IPluginWithServices ? context : gameInstance)` | one call, synchronous, before `Update` |
| `Update()` (`VRage.Plugins.IPlugin`) | `PluginWrapper.Update`, once per launcher frame | hot path; must be cheap and must not throw |
| `Dispose()` | `PluginWrapper.Dispose` on launcher shutdown/reload | release threads, stop collection, flush nothing |
| `HandleInput()` (`VRage.Plugins.IHandleInputPlugin`, optional) | `PluginWrapper.HandleInput` when the plugin implements the interface | optional; used for the hotkey |

`IPluginContext` (`CringePlugins/Abstractions/IPluginContext.cs`):

```csharp
public interface IPluginContext : IServiceProvider
{
    PluginMetadata Metadata { get; }                              // Id, Name, Version, Source, EntrypointTypeName, AssetsDirectory
    ImmutableDictionary<string, PluginMetadata> Plugins { get; }   // every loaded plugin, keyed by Id
}
```

The plugin's `IServiceProvider` is a **child Autofac scope** of the launcher container
(`CringeLauncher/Services/PluginServiceProviderFactory.cs`, `lifetimeScope.BeginLoadContextLifetimeScope`),
so the launcher's singletons are resolvable from inside the plugin:

| Service | Registered in | Use |
|---|---|---|
| `ConfigHandler` | `CringeLauncher/Launcher.cs` (`AddSingleton(_ => new ConfigHandler(ConfigDirectory))`) | `RegisterConfig<T>(name, defaultInstance) → ConfigReference<T>` (implicit conversion to `T`), hot-reload via `ConfigReloaded` |
| `RenderHandler` | same (`AddSingleton(_ => RenderHandler.Current)`) | `RegisterComponent<TComponent>(TComponent) where TComponent : IRenderComponent` / `UnregisterComponent`, `GuiHandler` |
| `IPluginsLifetime` | same | plugin lifecycle from the launcher side |
| `IImGuiImageService` | same | texture upload for an icon in the panel |

`IRenderComponent.OnFrame()` runs inside the ImGui frame; `IGuiHandler` reports whether key/mouse input is
being consumed. Every exception thrown out of `Init`/`Update`/`Dispose`/`HandleInput` is caught by
`PluginWrapper`, logged, surfaced as an on-screen notification, and the wrapper's `HasError` becomes `true`,
after which `Update()` is **no longer called for the rest of the session**
(`PluginWrapper.Update`: `if (HasError) return;`). This is the integration's hardest constraint.

## 3. Plugin composition (as built)

```
src/DotSpark.Se/
  Plugin.cs                        Plugin : IPluginWithServices: the host lifecycle + composition, nothing else
  SePluginPaths.cs                 plugin/artifact/log directories (host metadata -> assembly -> base directory)
  SeConfig.cs                      config POCO (`dotspark.json`) + Default (public: the file's schema)
  Configuration/
    SeConfigProvider.cs            registration with the launcher's config service, defaults when absent
  Profiling/
    ProfilerOptionsFactory.cs      SeConfig + artifact directory -> DotSparkOptions
    ProfilerCoordinator.cs         the two lifetimes and the policy between them (ring vs foreground run)
  Live/
    LiveChannelService.cs          viewer channel + the once-per-interval publish pump
  SeChannelAdapter.cs              IGameAdapter decorator: probes, degrades stubbed channels, records provenance
  SeGameAdapter.cs                 IGameAdapter implementation: host facts implemented, game members are hard stubs
  SeProfilerTargets.cs             the Space Engineers hooks the stubs name, as strings
```

One service, one job: `Plugin` owns no profiling state, `ProfilerCoordinator` owns no I/O paths, and the options
factory owns no lifetimes. None of them locks: the host drives every member from the game's plugin loop (one
thread), and nothing in this assembly is reached from a session timer or an EventPipe callback — the sessions
synchronise their own state. Logging is the launcher's: each type uses a static NLog logger
(`LogManager.GetCurrentClassLogger()`, the host's own convention), and the NLog reference is
`ExcludeAssets="runtime"` so a plugin deployment carries no second, unconfigured copy — the launcher's
`LogManager` and its targets (file, error file, coloured console) apply, with the type name as the logger.
Game data still reaches DotSpark only
through the channel decorator, and the public types (`Plugin`, `SeGameAdapter`, `SeConfig`) keep the namespaces
the launcher already references - the services around them are internal, so the separation is free to change.

`Plugin` is the host adapter and the composition root: `RegisterServices`, `Init`, `Update`, `Dispose`. There is no
public control API, because nothing outside this assembly consumes one: the control surface lives on the services
that own the state, and the drivers today are the lifecycle itself — `Init` attaches the ring, `Update` pumps the
live statistics. A launcher panel would call the coordinator in-process (§7) and, when it lands, that is the point
to decide what (if anything) becomes a contract for the launcher.

| Member | What it does |
|---|---|
| `static RegisterServices(IServiceCollection)` | registers `SeGameAdapter` in the plugin's own container |
| `Init(IPluginContext)` | composes the paths, log, config provider, options factory and coordinator, then attaches the background ring. Never throws |
| `ProfilerCoordinator.TryAttachBackground(out error)` | attaches the background ring profiler. Idempotent, config-gated |
| `ProfilerCoordinator.TryStartForeground(out error)` | stops the ring, starts a foreground run that exports itself at the end. Idempotent while one runs |
| `ProfilerCoordinator.TryStopForegroundAndExport(out samplerPath, out healthPath, out error)` | ends the foreground run, writes `.sparkprofile` + `.sparkhealth`, resumes the ring. Paths are empty when the export failed |
| `ProfilerCoordinator.TryTakeSnapshot(out path, out error)` | exports the retained history of the collecting session **without stopping it** (the "what just happened" button) |
| `ProfilerCoordinator.TryStopBackground(out error)` | stops the ring and discards it. Idempotent |
| `LiveChannelService.TryStart(out url, out error)` | opens the viewer channel of the collecting session |
| `ProfilerCoordinator.Ring` / `BackgroundRunning` / `ForegroundRunning` | status for a panel: the retained history and which run is collecting |
| `Update()` | pumps the live statistics through the live service, once per launcher frame; never throws |
| `Dispose()` | stops both sessions, then disposes the log and the config reference |

Failures are *returned* by the `Try…` members and *logged* through NLog; there is no shared `LastError` to go
stale, and a secondary failure (a ring stop around a foreground run, a failed resume) is logged rather than
reported as the outcome of the action the caller asked for.

No public method throws: the host treats an exception out of an entry point as fatal for the whole plugin
(`PluginWrapper` stops calling `Update()` for the rest of the session, §2), so failures land in `LastError` instead.

### 3.1 Attach point: session load, not process start (deliberate)

`PluginsLifetime` adds the plugin to `MyPlugins.m_plugins`; Space Engineers calls `IPlugin.Init` during game boot,
with the game assemblies loaded and the first frame not yet run — the point at which spark's background profiler
starts. `Init` composes the services and the ring session (`Background = true`, `BackgroundWindows`/`PruneIntervalSeconds`
from config, the bundled sidecar, artifacts under `<plugin directory>/dotspark`). Calling `Init` twice does not
stack sessions.

**There is no startup profiler path, on purpose.** The window from process start to session load is not covered: the
CLR is up before any plugin is, and CringePlugins has no hook earlier than `Init`. What that costs is bounded and
recorded here as a decision, not as a gap to close:

* the EventPipe session is created with `requestRundown: true`, so the rundown still supplies method/module metadata
  for managed code that was JIT-compiled before the attach — those frames are named when sampled;
* what is genuinely missing is the **JIT/module *event records*** of pre-attach compilations (no "compiled at t"
  record), not the ability to name them;
* at session load the game assemblies are up and the loop is about to run, which is when the code worth profiling
  first runs, so samples, GC, counters and health cover the whole interesting period.

### 3.2 A foreground profile stops the ring, runs, exports, resumes

One process carries one EventPipe session at a time, so `StartProfiler()` follows spark's ordering:

1. the background profiler is stopped — and its retained history is *dropped*, exactly like spark's; take a
   snapshot first (`TakeProfile`) if the last hour matters;
2. a fresh session starts with `Background = false` and `foregroundProfilerIntervalMicros`, and exports itself when
   it ends, so no caller needs a separate save step (`--save-to-file` semantics);
3. `StopProfilerAndExport` writes `dotspark-<timestamp>.sparkprofile` and `.sparkhealth` into the plugin's
   `dotspark/` directory and then re-attaches the background profiler if step 1 suspended a running one; an explicit
   `StopBackgroundProfiler()` clears that flag, so a foreground run never resurrects a ring the user turned off, and a
   foreground run that fails to start resumes the ring immediately.

The ring also stays bounded without game ticks: `DotSparkSession.Start()` runs a prune timer
(`PruneIntervalSeconds`), because nothing rotates `TickCompleted` in Space Engineers yet (§4).

## 4. `SeGameAdapter`

`SeGameAdapter : IGameAdapter` (`src/DotSpark.Common/Game/IGameAdapter.cs`). `PhaseTimeline` is the one member
added after this table was written; it is listed with the stubs because it returns `null` today. This is the complete member list
Space Engineers must supply, with the implementation status for this iteration:

| Member | This iteration | Mechanism / reason |
|---|---|---|
| `Name` | implemented | `"Space Engineers"` (constant) |
| `Version` | implemented | the `Sandbox.Game` assembly carrying `MySandboxGame` (resolved from the session's own types, since `Assembly.GetEntryAssembly()` is the launcher) `AssemblyInformationalVersion`, falling back to `FileVersionInfo` of the game executable |
| `PlatformType` | implemented | `PlatformType.Server` when dedicated (`MyAPIGateway.Utilities.IsDedicated`), else `PlatformType.Client`; the dedicated launcher runs the plugin in both, so this must be runtime-decided, not compile-time |
| `KnownSources` | **stub** | planned: `IPluginContext.Plugins` (CringePlugins) mapped to `SourceEntry(meta.Name, meta.Version.ToString(), null, null, Builtin: false)`, plus Torch-side plugins discovered by scanning loaded assemblies whose `Location` sits under the game's `Plugins`/`Mods` directories; deterministic order (sorted by name) |
| `CurrentTick` | **stub** | `NotImplementedException` — SE exposes `MySandboxGame.Static.SimulationFrameCounter` and the update thread, but hooking the tick boundary so that a *dense* tick index is readable from the collector thread requires a Harmony patch on `MySandboxGame.Update` (Torch-style) that this iteration does not install |
| `LastTickDurationMs` | **stub** | same hook; without it there is no trustworthy per-tick duration on the collector thread |
| `TickCompleted` | **stub (event accessors throw)** | no tick hook exists; an event that never fires would silently produce `ticks = 0` window statistics. Both `add` and `remove` throw `NotImplementedException`, which is observable at subscribe time (see §5 for the collector's handling) |
| `PollWorldInfo()` | **stub** | SE world counts require a main-thread walk (`MyAPIGateway.Entities.GetEntities(List<IMyEntity>, Func<IMyEntity,bool>)`, `MySession.Static.Players.GetOnlinePlayers()`); calling that from the collector thread would raise the game's thread-affinity exception (`MySandboxGame.Static.UpdateThread` check). The eventual implementation queues a request onto the update thread and publishes an immutable snapshot from `Update()` |
| `PlayerCount` | **stub** | planned: `MySession.Static.Players.GetOnlinePlayers().Count` — main-thread-only, so it would be sampled inside `Update()` and cached, with the property returning the last cached value |
| `ServerConfigurations` | **stub** | planned: parse the dedicated server config (`SpaceEngineers-Dedicated.cfg`, XML) from the launcher-provided path, or the client's own config; keys are the XML element names, values the element text — the shape spark's `ServerConfigProvider` produces |
| `ExtraMetadata` | implemented | `dotspark.adapter`, `dotspark.platform`, `dotspark.game.version` (the game assembly version) and `dotspark.plugin.version`; the session adds its own keys (`dotspark.engine`, `dotspark.retainedWindows`, …), and §5 adds the channel provenance |
| `PhaseTimeline` | **stub (`null`)** | the tick timeline carrier. Planned: return an `IPhaseTimelineSource` whose phases are SE's tick phases (`Frame/Update`, `Update/Network`, `Update/Replication`, `Update/SessionComponents`, `Update/Gps`, `Physics`, `Scripts`) and whose spans come from Harmony prefix + **finally** exit hooks applied through the `harmony-rejit-prototype` runtime's managed ReJIT (`RequestPatch`). Returns `null` today, which the session reads as "no timeline" rather than as an error — the sampler and the ring are unaffected (design/12 §2) |
| `Dispose()` | implemented | idempotent; there are no host subscriptions to release yet |

Stub policy (this is the deliberate part, per `AGENTS.md`):

* `TickCompleted`'s accessors throw rather than store a handler: an event that never fires would silently
  produce `ticks = 0` window statistics. The throw is observable at subscribe time, which is where the
  capability is discovered — by `SeChannelAdapter` (§5), since the plugin is the only consumer.
* `KnownSources`, `PollWorldInfo()`, `PlayerCount` and `ServerConfigurations` are stubs too in this iteration:
  each one needs either a game-hook-free host read that has not been written yet or a main-thread walk, and a
  fabricated value would be worse than an explicit failure. §5 states what a session does with them meanwhile.
* A member that cannot be implemented correctly is a **hard stub** (`throw new NotImplementedException("...")`)
  with a message naming the missing hook. The stub *messages* are load-bearing: §5 copies them into the
  exported profile's metadata, so a profile says which channel was missing and what it needs.

## 5. Channel degradation (`SeChannelAdapter`)

`DotSpark.Common` may not assume an adapter is complete, but it reads adapter members synchronously at every stage:
the session constructor reads four of them through `SparkEnvironment.From`, `Start()` subscribes `TickCompleted`
*before* it opens the EventPipe session, and `Stop()`/`TakeSnapshot()` read the world and tick members on their way
to `FinalizeWindowStatistics`. A stubbed member therefore takes the whole session down rather than one channel —
measured: with `SeGameAdapter` as built, `new DotSparkSession(adapter, options)` throws `NotImplementedException`
from `KnownSources` before any channel exists.

The plugin contains that at its own seam instead of weakening the stubs. `SeChannelAdapter` (internal, in
`DotSpark.Se`) implements `IGameAdapter`, forwards to `SeGameAdapter`, probes every member once in its constructor
(so the table is complete even for a member a session never reads — `CurrentTick` is one today) and degrades a
member that still throws `NotImplementedException`:

| Member | Degraded value | Channel |
|---|---|---|
| `TickCompleted` | no-op event that never fires (the subscription must not abort `Start()`) | ticks |
| `CurrentTick` | `0` | ticks |
| `LastTickDurationMs` | `0` | ticks |
| `PollWorldInfo()` | `null` → no world counts, `metrics.world_info` omitted | world |
| `PlayerCount` | `0` | world |
| `ServerConfigurations` | empty map | server config |
| `KnownSources` | empty list → the viewer shows no plugin list | sources |
| `ExtraMetadata` | the adapter's own keys plus the channel table | provenance |

The returned value is a placeholder and the profile says so: every member's outcome is recorded in the adapter's
`ExtraMetadata` under `dotspark.channel.<member>` — `available`, or `unavailable: <ExceptionType>: <message>` where
the message is the stub's, naming the Space Engineers hook that has to be installed. `DotSparkSession` copies the
adapter's metadata into `extra_platform_metadata` of every artifact, so a snapshot taken in Space Engineers lists
exactly which channels were missing, e.g.

```
dotspark.channel.tickCompleted     = unavailable: NotImplementedException: TickCompleted requires the Space
                                     Engineers hook "MySandboxGame.Update tick counter (...)", which this
                                     iteration does not install
dotspark.channel.serverConfigurations = unavailable: NotImplementedException: ServerConfigurations requires ...
dotspark.channel.extraMetadata     = available
```

Rules of the seam:

* only the stub signature (`NotImplementedException`) is degraded; any other exception is a real defect and
  propagates into the entry-point guard (`LastError`) instead of being hidden;
* a degraded session still produces a complete profile of the channels that work — sampling, symbolication
  (rundown/perfmap), counters, GC polling and health never needed a game hook (design/09 §4);
* nothing is faked in the artifact: `WindowStatistics` for a session with no tick channel carries `ticks = 0` and no
  `tps`/`mspt` claim, `metrics.tps`/`metrics.tick_duration` are omitted (`design/01-collection.md`), and
  `number_of_ticks` is `0`. The metadata key, never the degraded value, is what reports the channel as missing;
* `Dispose()` is deliberately not forwarded: `DotSparkSession.Dispose()` disposes its adapter and the plugin shares
  one instance between its background and foreground sessions, so the adapter is owned by `Plugin.Dispose()`;
* the wrapper also keeps `PollWorldInfo()`'s contract from §4 ("no world" is a legitimate state): whether a future
  implementation returns `null` or throws, the session sees no world.

**Why the probe lives in the plugin, not in `DotSpark.Common`.** `design/01-collection.md` describes the
degradation contract as a collector concern, and long term that is where it belongs. It is a deliberate non-goal for
now: with a single real adapter, a probe in `Common` would be shape built for one caller, and the constructor path
(`SparkEnvironment.From` reads four members before any channel-init site exists) would still need a plugin-side
guard, so the class would move without removing this one. The justification for moving it is a **second real
`IGameAdapter`** — a second game, or a bench adapter exercised the same way — at which point the table becomes a
shared contract; until then it is one class and one table in the plugin, and the stub policy of §4 stays intact.

## 6. Configuration

Registered as `dotspark.json` in the launcher's config directory
(`ConfigHandler.RegisterConfig("dotspark", SeConfig.Default)` in `Init`; camelCase keys via the handler's
`JsonSerializerDefaults.Web` options, written with defaults and backed up when invalid, hot-reloadable). Values are
read when a session starts, so a reload applies to the next start. A host without a `ConfigHandler` is fine — the
plugin falls back to the same defaults.

| Key | Default | Meaning |
|---|---|---|
| `backgroundProfiler` | `true` | attach the ring profiler at session load; `false` means profiling only happens during a foreground run |
| `backgroundProfilerWindows` | `60` | retained history in 60 s windows (60 = one hour, spark's background retention); the ring never exceeds it |
| `backgroundProfilerPruneSeconds` | `60` | how often the retained history is pruned when nothing else rotates the ring |
| `foregroundProfilerIntervalMicros` | `4000` | sampling interval of a user-started foreground profile (`DotSparkOptions.IntervalMicros`); the ring keeps the 4 ms default |
| `sidecarEnabled` | `true` | attach the bundled NativeAOT profiler sidecar to the session (JIT method names, GC reasons) |

Artifacts always go to `<plugin directory>/dotspark`: snapshots are `dotspark-snapshot-<timestamp>.sparkprofile`,
foreground exports are `dotspark-<timestamp>.sparkprofile`/`.sparkhealth`, and the sidecar log and
`dotspark-trust.json` (viewer channel keys) live there too.

## 7. Launcher UI (not built yet)

No `IRenderComponent` ships in this iteration: a `SePanel` would hold the coordinator and the live service
directly (§3) — they are internal to this assembly — and the `IHandleInputPlugin` hotkey would drive the same
objects — that single control path is why the methods,
not the session, own the state machine. The planned shape, for the panel to implement:

| Control | Call |
|---|---|
| **Profile now** | `TakeProfile()` — writes a `.sparkprofile` of the retained history and keeps the ring rolling |
| **Start / stop** | `StartProfiler()` / `StopProfilerAndExport(out sampler, out health)` — the foreground run saves on stop |
| **Background off** | `StopBackgroundProfiler()` |
| **Live** | `StartLive()` — the viewer URL for the collecting session |
| **status line** | `Ring` (`windows/nodes/samples` of the retained history), `BackgroundRunning`/`ForegroundRunning`, `LastError`, and the `dotspark.channel.*` entries of a snapshot's metadata for the degraded channels |
| **Export heap** | ClrMD walk of the game process (doc 07); the consent gate and the measured pause belong to the panel |

`SePanel.OnFrame()` would run inside the ImGui frame and must not block: `TakeProfile`/`StopProfilerAndExport` write
files synchronously, so a panel has to run them on a background task and publish progress through a `volatile` field
the frame reads.

## 8. Packaging and deployment

| Step | Command | Note |
|---|---|---|
| Build | `dotnet build src/DotSpark.Se/DotSpark.Se.csproj -c Release` | works on Linux via `EnableWindowsTargeting` |
| Pack | `dotnet pack src/DotSpark.Se/DotSpark.Se.csproj -c Release -o artifacts` | requires `IsPackable=true` (§1.1) and produces `DotSpark.Se.<version>.nupkg` with `PackageType=CringePlugin` |
| Publish | `dotnet nuget push artifacts/DotSpark.Se.*.nupkg -s https://ng.zznty.ru/v3/index.json` | the launcher's feed; the same endpoint `NuGet.config` maps for `CringePlugins` |
| Install | launcher → plugin list → install `DotSpark.Se` | the loader reads `PluginMetadata.ReadFromEntrypoint`, resolves the single `IPlugin` type, builds a per-plugin Autofac scope, calls `Init` |
| Local dev | `dotnet build` + the launcher's local-plugin drop directory, or `RestoreAdditionalProjectSources=https://ng.zznty.ru/v3/index.json` as the template does | a local plugin has `Source = "Local"` |

The plugin package must not contain `CringePlugins.dll` (excluded via `ExcludeAssets="runtime;native"`) nor a
second copy of `DotSpark.Common`'s transitive native assets beyond what the managed dependencies need.

## 9. Failure modes

| Failure | Effect | Handling |
|---|---|---|
| Any exception escapes `Init`/`Update`/`Dispose` | `PluginWrapper` logs, notifies, and stops calling `Update()` for the session | the lifecycle entry points wrap their bodies and report through `LastError` instead of throwing |
| A lifecycle call happens on a host without the launcher's services, or before `Init` | nothing happens | `Init` degrades when `ConfigHandler`/`SeGameAdapter` cannot be resolved, and the session methods are no-ops while no adapter exists |
| The background profiler cannot start (EventPipe failure, stubbed channel) | no ring is attached, `LastError` names the reason | the plugin stays healthy; a foreground run (`StartProfiler`) is still possible, and §5 keeps a stubbed adapter from being the cause |
| An adapter member throws something other than the stub signature while a session is live | the call aborts (Common does not guard adapter calls) | it is a real defect and is not degraded: it surfaces in `LastError` on the entry point that triggered it (§5) |
| Two `IPlugin` types in the assembly | loader throws at discovery | exactly one plugin class; no test double in the shipping assembly |
| SE update changes `MySandboxGame`/`MySession` shape | stubs stay stubs (they throw), implemented members break at the reflection/API boundary | the implemented members are few by design; Torch/Harmony patches are the only place that binds to SE internals, and none are installed yet |
| A session is attached before a world is loaded | the session starts regardless; world counts are absent | §5 degrades `PollWorldInfo()` to "no world", which is the same state as the main menu: a legitimate state, not a failure |
| Heap walk while the game is ticking | gen2 GC + suspended threads → visible hitch | not built yet (§7); the consent gate and the measured pause belong to the panel |
| Plugin runs in the dedicated server without a UI | no panel exists to click | the lifecycle API is the only control path and needs no UI: `backgroundProfiler` attaches the ring at session load, `TakeProfile`/`StopProfilerAndExport` are callable from anywhere |
| Artifact directory not writable | export/snapshot fails | the path is returned empty and `LastError` carries the exception; the session keeps running |
| Windows and `DOTNET_PerfMapEnabled` | perfmap is Linux-only | `DotSparkSession.Start()` enables it only on `OperatingSystem.IsLinux()`; on Windows the sidecar is the JIT-name source |

## 10. Verification

The plugin assembly itself needs the launcher host and `net10.0-windows`, so it has no unit tests; the portable
half (`SeGameAdapter`, `SeChannelAdapter`, `SeConfig` — no `CringePlugins` reference) is smoke-testable directly:
compile those three files into a `net10.0` harness that references `DotSpark.Common`, drive a real
`DotSparkSession` against them and read the artifacts back. Measured that way for this iteration:

| Check | Result |
|---|---|
| stock `SeGameAdapter` + `new DotSparkSession(...)` | throws `NotImplementedException: KnownSources requires the Space Engineers hook ...` — the reason §5 exists |
| the same adapter behind `SeChannelAdapter` | session constructs and `Start()` succeeds |
| CPU-burning run (cap 2 windows, prune 1 s) | samples rose `7651 → 8606` across a snapshot, `RetainedWindowCount` stayed under the cap, `NodeCount` plateaued (`~800–1000`) instead of growing |
| `TakeSnapshot()` while collecting | wrote a 119–130 KiB `.sparkprofile`; collection continued afterwards (samples kept rising) |
| the snapshot as the viewer sees it | 4 threads, 817 frames, 1 window, `timeWindowStatistics` present for every id in `timeWindows` (0 missing) |
| provenance | all eight `dotspark.channel.*` keys present: `extraMetadata = available`, the seven stubbed members `unavailable: NotImplementedException: ...` naming their hook |
| stub contract | every stubbed member throws `NotImplementedException` naming `SeProfilerTargets`; `TickCompleted` throws on both `add` and `remove` |

Still manual (needs Windows + the launcher):

* `dotspark.json` is written with the §6 defaults and a reload applies to the next session start;
* the ring survives an hour of play without the node count growing (`Ring` stays flat, retained windows ≤ cap);
* `StartProfiler` → `StopProfilerAndExport` writes a `.sparkprofile` that opens in the viewer, and the background
  ring resumes after it;
* the profile's `extra_platform_metadata` shows the `dotspark.channel.*` entries above, i.e. `ticks: unavailable`
  is a stated fact rather than a fabricated zero.
