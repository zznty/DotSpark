namespace DotSpark.Se;

/// <summary>
/// Space Engineers hooks <see cref="SeGameAdapter"/> must bind to before its stubbed members can be
/// implemented. Plain strings so the launcher UI can surface the list without referencing game code.
/// </summary>
public static class SeProfilerTargets
{
    public const string TickCounter =
        "MySandboxGame.Update tick counter (SimulationFrameCounter + per-tick duration)";

    public const string WorldCensus =
        "MySandboxGame.Static.Invoke -> MyAPIGateway.Entities.GetEntities, MySession.Static.Players.GetOnlinePlayers, MySession.Static.VoxelMaps (players/entities/tile entities/chunks)";

    public const string ServerConfig =
        "MySession.Static.Settings / SpaceEngineers-Dedicated.cfg XML (server configuration)";

    public const string PluginRegistry =
        "game Plugins/Mods directory scan + IPluginContext.Plugins (mod/plugin attribution)";

    public static IReadOnlyList<string> All { get; } = Array.AsReadOnly<string>([
        TickCounter,
        WorldCensus,
        ServerConfig,
        PluginRegistry
    ]);
}
