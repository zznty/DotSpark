using System.Collections.Immutable;
using System.Diagnostics;
using System.Reflection;
using CringePlugins.Abstractions;
using DotSpark.Game;
using Sandbox;
using Sandbox.Engine.Physics;
using Sandbox.Game.Entities;
using Sandbox.Game.Multiplayer;
using VRage.Game;

namespace DotSpark.Se;

public sealed class SeGameAdapter : IGameAdapter
{
    private readonly IPluginContext _context;

    public SeGameAdapter(IPluginContext context)
    {
        _context = context;
        MySandboxGame.OnLateUpdate = OnFrameEnd;
    }

    private void OnFrameEnd()
    {
        CurrentTick++;
        var durationMs = Stopwatch.GetElapsedTime(MySandboxGame.m_lastFrameTimeStamp).TotalMilliseconds;
        TickCompleted?.Invoke(new(CurrentTick, LastTickDurationMs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        LastTickDurationMs = durationMs;
    }

    public string Name => "Space Engineers";

    public string Version => MyFinalBuildConstants.APP_VERSION.ToString();

    public PlatformType PlatformType => PlatformType.Server;

    public IReadOnlyList<SourceEntry> KnownSources =>
    [
        new("CringeLauncher", null, "CringeLauncher contributors", null, true),
        .. _context.Plugins.Values.Select(b =>
            new SourceEntry(b.Name, b.Version.ToString(), null, $"From {b.Source}", false))
    ];

    public long CurrentTick { get; private set; }

    public double LastTickDurationMs { get; private set; }

    public event Action<TickRecord>? TickCompleted;

    public WorldInfo? PollWorldInfo() => new()
    {
        Players = PlayerCount,
        Chunks = MyPhysics.Clusters?.GetClusters().Count ?? 0,
        Entities = MyEntities.GetEntities().Count,
        TileEntities = MyCubeGridGroups.Static?.Physical.Groups.Count ?? 0,
    };

    public int PlayerCount => Sync.Players.GetOnlineHumanPlayerCount();

    public IReadOnlyDictionary<string, string> ServerConfigurations => ImmutableDictionary<string, string>.Empty;

    public IReadOnlyDictionary<string, string> ExtraMetadata => new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["dotspark.adapter"] = Name,
        ["dotspark.platform"] = "server",
        ["dotspark.game.version"] = Version,
        ["dotspark.plugin.version"] = PluginVersion,
    };

    public void Dispose()
    {
    }

    private static string PluginVersion =>
        typeof(SeGameAdapter).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? string.Empty;
}
