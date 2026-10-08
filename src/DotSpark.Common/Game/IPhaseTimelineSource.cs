namespace DotSpark.Game;

public enum PhaseKind
{
    Instrumented = 0,
    ProfilerEvent = 1,
    Unaccounted = 2,
    ParallelWait = 3
}

public readonly record struct PhaseDefinition(
    string Name,
    string? Parent,
    PhaseKind Kind,
    int Order,
    string ColorHex)
{
    public string Path => Parent is { Length: > 0 } parent ? $"{parent}/{Name}" : Name;
}

public readonly record struct TickPhaseSample(
    long Tick,
    DateTimeOffset End,
    TimeSpan FrameMs,
    IReadOnlyList<(string PhasePath, TimeSpan Time)> Phases,
    IReadOnlyList<(string Band, TimeSpan Time)> Bands)
{
    public static TickPhaseSample Empty(long tick, DateTimeOffset end, TimeSpan frame) =>
        new(tick, end, frame, [], []);
}

public interface IPhaseTimelineSource
{
    IReadOnlyList<PhaseDefinition> Phases { get; }

    event Action<TickPhaseSample>? TickPhases;

    IReadOnlyDictionary<string, string> InstrumentationProvenance { get; }
}
