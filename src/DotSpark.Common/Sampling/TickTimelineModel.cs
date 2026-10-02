using DotSpark.Game;
using DotSpark.Spark.Proto;

namespace DotSpark.Sampling;

/// <summary>Per-tick stacked breakdown: host-raised wall-clock phases plus the process-wide bands (GC pause, EE
/// suspension) that must never be charged to a component. Residual <c>frame − Σtop-level phases − Σbands</c> is
/// computed and reported per tick, never smoothed; a residual over tolerance is recorded as a violation.</summary>
public sealed class TickTimelineModel
{
    private readonly object _lock = new();
    private readonly List<(long Start, long End, string Name, PhaseKind Kind)> _bands = [];
    private readonly List<long> _tickEnds = [];
    private readonly List<double> _frameMs = [];
    private readonly List<double> _residualMs = [];
    private readonly List<double> _idleMs = [];
    private readonly List<double[]> _values = [];
    private readonly List<long> _violationOrdinals = [];
    private readonly List<string> _seriesNames = [];
    private readonly List<string> _seriesParents = [];
    private readonly List<PhaseKind> _seriesKinds = [];
    private readonly Dictionary<string, int> _seriesIndex = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PhaseRing> _phaseRings = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PhaseRing> _bandRings = new(StringComparer.Ordinal);

    private long _totalTicks;
    private long _previousTickEndUnixMs;

    public TickTimelineModel(int maxTicks, double toleranceMs = 0.5)
    {
        MaxTicks = Math.Max(16, maxTicks);
        ToleranceMs = toleranceMs;
    }

    public int MaxTicks { get; }

    public double ToleranceMs { get; }

    public IReadOnlyList<PhaseDefinition> Phases { get; private set; } = [];

    public long TickCount
    {
        get
        {
            lock (_lock)
            {
                return _tickEnds.Count;
            }
        }
    }

    public long ViolationCount
    {
        get
        {
            lock (_lock)
            {
                return _violationOrdinals.Count;
            }
        }
    }

    public double WorstResidualMs { get; private set; }

    /// <summary>Worst negative residual: phases/bands claiming more than the body (double counting).</summary>
    public double WorstOveraccountMs { get; private set; }

    public bool HasData
    {
        get
        {
            lock (_lock)
            {
                return _tickEnds.Count > 0;
            }
        }
    }

    public long NewestTickEndUnixMs
    {
        get
        {
            lock (_lock)
            {
                return _tickEnds.Count == 0 ? 0 : _tickEnds[^1];
            }
        }
    }

    public void RegisterPhases(IReadOnlyList<PhaseDefinition> phases)
    {
        lock (_lock)
        {
            Phases = phases;
            foreach (var phase in phases.OrderBy(static p => p.Order))
            {
                EnsureSeries(phase.Path, phase.Kind, phase.Parent);
            }
        }
    }

    public void AddBand(long startUnixMs, long endUnixMs, string name, PhaseKind kind)
    {
        if (endUnixMs <= startUnixMs)
        {
            return;
        }

        lock (_lock)
        {
            _bands.Add((startUnixMs, endUnixMs, name, kind));
            EnsureSeries(name, kind, null);

            // a band is only needed while a retained tick can still contain it
            if (_tickEnds.Count > 0)
            {
                var oldest = _tickEnds[0] - 2_000;
                _bands.RemoveAll(b => b.End < oldest);
            }
        }
    }

    public void AddTick(in TickPhaseSample sample)
    {
        lock (_lock)
        {
            if (sample.FrameMs <= 0)
            {
                return;
            }

            foreach (var (path, _) in sample.Phases)
            {
                EnsureSeries(path, PhaseKindOf(path), ParentOf(path));
            }

            // Bands belong to the tick's *period* (wall time since the previous tick end), not the measured body:
            // intersecting with the body would drop most pauses, which land after it. The first tick's period is its body.
            var periodMs = _previousTickEndUnixMs == 0 ? sample.FrameMs : sample.EndUnixMs - _previousTickEndUnixMs;
            var bodyStartUnixMs = sample.EndUnixMs - (long)sample.FrameMs;
            var tickStart = sample.EndUnixMs - (long)Math.Max(0, periodMs);
            var bands = AccumulateBands(tickStart, sample.EndUnixMs, bodyStartUnixMs);

            // every series this tick can touch must exist before the row is sized; series first seen by a later tick are padded by Build
            foreach (var (name, _, _) in bands)
            {
                EnsureBandSeries(name);
            }

            foreach (var (name, _) in sample.Bands)
            {
                EnsureBandSeries(name);
            }

            var row = new double[_seriesKinds.Count];
            var accounted = 0.0;
            foreach (var (path, ms) in sample.Phases)
            {
                row[_seriesIndex[path]] += ms;
                if (ParentOf(path) is null)
                {
                    accounted += ms;
                }

                Track(_phaseRings, path, ms);
            }

            // timestamped pauses are an overlay for their tick, never a body segment (a pause in the body is already in frame_ms)
            var pauseMs = 0.0;
            var pauseInsideBodyMs = 0.0;
            foreach (var (name, ms, insideBodyMs) in bands)
            {
                row[_seriesIndex[name]] += ms;
                pauseMs += ms;
                pauseInsideBodyMs += insideBodyMs;
                Track(_bandRings, name, ms);
            }

            // per-tick bands (e.g. parallel_wait) carry no timestamp: already attributed, so added directly
            foreach (var (name, ms) in sample.Bands)
            {
                EnsureBandSeries(name);
                row[_seriesIndex[name]] += ms;
                accounted += ms;
                Track(_bandRings, name, ms);
            }

            // residual checks the instrumentation (body accounted for by phases + per-tick bands); idle is the
            // period remainder, so `phases + sample bands + idle == period` holds
            var residual = sample.FrameMs - accounted;
            var idle = Math.Max(0, periodMs - sample.FrameMs - (pauseMs - pauseInsideBodyMs));
            var hasPhases = sample.Phases.Count > 0;

            _tickEnds.Add(sample.EndUnixMs);
            _frameMs.Add(sample.FrameMs);
            _residualMs.Add(hasPhases ? residual : 0);
            _idleMs.Add(idle);
            _values.Add(row);
            _totalTicks++;
            _previousTickEndUnixMs = sample.EndUnixMs;

            if (residual < 0 && -residual > WorstOveraccountMs)
            {
                WorstOveraccountMs = -residual;
            }

            if (hasPhases)
            {
                var magnitude = Math.Abs(residual);
                if (magnitude > WorstResidualMs)
                {
                    WorstResidualMs = magnitude;
                }

                if (magnitude > Math.Max(ToleranceMs, sample.FrameMs * 0.02))
                {
                    _violationOrdinals.Add(_totalTicks - 1);
                }
            }

            Prune();
        }
    }

