using System.Collections.Immutable;
using System.Diagnostics;
using System.Reflection;
using CringePlugins.Abstractions;
using DotSpark.Game;
using Havok;
using Sandbox;
using Sandbox.Engine.Multiplayer;
using Sandbox.Engine.Physics;
using Sandbox.Game.Entities;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.World;
using VRage.Game;
using VRage.Network;
using VRageMath;

namespace DotSpark.Se;

public sealed class SeGameAdapter : IGameAdapter
{
    private readonly IPluginContext _context;

    internal SePhaseTimeline Timeline { get; } = new();

    public IPhaseTimelineSource? PhaseTimeline => Timeline;

    public SeGameAdapter(IPluginContext context)
    {
        _context = context;
        MySandboxGame.OnLateUpdate = OnFrameEnd;
    }

    private void OnFrameEnd()
    {
        CurrentTick++;
        // The tick duration is measured work, not wall inter-arrival: the loop sleeps to
        // hold the tick rate, and that pacing wait must not count towards MSPT.
        var endTime = DateTimeOffset.UtcNow;
        var body = Timeline.PublishTick(CurrentTick, endTime);
        TickCompleted?.Invoke(new(CurrentTick, LastTickDuration, endTime));
        LastTickDuration = body;
    }

    public string Name => "Space Engineers";

    public string Version => MyFinalBuildConstants.APP_VERSION.ToString();

    public PlatformType PlatformType => PlatformType.Server;

    public double GameTargetTps => 60;

    public double GameMaxIdealMspt => 1000.0 / 60;

    public IReadOnlyList<SourceEntry> KnownSources =>
    [
        new("CringeLauncher", null, "CringeLauncher contributors", null, true),
        .. _context.Plugins.Values.Select(b =>
            new SourceEntry(b.Name, b.Version.ToString(), null, $"From {b.Source}", false))
    ];

    public long CurrentTick { get; private set; }

    public TimeSpan LastTickDuration { get; private set; }

    public event Action<TickRecord>? TickCompleted;

    public WorldInfo? PollWorldInfo()
    {
        var types = new Dictionary<string, int>(StringComparer.Ordinal);
        var entities = MyEntities.GetEntities();
        var clusters = new Dictionary<HkWorld, ClusterBucket>();
        foreach (var entity in entities)
        {
            var name = entity.GetType().Name;
            types[name] = types.TryGetValue(name, out var count) ? count + 1 : 1;
            
            if ((entity.Physics as MyPhysicsBody)?.HavokWorld is not { } cluster)
                continue;
            
            clusters.GetValueOrNew(cluster).Add(entity.PositionComp.GetPosition(), entity.DebugName);
        }

        var chunks = new List<ChunkInfo>(clusters.Count);
        chunks.AddRange(clusters.Values.Select(bucket =>
            new ChunkInfo((int)bucket.Center.X, (int)bucket.Center.Z, bucket.Count, bucket.Types)));

        var packs = new List<DataPackInfo>();
        if (MySession.Static?.Mods is { } mods)
        {
            packs.AddRange(mods.Select(mod =>
                new DataPackInfo(string.IsNullOrEmpty(mod.FriendlyName) ? mod.Name ?? string.Empty : mod.FriendlyName,
                    string.Empty, string.IsNullOrEmpty(mod.PublishedServiceName) ? "local" : mod.PublishedServiceName,
                    false)));
        }

        return new WorldInfo(
            PlayerCount,
            entities.Count,
            MyCubeGridGroups.Static?.Physical.Groups.Count ?? 0,
            chunks.Count,
            types,
            packs,
            MySession.Static?.Name ?? string.Empty,
            chunks);
    }

    public int PlayerCount => Sync.Players.GetOnlineHumanPlayerCount();

    internal IReadOnlyDictionary<string, int> PollPings()
    {
        var pings = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (MyMultiplayer.Static.ReplicationLayer is not MyReplicationServer replication) return pings;
        
        replication.GetClientPings(out var raw);
        pings.EnsureCapacity(raw.Dictionary.Count);
        foreach (var (clientId, ms) in raw.Dictionary)
            pings[MyMultiplayer.Static.GetMemberName(clientId)] = ms;

        return pings;
    }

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

    private sealed class ClusterBucket
    {
        public Vector3D Total;
        public int Count;
        public readonly Dictionary<string, int> Types = new(StringComparer.Ordinal);

        public void Add(Vector3D position, string type)
        {
            Total += position;
            Count++;
            Types[type] = Types.TryGetValue(type, out var n) ? n + 1 : 1;
        }

        public Vector3D Center => Total / Count;
    }

    private static string PluginVersion =>
        typeof(SeGameAdapter).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? string.Empty;
}
