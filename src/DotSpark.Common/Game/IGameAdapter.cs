namespace DotSpark.Game;

public enum PlatformType
{
    Server = 0,
    Client = 1,
    Proxy = 2,
    Application = 3
}

public readonly record struct TickRecord(long Tick, TimeSpan Duration, DateTimeOffset EndTime);

public readonly record struct WorldInfo(
    int Players,
    int Entities,
    int TileEntities,
    int Chunks,
    IReadOnlyDictionary<string, int> EntityTypes,
    IReadOnlyList<DataPackInfo> DataPacks,
    string WorldName,
    IReadOnlyList<ChunkInfo> ChunkBreakdown);

public readonly record struct ChunkInfo(int X, int Z, int TotalEntities, IReadOnlyDictionary<string, int> EntityCounts);

public readonly record struct DataPackInfo(string Name, string Description, string Source, bool BuiltIn);

public interface IGameAdapter : IDisposable
{
    string Name { get; }

    string Version { get; }

    PlatformType PlatformType { get; }

    IReadOnlyList<SourceEntry> KnownSources { get; }

    long CurrentTick { get; }

    TimeSpan LastTickDuration { get; }

    double GameTargetTps => 0;

    double GameMaxIdealMspt => 0;

    event Action<TickRecord>? TickCompleted;

    WorldInfo? PollWorldInfo();

    int PlayerCount { get; }

    IReadOnlyDictionary<string, string> ServerConfigurations { get; }

    IReadOnlyDictionary<string, string> ExtraMetadata { get; }

    IPhaseTimelineSource? PhaseTimeline => null;
}

public readonly record struct SourceEntry(string Name, string? Version, string? Author, string? Description, bool Builtin);

public sealed class NullGameAdapter : IGameAdapter
{
    public static readonly NullGameAdapter Instance = new();

    public string Name => System.Diagnostics.Process.GetCurrentProcess().ProcessName;

    public string Version => string.Empty;

    public PlatformType PlatformType => PlatformType.Application;

    public IReadOnlyList<SourceEntry> KnownSources => [];

    public long CurrentTick => 0;

    public TimeSpan LastTickDuration => TimeSpan.Zero;

    public event Action<TickRecord>? TickCompleted
    {
        add { }
        remove { }
    }

    public WorldInfo? PollWorldInfo() => null;

    public int PlayerCount => 0;

    public IReadOnlyDictionary<string, string> ServerConfigurations => new Dictionary<string, string>();

    public IReadOnlyDictionary<string, string> ExtraMetadata => new Dictionary<string, string>();

    public void Dispose() { }
}
