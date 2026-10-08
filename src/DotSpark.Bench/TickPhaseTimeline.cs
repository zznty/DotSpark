using System.Diagnostics;
using DotSpark.Game;

namespace DotSpark.Bench;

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

    internal static TickPhaseSample Create(long tick, DateTimeOffset endTime, in PhaseSpans spans)
    {
        var frame = Stopwatch.GetElapsedTime(spans.TickStart, spans.TickEnd);
        var wait = Stopwatch.GetElapsedTime(spans.WaitStart, spans.WaitEnd);

        var phases = new (string PhasePath, TimeSpan Time)[Paths.Length];
        phases[0] = (Paths[0], NonNegative(frame - wait));
        phases[1] = (Paths[1], NonNegative(Span(spans.UpdateStart, spans.UpdateEnd) - wait));
        phases[2] = (Paths[2], Span(spans.PhysicsStart, spans.PhysicsEnd));
        phases[3] = (Paths[3], Span(spans.ScriptsStart, spans.ScriptsEnd));
        phases[4] = (Paths[4], NonNegative(Span(spans.NetworkStart, spans.NetworkEnd) - wait));

        var bands = new (string Band, TimeSpan Time)[] { (ParallelWaitBand, wait) };
        return new TickPhaseSample(tick, endTime, frame, phases, bands);
    }

    internal void Publish(in TickPhaseSample sample) => TickPhases?.Invoke(sample);

    private static TimeSpan Span(long start, long end) => Stopwatch.GetElapsedTime(start, end);

    // Below zero is only reachable through rounding of a full subtraction; stopwatch deltas cannot go backwards.
    private static TimeSpan NonNegative(TimeSpan value) => value > TimeSpan.Zero ? value : TimeSpan.Zero;
}