    /// <summary>Materialises the wire message; null when nothing was measured.</summary>
    public TickTimeline? Build()
    {
        lock (_lock)
        {
            if (_tickEnds.Count == 0)
            {
                return null;
            }

            var timeline = new TickTimeline
            {
                StartTimestampMs = _tickEnds[0] - (long)_frameMs[0],
                ResidualToleranceMs = ToleranceMs,
                WorstResidualMs = WorstResidualMs
            };

            for (var i = 1; i < _tickEnds.Count; i++)
            {
                timeline.TickDeltasMs.Add((uint)Math.Clamp(_tickEnds[i] - _tickEnds[i - 1], 0, uint.MaxValue));
            }

            timeline.FrameMs.AddRange(_frameMs);
            timeline.ResidualMs.AddRange(_residualMs);
            timeline.IdleMs.AddRange(_idleMs);
            timeline.ResidualViolationTicks.AddRange(RetainedViolations());

            for (var series = 0; series < _seriesKinds.Count; series++)
            {
                timeline.SeriesNames.Add(_seriesNames[series]);
                timeline.SeriesKinds.Add(KindToProto(_seriesKinds[series]));
                timeline.SeriesParents.Add(_seriesParents[series]);
                timeline.SeriesOffsets.Add((uint)timeline.Values.Count);

                foreach (var row in _values)
                {
                    timeline.Values.Add(series < row.Length ? row[series] : 0);
                }
            }

            timeline.SeriesOffsets.Add((uint)timeline.Values.Count);
            timeline.Flow = BuildFlow();
            return timeline;
        }
    }

    private IEnumerable<uint> RetainedViolations()
    {
        var oldestRetained = _totalTicks - _tickEnds.Count;
        foreach (var ordinal in _violationOrdinals)
        {
            if (ordinal >= oldestRetained)
            {
                yield return (uint)(ordinal - oldestRetained);
            }
        }
    }

    private TickFlow BuildFlow()
    {
        var flow = new TickFlow();
        foreach (var (path, samples) in _phaseRings)
        {
            var ordered = samples.Snapshot();
            if (ordered.Length == 0)
            {
                continue;
            }

            flow.Nodes.Add(new TickFlow.Types.FlowNode
            {
                Name = path,
                Parent = ParentOf(path) ?? string.Empty,
                Kind = KindToProto(PhaseKindOf(path)),
                TotalUs = ordered.Sum(),
                P50Us = Percentile(ordered, 0.50),
                P95Us = Percentile(ordered, 0.95),
                Ticks = ordered.Length,
                Source = PhaseKindOf(path) == PhaseKind.Instrumented ? "instrumented" : "profiler_event"
            });
        }

        foreach (var (name, samples) in _bandRings)
        {
            var ordered = samples.Snapshot();
            if (ordered.Length == 0)
            {
                continue;
            }

            flow.Nodes.Add(new TickFlow.Types.FlowNode
            {
                Name = name,
                Parent = string.Empty,
                Kind = KindToProto(_seriesKinds[_seriesIndex[name]]),
                TotalUs = ordered.Sum(),
                P50Us = Percentile(ordered, 0.50),
                P95Us = Percentile(ordered, 0.95),
                Ticks = ordered.Length,
                Source = "profiler_event"
            });
        }

        return flow;
    }

