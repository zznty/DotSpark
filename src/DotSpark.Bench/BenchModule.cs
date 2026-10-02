using System.Globalization;
using System.Reflection;
using DotSpark.Game;

namespace DotSpark.Bench;

/// <summary>The bench's game integration module: every value the collector reads is published by the tick
/// thread and read without locks (single writer, value-typed snapshots).</summary>
internal sealed class BenchModule : IGameAdapter
{
    private readonly SourceEntry[] _sources;
    private readonly Dictionary<string, string> _config;
    private readonly Dictionary<string, string> _metadata;
    private readonly TickPhaseTimeline _timeline = new();
    private long _tick;
    private long _lastDurationBits;
    private WorldInfo _world;
    private int _disposed;

    public BenchModule(BenchOptions options)
    {
        var assembly = typeof(BenchModule).Assembly;
        Version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString()
            ?? "0.0.0";
        _sources = [new SourceEntry("DotSpark.Bench", Version, null, "synthetic game benchmark", Builtin: true)];
        _config = new Dictionary<string, string>
        {
            ["level-name"] = "bench-world",
            ["view-distance"] = "10",
            ["simulation-distance"] = "6",
            ["max-players"] = "20",
            ["tick-rate"] = options.Tps.ToString(CultureInfo.InvariantCulture)
        };
        _metadata = new Dictionary<string, string>
        {
            ["scenario"] = options.Background ? "background" : options.Collect ? "self-profile" : "target",
            ["ticks"] = options.TicksSet ? options.Ticks.ToString(CultureInfo.InvariantCulture) : "unbounded",
            ["durationSeconds"] = options.DurationSet ? options.DurationSeconds.ToString(CultureInfo.InvariantCulture) : "default",
            ["tps"] = options.Tps.ToString(CultureInfo.InvariantCulture),
            ["entities"] = options.Entities.ToString(CultureInfo.InvariantCulture),
            ["stallEvery"] = options.StallEvery.ToString(CultureInfo.InvariantCulture),
            ["stallMs"] = options.StallMs.ToString(CultureInfo.InvariantCulture),
            ["gcPressureMb"] = options.GcPressureMb.ToString(CultureInfo.InvariantCulture),
            ["assembly"] = assembly.GetName().Name ?? "DotSpark.Bench"
        };
    }

    public string Name => "DotSpark.Bench";

    public string Version { get; }

    public PlatformType PlatformType => PlatformType.Application;

    public IReadOnlyList<SourceEntry> KnownSources => _sources;

    public long CurrentTick => Interlocked.Read(ref _tick);

    public double LastTickDurationMs => BitConverter.Int64BitsToDouble(Interlocked.Read(ref _lastDurationBits));

    public event Action<TickRecord>? TickCompleted;

    public WorldInfo? PollWorldInfo() => _world;

    public int PlayerCount => _world.Players;

    public IReadOnlyDictionary<string, string> ServerConfigurations => _config;

    public IReadOnlyDictionary<string, string> ExtraMetadata => _metadata;

    public IPhaseTimelineSource PhaseTimeline => _timeline;

    internal TickPhaseTimeline Timeline => _timeline;

    internal void PublishTick(long tick, double durationMs, long endUnixMs, in TickPhaseSample sample)
    {
        if (sample.Tick != tick || sample.EndUnixMs != endUnixMs || !sample.FrameMs.Equals(durationMs))
        {
            throw new InvalidOperationException(
                $"tick {tick}: phase sample (tick {sample.Tick}, end {sample.EndUnixMs}, frame {sample.FrameMs:F3} ms) " +
                $"does not match its tick record (tick {tick}, end {endUnixMs}, duration {durationMs:F3} ms)");
        }

        Interlocked.Exchange(ref _tick, tick);
        Interlocked.Exchange(ref _lastDurationBits, BitConverter.DoubleToInt64Bits(durationMs));
        TickCompleted?.Invoke(new TickRecord(tick, durationMs, endUnixMs));
        _timeline.Publish(sample);
    }

    internal void PublishWorld(WorldInfo info) => _world = info;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            TickCompleted = null;
        }
    }
}
