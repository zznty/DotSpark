using System.Diagnostics;
using DotSpark.Game;

namespace DotSpark.Bench;

/// <summary>Raw stopwatch spans of one tick, recorded on the ticking thread by <see cref="Server"/> and converted once the tick ends.</summary>
internal struct PhaseSpans
{
    public long TickStart;
    public long TickEnd;
    public long UpdateStart;
    public long UpdateEnd;
    public long PhysicsStart;
    public long PhysicsEnd;
    public long ScriptsStart;
    public long ScriptsEnd;
    public long NetworkStart;
    public long NetworkEnd;
    public long WaitStart;
    public long WaitEnd;
}

/// <summary>The bench's tick timeline: one tick's phases, measured with <c>Stopwatch.GetTimestamp()</c> on the ticking thread and published once per completed tick.</summary>
/// <remarks>Phases are wall-clock and inclusive of their children; the <c>parallel_wait</c> band (the pool-burst
/// join gap) is carved out of every phase containing it, so a tick satisfies
/// <c>FrameMs == sum(top-level phases) + sum(bands)</c>; GC/EE pauses are host-derived bands.</remarks>
internal sealed class TickPhaseTimeline : IPhaseTimelineSource
{
    internal const string ParallelWaitBand = "parallel_wait";

    private const string FramePath = "Frame";
    private const string UpdatePath = "Frame/Update";
    private const string PhysicsPath = "Frame/Update/Physics";
    private const string ScriptsPath = "Frame/Update/Scripts";
    private const string NetworkPath = "Frame/Update/Network";

    private static readonly string[] Paths = [FramePath, UpdatePath, PhysicsPath, ScriptsPath, NetworkPath];

    private static readonly PhaseDefinition[] Tree =
    [
        new("Frame", null, PhaseKind.Instrumented, 0, "#4c78a8"),
        new("Update", FramePath, PhaseKind.Instrumented, 1, "#f58518"),
        new("Physics", UpdatePath, PhaseKind.Instrumented, 2, "#54a24b"),
        new("Scripts", UpdatePath, PhaseKind.Instrumented, 3, "#e45756"),
        new("Network", UpdatePath, PhaseKind.Instrumented, 4, "#72b7b2")
    ];

    private static readonly Dictionary<string, string> Provenance = new(StringComparer.Ordinal)
    {
        [FramePath] = "instrumented: Server.Run stopwatch around the tick body (parallel_wait carved out)",
        [UpdatePath] = "instrumented: Server.Workload stopwatch around the world update",
        [PhysicsPath] = "instrumented: Server.Workload stopwatch around integrate + spatial hash + collisions",
        [ScriptsPath] = "instrumented: Server.Workload stopwatch around report/GC-pressure/stall work",
        [NetworkPath] = "instrumented: Server.Workload stopwatch around the thread-pool burst (parallel_wait carved out)"
    };

    public IReadOnlyList<PhaseDefinition> Phases => Tree;

    public event Action<TickPhaseSample>? TickPhases;

    public IReadOnlyDictionary<string, string> InstrumentationProvenance => Provenance;

    /// <summary>Converts raw spans into the tick's sample — the only place ms conversion and band carving happen (the vector follows <c>Paths</c>' order).</summary>
    internal static TickPhaseSample Create(long tick, long endUnixMs, in PhaseSpans spans)
    {
        var frameMs = Ms(spans.TickEnd - spans.TickStart);
        var waitMs = Ms(spans.WaitEnd - spans.WaitStart);

        var phases = new (string PhasePath, double Ms)[Paths.Length];
        phases[0] = (Paths[0], NonNegative(frameMs - waitMs));
        phases[1] = (Paths[1], NonNegative(Ms(spans.UpdateEnd - spans.UpdateStart) - waitMs));
        phases[2] = (Paths[2], Ms(spans.PhysicsEnd - spans.PhysicsStart));
        phases[3] = (Paths[3], Ms(spans.ScriptsEnd - spans.ScriptsStart));
        phases[4] = (Paths[4], NonNegative(Ms(spans.NetworkEnd - spans.NetworkStart) - waitMs));

        var bands = new (string Band, double Ms)[] { (ParallelWaitBand, waitMs) };
        return new TickPhaseSample(tick, endUnixMs, frameMs, phases, bands);
    }

    internal void Publish(in TickPhaseSample sample) => TickPhases?.Invoke(sample);

    private static double Ms(long stopwatchTicks) => stopwatchTicks * 1000.0 / Stopwatch.Frequency;

    // Below zero is only reachable through rounding of a full subtraction; stopwatch deltas cannot go backwards.
    private static double NonNegative(double value) => value > 0 ? value : 0;
}