    private static long Percentile(long[] sorted, double percentile)
    {
        if (sorted.Length == 0)
        {
            return 0;
        }

        var rank = (int)Math.Ceiling(percentile * (sorted.Length - 1));
        return sorted[Math.Clamp(rank, 0, sorted.Length - 1)];
    }

    /// <summary>Intersects timestamped bands with the tick period (union per name) and reports how much fell outside the body.</summary>
    private List<(string Name, double Ms, double InsideBodyMs)> AccumulateBands(long tickStartUnixMs, long tickEndUnixMs, long bodyStartUnixMs)
    {
        var result = new List<(string, double, double)>();
        foreach (var group in _bands
                     .Where(b => b.End >= tickStartUnixMs && b.Start <= tickEndUnixMs)
                     .GroupBy(static b => b.Name, StringComparer.Ordinal))
        {
            // union within the tick: the same pause reported by two sources is counted once
            var ordered = group.OrderBy(static b => b.Start).ToArray();
            var start = Math.Max(ordered[0].Start, tickStartUnixMs);
            var end = Math.Max(start, Math.Min(ordered[0].End, tickEndUnixMs));
            var segments = new List<(long Start, long End)> { (start, end) };
            for (var i = 1; i < ordered.Length; i++)
            {
                var s = Math.Max(ordered[i].Start, tickStartUnixMs);
                var e = Math.Max(s, Math.Min(ordered[i].End, tickEndUnixMs));
                if (s > segments[^1].End)
                {
                    segments.Add((s, e));
                }
                else if (e > segments[^1].End)
                {
                    segments[^1] = (segments[^1].Start, e);
                }
            }

            var total = 0.0;
            var insideBody = 0.0;
            foreach (var (segmentStart, segmentEnd) in segments)
            {
                total += segmentEnd - segmentStart;
                var overlapStart = Math.Max(segmentStart, bodyStartUnixMs);
                var overlapEnd = Math.Min(segmentEnd, tickEndUnixMs);
                if (overlapEnd > overlapStart)
                {
                    insideBody += overlapEnd - overlapStart;
                }
            }

            result.Add((group.Key, total, insideBody));
        }

        return result;
    }

    /// <summary>Kind of a band series: the catalogue's, else ParallelWait (the only band a host may raise per tick).</summary>
    private PhaseKind EnsureBandSeries(string name)
    {
        if (_seriesIndex.TryGetValue(name, out var index))
        {
            return _seriesKinds[index];
        }

        EnsureSeries(name, PhaseKind.ParallelWait, null);
        return PhaseKind.ParallelWait;
    }

    private static void Track(Dictionary<string, PhaseRing> rings, string name, double ms)
    {
        if (!rings.TryGetValue(name, out var ring))
        {
            ring = new PhaseRing(512);
            rings[name] = ring;
        }

        ring.Add((long)Math.Round(ms * 1000));
    }

    private static string? ParentOf(string path)
    {
        var slash = path.LastIndexOf('/');
        return slash > 0 ? path[..slash] : null;
    }

    private PhaseKind PhaseKindOf(string path)
    {
        foreach (var phase in Phases)
        {
            if (string.Equals(phase.Path, path, StringComparison.Ordinal))
            {
                return phase.Kind;
            }
        }

        return PhaseKind.Instrumented;
    }

    private void EnsureSeries(string name, PhaseKind kind, string? parent)
    {
        if (_seriesIndex.ContainsKey(name))
        {
            return;
        }

        _seriesIndex[name] = _seriesNames.Count;
        _seriesNames.Add(name);
        _seriesParents.Add(parent ?? string.Empty);
        _seriesKinds.Add(kind);
    }

    private void Prune()
    {
        while (_tickEnds.Count > MaxTicks)
        {
            _tickEnds.RemoveAt(0);
            _frameMs.RemoveAt(0);
            _residualMs.RemoveAt(0);
            _idleMs.RemoveAt(0);
            _values.RemoveAt(0);
        }

        var oldestRetained = _totalTicks - _tickEnds.Count;
        if (_violationOrdinals.Count > 0)
        {
            _violationOrdinals.RemoveAll(v => v < oldestRetained);
        }
    }

    private static PhaseKindPb KindToProto(PhaseKind kind) => kind switch
    {
        PhaseKind.ProfilerEvent => PhaseKindPb.PhaseProfilerEvent,
        PhaseKind.Unaccounted => PhaseKindPb.PhaseUnaccounted,
        PhaseKind.ParallelWait => PhaseKindPb.PhaseParallelWait,
        _ => PhaseKindPb.PhaseInstrumented
    };

    private sealed class PhaseRing(int capacity)
    {
        private readonly long[] _values = new long[capacity];
        private int _head;
        private int _count;

        public void Add(long value)
        {
            _values[_head] = value;
            _head = (_head + 1) % _values.Length;
            if (_count < _values.Length)
            {
                _count++;
            }
        }

        public long[] Snapshot()
        {
            if (_count == 0)
            {
                return [];
            }

            var result = new long[_count];
            var start = _count == _values.Length ? _head : 0;
            for (var i = 0; i < _count; i++)
            {
                result[i] = _values[(start + i) % _values.Length];
            }

            Array.Sort(result);
            return result;
        }
    }
}
