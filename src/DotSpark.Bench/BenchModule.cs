using System.Globalization;
using System.Reflection;
using DotSpark.Game;

namespace DotSpark.Bench;

internal sealed class BenchModule : IGameAdapter
{
    private readonly SourceEntry[] _sources;
    private readonly Dictionary<string, string> _config;
    private readonly Dictionary<string, string> _metadata;
    private readonly TickPhaseTimeline _timeline = new();
    private long _tick;
    private long _lastDurationTicks;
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

    public TimeSpan LastTickDuration => TimeSpan.FromTicks(Interlocked.Read(ref _lastDurationTicks));

    public event Action<TickRecord>? TickCompleted;

    public WorldInfo? PollWorldInfo() => _world;

    public int PlayerCount => _world.Players;

    public IReadOnlyDictionary<string, string> ServerConfigurations => _config;

    public IReadOnlyDictionary<string, string> ExtraMetadata => _metadata;

    public IPhaseTimelineSource PhaseTimeline => _timeline;

    internal TickPhaseTimeline Timeline => _timeline;

    internal void PublishTick(long tick, TimeSpan duration, DateTimeOffset endTime, in TickPhaseSample sample)
    {
        if (sample.Tick != tick || sample.End != endTime || !sample.FrameMs.Equals(duration))
        {
            throw new InvalidOperationException(
                $"tick {tick}: phase sample (tick {sample.Tick}, end {sample.End}, frame {sample.FrameMs}) " +
                $"does not match its tick record (tick {tick}, end {endTime}, duration {duration})");
        }

        Interlocked.Exchange(ref _tick, tick);
        Interlocked.Exchange(ref _lastDurationTicks, duration.Ticks);
        TickCompleted?.Invoke(new TickRecord(tick, duration, endTime));
        _timeline.Publish(sample);
    }

    internal void PublishWorld(WorldInfo info) => _world = info;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
            TickCompleted = null;
    }
}
