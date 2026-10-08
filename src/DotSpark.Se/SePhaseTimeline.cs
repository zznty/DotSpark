using System.Collections.Immutable;
using System.Diagnostics;
using DotSpark.Game;

namespace DotSpark.Se;

internal sealed class SePhaseTimeline : IPhaseTimelineSource
{
    internal const int DetailCap = 64;
    private const int TotalsCap = 256;

    private static readonly PhaseDefinition[] Tree =
    [
        new("Frame", null, PhaseKind.Instrumented, 0, "#4c78a8"),
        new("Update", "Frame", PhaseKind.Instrumented, 1, "#f58518"),
        new("Replication", "Frame/Update", PhaseKind.Instrumented, 2, "#72b7b2"),
        new("SessionComponents", "Frame/Update", PhaseKind.Instrumented, 3, "#54a24b"),
        new("Scripts", "Frame/Update", PhaseKind.Instrumented, 4, "#e45756"),
        new("Plugins", "Frame", PhaseKind.Instrumented, 5, "#eeca3b"),
    ];

    private readonly Dictionary<string, long> _componentTick = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _componentTotals = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _scriptTick = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _scriptTotals = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _pluginTick = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _pluginTotals = new(StringComparer.Ordinal);

    private long _dispatchTicks;
    private long _replicationTicks;
    private long _scriptTicks;
    private long _waitTicks;
    private long _pluginTicks;

    public IReadOnlyList<PhaseDefinition> Phases => Tree;

    public event Action<TickPhaseSample>? TickPhases;

    public IReadOnlyDictionary<string, string> InstrumentationProvenance => ImmutableDictionary<string, string>.Empty;

    // Runtime aggregation switch, not config: per-item spans always accumulate, this only
    // gates whether the top detail series are emitted into ticks. Flippable mid-run.
    public bool DetailEnabled { get; set; }

    internal void AddDispatch(long ticks) => _dispatchTicks += ticks;

    internal void AddWait(long ticks) => _waitTicks += ticks;

    internal void AddReplication(long ticks) => _replicationTicks += ticks;

    internal void AddComponent(string name, long ticks) =>
        Track(_componentTick, _componentTotals, name, ticks);

    internal void AddScript(string name, long ticks) =>
        Track(_scriptTick, _scriptTotals, name, ticks);

    internal void AddPlugin(string name, long ticks)
    {
        _pluginTicks += ticks;
        Track(_pluginTick, _pluginTotals, name, ticks);
    }

    // Per-tick spans always recorded; cumulative totals feed the top-64 ranking. Names below
    // the floor in a full table are folded into the parent aggregate (still counted there).
    private static bool Track(Dictionary<string, long> tick, Dictionary<string, long> totals, string name, long ticks)
    {
        if (totals.TryGetValue(name, out var total))
        {
            totals[name] = total + ticks;
        }
        else if (totals.Count < TotalsCap || EvictMin(totals, ticks))
        {
            totals[name] = ticks;
        }
        else
        {
            return false;
        }

        tick[name] = tick.TryGetValue(name, out var current) ? current + ticks : ticks;
        return true;
    }

    private static bool EvictMin(Dictionary<string, long> totals, long floor)
    {
        string? min = null;
        var minValue = long.MaxValue;
        foreach (var (name, total) in totals)
            if (total < minValue)
            {
                minValue = total;
                min = name;
            }

        if (min is null || floor <= minValue)
            return false;

        totals.Remove(min);
        return true;
    }

    // Stopwatch deltas are in Stopwatch.Frequency units, never 100 ns TimeSpan ticks:
    // TimeSpan.FromTicks would inflate everything 10x on Linux (1 GHz) while looking
    // right on Windows (10 MHz). The frame body is measured work only: pacing sleep
    // that holds the tick rate belongs to idle, never to MSPT.
    internal TimeSpan PublishTick(long tick, DateTimeOffset endTime)
    {
        // The tick thread joins Havok workers inside the dispatch, so the wait is wall time,
        // not work: carved out of every enclosing span and reported as a band, never stacked.
        var wait = Elapsed(_waitTicks);
        var dispatch = Elapsed(_dispatchTicks);
        var replication = Math.Min(Elapsed(_replicationTicks), dispatch);
        var scripts = Math.Min(Elapsed(_scriptTicks), dispatch);
        var plugins = Elapsed(_pluginTicks);
        var update = Math.NonNegative(dispatch - wait);
        var body = update + plugins;
        var phases = new List<(string PhasePath, TimeSpan Time)>(6 + 3 * DetailCap)
        {
            ("Frame", body),
            ("Frame/Update", update),
            ("Frame/Update/Replication", replication),
            ("Frame/Update/SessionComponents", Math.NonNegative(update - replication - scripts)),
            ("Frame/Update/Scripts", scripts),
            ("Frame/Plugins", plugins),
        };

        if (DetailEnabled)
        {
            TopChildren(_componentTick, _componentTotals, "Frame/Update/SessionComponents", phases);
            TopChildren(_scriptTick, _scriptTotals, "Frame/Update/Scripts", phases);
            TopChildren(_pluginTick, _pluginTotals, "Frame/Plugins", phases);
        }

        TickPhases?.Invoke(new TickPhaseSample(tick, endTime, body, phases,
            [("parallel_wait", wait)]));

        _dispatchTicks = 0;
        _replicationTicks = 0;
        _scriptTicks = 0;
        _waitTicks = 0;
        _pluginTicks = 0;
        _componentTick.Clear();
        _scriptTick.Clear();
        _pluginTick.Clear();
        return body;
    }

    private static void TopChildren(
        Dictionary<string, long> tick,
        Dictionary<string, long> totals,
        string parent,
        List<(string PhasePath, TimeSpan Time)> phases)
    {
        foreach (var name in totals
                     .OrderByDescending(static kv => kv.Value)
                     .ThenBy(static kv => kv.Key, StringComparer.Ordinal)
                     .Take(DetailCap)
                     .Select(static kv => kv.Key))
        {
            tick.TryGetValue(name, out var ticks);
            phases.Add(($"{parent}/{name}", Elapsed(ticks)));
        }
    }

    private static TimeSpan Elapsed(long stopwatchTicks) =>
        TimeSpan.FromSeconds((double)stopwatchTicks / Stopwatch.Frequency);
}

public static class Extensions
{
    extension(Math)
    {
        public static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;
        public static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;
        public static TimeSpan NonNegative(TimeSpan a) => a > TimeSpan.Zero ? a : TimeSpan.Zero;
    }
}
