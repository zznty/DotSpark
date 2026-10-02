# 09 — Space Engineers integration (`DotSpark.Se`)

`DotSpark.Se` is the CringePlugin that hosts DotSpark inside Space Engineers. It owns **no** collection logic:
it implements `IGameAdapter`, drives the collector host, and exposes start/stop/export through the launcher.

Existing scaffold: `src/DotSpark.Se/DotSpark.Se.csproj` (`net10.0-windows`, `win-x64`,
`EnableWindowsTargeting`, `EnableDynamicLoading`, `PackageType=CringePlugin`, `IsPackable=false`,
`PackageReference CringePlugins` with `ExcludeAssets="runtime;native"`,
`PackageReference CringePlugins.MSBuild PrivateAssets="All"`, `ProjectReference DotSpark.Common`).
No source files exist yet.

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
| `IsPackable` | **must become `true`** for installability | the template plugin (`CringePlugins.Templates/.../Plugin/$projectName$.csproj`) is packable and carries `PackageId`, `Title`, `Description`, `PackageIcon`; the launcher's package list is fed by nupkgs. The scaffold's `false` means "builds, not installable" |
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

## 3. Plugin composition

```
src/DotSpark.Se/
  Plugin.cs          SePlugin : IPluginWithServices, IHandleInputPlugin   (the single IPlugin type)
  SeGameAdapter.cs   IGameAdapter implementation
  SeConfig.cs        config POCO + Default
  SeCollectorHost.cs owns the collection session: start/stop/export, adapter wiring
  SePanel.cs         IRenderComponent: ImGui controls (start/stop/export/status)
```

`SePlugin`:

* `RegisterServices(services)`: `services.AddSingleton<SeConfig>? no (config comes from ConfigHandler)`,
  `services.AddSingleton<SeGameAdapter>()`, `services.AddSingleton<SeCollectorHost>()`,
  `services.AddSingleton<SePanel>()`.
* `Init(IPluginContext context)`: resolve `ConfigHandler` → `RegisterConfig<SeConfig>("dotspark", SeConfig.Default)`;
  resolve `SeGameAdapter` + `SeCollectorHost`; resolve `RenderHandler` → `RegisterComponent(sePanel)`;
  build the `DotSparkOptions` from config; if `AutoStart` and the game is already at a session, start collection.
* `Update()`: pump the collector host (`Host.Tick()` — non-blocking: drain the tick queue, flush window stats,
  publish live stats every 10 s when the viewer socket is open). Never throws: the body is wrapped in a
  `try/catch` that logs and disables the feature instead of propagating (a thrown exception would
  permanently brick the plugin per §2).
* `HandleInput()`: hotkey toggles collection (`SeConfig.Hotkey`, default `Ctrl+Shift+P`); reads the SE input
  API and is a no-op when the hotkey is not pressed.
* `Dispose()`: `Host.StopAndExport()` (best effort, bounded by 5 s), unregister the render component, dispose
  the adapter.

## 4. `SeGameAdapter`

`SeGameAdapter : IGameAdapter` (`src/DotSpark.Common/Game/IGameAdapter.cs`). This is the complete member list
Space Engineers must supply, with the implementation status for this iteration:

