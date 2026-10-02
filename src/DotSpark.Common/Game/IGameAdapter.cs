namespace DotSpark.Game;

public enum PlatformType
{
    Server = 0,
    Client = 1,
    Proxy = 2,
    Application = 3
}

public readonly record struct TickRecord(long Tick, double DurationMs, long EndUnixMs);

public readonly record struct WorldInfo(int Players, int Entities, int TileEntities, int Chunks);

/// <summary>
/// Host-side contract: the only place game-specific knowledge enters DotSpark. Everything the
/// collector cannot know by itself (ticks, world counts, sources, server config) is asked here.
/// </summary>
public interface IGameAdapter : IDisposable
{
    string Name { get; }

    string Version { get; }

    PlatformType PlatformType { get; }

    /// <summary>Plugin/mod/assembly attribution shown in the viewer's metadata panel.</summary>
    IReadOnlyList<SourceEntry> KnownSources { get; }

    long CurrentTick { get; }

    double LastTickDurationMs { get; }

    event Action<TickRecord>? TickCompleted;

    WorldInfo? PollWorldInfo();

    int PlayerCount { get; }

    IReadOnlyDictionary<string, string> ServerConfigurations { get; }

    IReadOnlyDictionary<string, string> ExtraMetadata { get; }
}

public readonly record struct SourceEntry(string Name, string? Version, string? Author, string? Description, bool Builtin);

/// <summary>Adapter for hosts that have no game semantics (plain .NET apps, tests).</summary>
public sealed class NullGameAdapter : IGameAdapter
{
    public static readonly NullGameAdapter Instance = new();

    public string Name => System.Diagnostics.Process.GetCurrentProcess().ProcessName;

    public string Version => string.Empty;

    public PlatformType PlatformType => PlatformType.Application;

    public IReadOnlyList<SourceEntry> KnownSources => [];

    public long CurrentTick => 0;

    public double LastTickDurationMs => 0;

    public event Action<TickRecord>? TickCompleted
    {
        add { }
        remove { }
    }

    public WorldInfo? PollWorldInfo() => null;

    public int PlayerCount => 0;

    public IReadOnlyDictionary<string, string> ServerConfigurations => new Dictionary<string, string>();

    public IReadOnlyDictionary<string, string> ExtraMetadata => new Dictionary<string, string>();

    public void Dispose()
    {
    }
}
