namespace DotSpark.Game;

/// <summary>Where a phase measurement comes from. A stacked band may only combine stopwatch- and profiler-event-derived
/// series; sampled shares are statistical and must never be summed with them (a GC pause would be charged to a component).</summary>
public enum PhaseKind
{
    /// <summary>Measured by a stopwatch around the phase (Harmony prefix/finally, or the host's own loop).</summary>
    Instrumented = 0,

    /// <summary>Derived from profiler/EventPipe events: GC pause, EE suspension. Process-wide, not a component.</summary>
    ProfilerEvent = 1,

    /// <summary>Wall time not accounted for by any phase or band (frame - sum of bands).</summary>
    Unaccounted = 2,

    /// <summary>Time the ticking thread spent waiting on parallel work it owns (join/lock).</summary>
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
    long EndUnixMs,
    double FrameMs,
    IReadOnlyList<(string PhasePath, double Ms)> Phases,
    IReadOnlyList<(string Band, double Ms)> Bands)
{
    public static TickPhaseSample Empty(long tick, long endUnixMs, double frameMs) =>
        new(tick, endUnixMs, frameMs, [], []);
}

/// <summary>Optional capability: a host that can measure per-phase time within a tick. Absent means no timeline; the sampler keeps working either way.</summary>
public interface IPhaseTimelineSource
{
    /// <summary>The phase tree, declaration order for stacking.</summary>
    IReadOnlyList<PhaseDefinition> Phases { get; }

    event Action<TickPhaseSample>? TickPhases;

    /// <summary>Per-method instrumentation outcome (`measurable`, `unsupported: <reason>`, `skipped: <reason>`).</summary>
    IReadOnlyDictionary<string, string> InstrumentationProvenance { get; }
}