| Member | This iteration | Mechanism / reason |
|---|---|---|
| `Name` | implemented | `"Space Engineers"` (constant) |
| `Version` | implemented | the `Sandbox.Game` assembly carrying `MySandboxGame` (resolved from the session's own types, since `Assembly.GetEntryAssembly()` is the launcher) `AssemblyInformationalVersion`, falling back to `FileVersionInfo` of the game executable |
| `PlatformType` | implemented | `PlatformType.Server` when dedicated (`MyAPIGateway.Utilities.IsDedicated`), else `PlatformType.Client`; the dedicated launcher runs the plugin in both, so this must be runtime-decided, not compile-time |
| `KnownSources` | implemented | `IPluginContext.Plugins` (CringePlugins) mapped to `SourceEntry(meta.Name, meta.Version.ToString(), null, null, Builtin: false)`; plus Torch-side plugins discovered by scanning loaded assemblies whose `Location` sits under the game's `Plugins`/`Mods` directories. Deterministic order (sorted by name) |
| `CurrentTick` | **stub** | `NotImplementedException` — SE exposes `MySandboxGame.Static.SimulationFrameCounter` and the update thread, but hooking the tick boundary so that a *dense* tick index is readable from the collector thread requires a Harmony patch on `MySandboxGame.Update` (Torch-style) that this iteration does not install |
| `LastTickDurationMs` | **stub** | same hook; without it there is no trustworthy per-tick duration on the collector thread |
| `TickCompleted` | **stub (event accessors throw)** | no tick hook exists; an event that never fires would silently produce `ticks = 0` window statistics. Both `add` and `remove` throw `NotImplementedException`, which is observable at subscribe time (see §5 for the collector's handling) |
| `PollWorldInfo()` | **stub** | SE world counts require a main-thread walk (`MyAPIGateway.Entities.GetEntities(List<IMyEntity>, Func<IMyEntity,bool>)`, `MySession.Static.Players.GetOnlinePlayers()`); calling that from the collector thread would raise the game's thread-affinity exception (`MySandboxGame.Static.UpdateThread` check). The eventual implementation queues a request onto the update thread and publishes an immutable snapshot from `Update()` |
| `PlayerCount` | implemented (cheap path) | `MySession.Static.Players.GetOnlinePlayers().Count` — already main-thread-only, so it is sampled inside `Update()` and cached; the property returns the last cached value |
| `ServerConfigurations` | implemented | parse the dedicated server config (`SpaceEngineers-Dedicated.cfg`, XML) from the launcher-provided path; when running as a client, expose the client's own config path. Keys are the XML element names, values are the element text — the same shape spark's `ServerConfigProvider` produces |
| `ExtraMetadata` | implemented | `dotspark.plugin.version`, `dotspark.game.dedicated`, `dotspark.torch` (present/absent), `dotspark.synthetic` (mirrors doc 07 §2.5) |
| `Dispose()` | implemented | unsubscribes from hosts, drops caches |

Stub policy (this is the deliberate part, per `AGENTS.md`):

* A member that cannot be implemented correctly is a **hard stub** (`throw new NotImplementedException("...")`)
  with a message naming the missing hook, never a plausible-looking zero or a fabricated value. A `0` tick
  count would silently produce a profile whose window statistics claim "no ticks", which is worse than an
  explicit failure.
* `TickCompleted`'s accessors throw rather than store a handler: the collector's subscribe step is where the
  capability must be discovered (`design/01-collection.md`), and a subscription that cannot be served should
  fail loudly once, not silently forever.
* `PlayerCount` and `ServerConfigurations` are implemented because they are useful without the tick hook and
  do not need a Harmony patch.
* `PollWorldInfo()` returns `null` instead of throwing when the world is not loaded yet (main menu, loading
  screen): "no world" is a legitimate state, not a missing feature.

## 5. Collector-side capability handling

`DotSpark.Common` may not assume an adapter is complete. The rule (owned by `design/01-collection.md`, relied
on here):

| Probe | Outcome |
|---|---|
| `TickCompleted += handler` throws `NotImplementedException` | the tick channel is disabled for the session; `WindowStatistics.ticks = 0`, `tps`/`mspt` are written as `-1`, `metrics.tps`/`metrics.tick_duration` are omitted, `number_of_ticks = 0` |
| `CurrentTick` throws | same |
| `PollWorldInfo()` returns `null` | world fields (`players`/`entities`/`tile_entities`/`chunks`) written as `-1`; `metrics.world_info` omitted |
| `KnownSources` empty | `sources` map empty; the viewer shows no plugin list |
| `ServerConfigurations`/`ExtraMetadata` throw | treated as empty maps, one warning line in the CLI output |

No probe may throw out of the collection loop: `NotImplementedException` from the adapter is caught at the
channel-init site, recorded as `channel.tick = unavailable`, and the collector continues with the remaining
channels (sampling, perfmap/rundown symbolication, counters, GC polling, health). This is the same
degradation contract as a missing perfmap file (doc 04 §9) — a partial profile is worth producing; a crash
inside a game is not.

## 6. Configuration

Registered as `dotspark.json` next to the launcher's other configs
(`ConfigHandler.RegisterConfig<SeConfig>("dotspark", SeConfig.Default)`, reloadable while running).

| Key | Default | Meaning |
|---|---|---|
| `Enabled` | `true` | master switch; when false the plugin loads but does nothing |
| `AutoStart` | `false` | start collection when a session begins |
| `IntervalMicros` | `4000` | sampling interval (`DotSparkOptions.IntervalMicros`) |
| `OutputDirectory` | `<launcher>/dotspark` | artifact output |
| `LiveUpload` | `true` | open a bytesocks channel and upload profiles via bytebin |
| `BytebinUrl` / `BytesocksHost` / `ViewerUrl` | the `DotSparkOptions` defaults | relay endpoints |
| `HeapOnExport` | `false` | collect a `.sparkheap` alongside the profile (submits to the doc 07 §1.4 consent gate: the panel asks for confirmation) |
| `EnableProfilerSidecar` | `true` | use `DotSpark.Profiler` for startup-attached JIT names and GC reasons |
| `EnablePerfMap` | `false` | Linux-only; on Windows the sidecar is the JIT-name source, so the default is off |
| `Grouping` | `ByPool` | `ThreadGrouping` |
| `OnlyTicksOverMs` | `-1` | ticked aggregation threshold once the tick hook lands |
| `Hotkey` | `Ctrl+Shift+P` | start/stop toggle |

## 7. Launcher UI: start, stop, export

`SePanel : IRenderComponent` (registered through `RenderHandler.RegisterComponent`) renders inside the
launcher's ImGui frame; it is the whole UI surface for this iteration:

| Control | Action |
|---|---|
| **Start** | `SeCollectorHost.Start()`: build `SparkEnvironment.From(adapter, options)`, construct the chain (doc 04 §3), open the channels that probe as available (§5), optionally `ViewerSocket` (doc 06) |
| **Stop & save** | `StopAndExport()`: stop channels, build `SamplerData`/`HealthData`, write `.sparkprofile`/`.sparkhealth` into `OutputDirectory`, optionally upload through bytebin and print/open the viewer URL |
| **Export heap** | `HEAP` button; asks for confirmation (blocking gen2 GC + heap walk, doc 07 §1.4), then ClrMD-walks the game process and writes `.sparkheap` |
| **status line** | pid, elapsed time, ticks (or `ticks: unavailable`), sample count, bytes of the last payload, live-socket state (`untrusted`/`trusted`/closed) |
| **Open folder** | `Process.Start` on `OutputDirectory` (must not block the ImGui frame: fire and forget) |

`SePanel.OnFrame()` never blocks: export runs on a background task and publishes progress through a
`volatile` state field the frame reads. The heap consent prompt is the only modal interaction.

The `IHandleInputPlugin` hotkey path calls the same `Start`/`StopAndExport` methods, so the UI and the hotkey
cannot drift.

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
| Any exception escapes `Init`/`Update`/`Dispose`/`HandleInput` | `PluginWrapper` logs, notifies, and stops calling `Update()` for the session | all four entry points wrap their bodies; internal failures disable the feature, not the plugin |
| Two `IPlugin` types in the assembly | loader throws at discovery | exactly one plugin class; no test double in the shipping assembly |
| SE update changes `MySandboxGame`/`MySession` shape | stubs stay stubs (they throw), implemented members break at the reflection/API boundary | the implemented members are few by design; Torch/Harmony patches are the only place that binds to SE internals, and none are installed yet |
| Collection started before the world is loaded | world counts `null`, `PlayerCount = 0` | `PollWorldInfo()` returns `null`; start is gated on `MyAPIGateway.Session is not null` |
| Heap walk while the game is ticking | gen2 GC + suspended threads → visible hitch | consent gate; the pause is measured and recorded in `extra_platform_metadata["dotspark.heap.pause_ms"]` |
| Plugin runs in the dedicated server without a UI | `RenderHandler` still exists (headless ImGui), panel renders nowhere | start/stop still work through config `AutoStart` + hotkey; the panel must not be the only control path |
| Artifact directory not writable | export fails | error surfaced in the panel + log; the session keeps running |
| Windows: `EnablePerfMap` | perfmap is Linux-only | `EnablePerfMap` defaults to `false` in `SeConfig`; the sidecar is the JIT-name source |

## 10. Verification

Unit-testable without SE (in `test/DotSpark.Tests`):

* `SeGameAdapter` with a fake host: `KnownSources` mapping from a synthetic `ImmutableDictionary<string,PluginMetadata>`
  (order deterministic, `Builtin = false`), `ExtraMetadata` contents, `ServerConfigurations` parse from a
  fixture cfg.
* Stub contract: invoking each stubbed member throws `NotImplementedException`; `PollWorldInfo()` returns
  `null` when no world is loaded; `TickCompleted += null` still throws.
* Collector degradation: a collector session driven with an adapter whose tick channel throws still produces
  a valid `SamplerData` with `ticks = 0` and no `metrics.tps` (doc 11 asserts the same on the bench).

Manual smoke (documented, not automated here): load the plugin in the launcher on Windows → plugin appears in
the list with version `Title`/`Version` → panel renders → Start/Stop writes a `.sparkprofile` that opens in
the viewer → `ticks: unavailable` is shown instead of a fabricated tick count.
