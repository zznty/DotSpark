using DotSpark.Game;
using DotSpark.Spark.Proto;

namespace DotSpark.Sampling;

public sealed class TickTimelineModel
{
    private readonly object _lock = new();
    private readonly List<(DateTimeOffset Start, DateTimeOffset End, string Name, PhaseKind Kind)> _bands = [];
    private readonly List<DateTimeOffset> _tickEnds = [];
    private readonly List<TimeSpan> _frames = [];
    private readonly List<TimeSpan> _residuals = [];
    private readonly List<TimeSpan> _idles = [];
    private readonly List<double[]> _values = [];
    private readonly List<long> _violationOrdinals = [];
    private readonly List<string> _seriesNames = [];
    private readonly List<string> _seriesParents = [];
    private readonly List<PhaseKind> _seriesKinds = [];
    private readonly Dictionary<string, int> _seriesIndex = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PhaseRing> _phaseRings = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PhaseRing> _bandRings = new(StringComparer.Ordinal);
    private readonly TimeSpan _tolerance;

    private long _totalTicks;
    private DateTimeOffset _previousTickEnd;

    public TickTimelineModel(int maxTicks, double toleranceMs = 0.5)
    {
        MaxTicks = Math.Max(16, maxTicks);
        _tolerance = TimeSpan.FromMilliseconds(toleranceMs);
    }

    public int MaxTicks { get; }

    public TimeSpan Tolerance => _tolerance;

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

    public TimeSpan WorstResidual { get; private set; }

    public TimeSpan WorstOveraccount { get; private set; }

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

    public DateTimeOffset NewestTickEnd
    {
        get
        {
            lock (_lock)
            {
                return _tickEnds.Count == 0 ? default : _tickEnds[^1];
            }
        }
    }

    public void RegisterPhases(IReadOnlyList<PhaseDefinition> phases)
    {
        lock (_lock)
        {
            Phases = phases;
            foreach (var phase in phases.OrderBy(static p => p.Order))
                EnsureSeries(phase.Path, phase.Kind, phase.Parent);
        }
    }

    public void AddBand(DateTimeOffset start, DateTimeOffset end, string name, PhaseKind kind)
    {
        if (end <= start)
            return;

        lock (_lock)
        {
            _bands.Add((start, end, name, kind));
            EnsureSeries(name, kind, null);

            // a band is only needed while a retained tick can still contain it
            if (_tickEnds.Count > 0)
            {
                var oldest = _tickEnds[0] - TimeSpan.FromSeconds(2);
                _bands.RemoveAll(b => b.End < oldest);
            }
        }
    }

    public void AddTick(in TickPhaseSample sample)
    {
        lock (_lock)
        {
            if (sample.FrameMs <= TimeSpan.Zero)
                return;

            foreach (var (path, _) in sample.Phases)
                EnsureSeries(path, PhaseKindOf(path), ParentOf(path));

            // Bands belong to the tick's *period* (wall time since the previous tick end), not the measured body:
            // intersecting with the body would drop most pauses, which land after it. The first tick's period is its body.
            var period = _previousTickEnd == default ? sample.FrameMs : sample.End - _previousTickEnd;
            var bodyStart = sample.End - sample.FrameMs;
            var tickStart = sample.End - Math.Max(TimeSpan.Zero, period);
            var bands = _bands.Count == 0 ? [] : AccumulateBands(tickStart, sample.End, bodyStart);

            // every series this tick can touch must exist before the row is sized; series first seen by a later tick are padded by Build
            foreach (var (name, _, _) in bands)
                EnsureBandSeries(name);

            foreach (var (name, _) in sample.Bands)
                EnsureBandSeries(name);

            var row = new double[_seriesKinds.Count];
            var accounted = TimeSpan.Zero;
            foreach (var (path, time) in sample.Phases)
            {
                row[_seriesIndex[path]] += time.TotalMilliseconds;
                if (ParentOf(path) is null)
                    accounted += time;

                Track(_phaseRings, path, time);
            }

            // timestamped pauses are an overlay for their tick, never a body segment (a pause in the body is already in the frame time)
            var pause = TimeSpan.Zero;
            var pauseInsideBody = TimeSpan.Zero;
            foreach (var (name, time, insideBody) in bands)
            {
                row[_seriesIndex[name]] += time.TotalMilliseconds;
                pause += time;
                pauseInsideBody += insideBody;
                Track(_bandRings, name, time);
            }

            // per-tick bands (e.g. parallel_wait) carry no timestamp: already attributed, so added directly
            foreach (var (name, time) in sample.Bands)
            {
                row[_seriesIndex[name]] += time.TotalMilliseconds;
                accounted += time;
                Track(_bandRings, name, time);
            }

            // residual checks the instrumentation (body accounted for by phases + per-tick bands); idle is the
            // period remainder, so `phases + sample bands + idle == period` holds
            var residual = sample.FrameMs - accounted;
            var idle = Math.Max(TimeSpan.Zero, period - sample.FrameMs - (pause - pauseInsideBody));
            var hasPhases = sample.Phases.Count > 0;

            _tickEnds.Add(sample.End);
            _frames.Add(sample.FrameMs);
            _residuals.Add(hasPhases ? residual : TimeSpan.Zero);
            _idles.Add(idle);
            _values.Add(row);
            _totalTicks++;
            _previousTickEnd = sample.End;

            if (residual < TimeSpan.Zero && -residual > WorstOveraccount)
                WorstOveraccount = -residual;

            if (hasPhases)
            {
                var magnitude = residual.Duration();
                if (magnitude > WorstResidual)
                    WorstResidual = magnitude;

                // An inclusive child can never exceed its parent; when it does, the spans
                // are corrupt (overlapping hooks, unit confusion), not slow code.
                var nested = false;
                foreach (var (path, time) in sample.Phases)
                {
                    if (ParentOf(path) is { } parent && _seriesIndex.TryGetValue(parent, out var parentIndex)
                        && TimeSpan.FromMilliseconds(row[parentIndex]) < time - _tolerance)
                    {
                        nested = true;
                        break;
                    }
                }

                if (magnitude > Math.Max(_tolerance, sample.FrameMs * 0.02) || nested)
                    _violationOrdinals.Add(_totalTicks - 1);
            }

            Prune();
        }
    }

    public TickTimeline? Build()
    {
        lock (_lock)
        {
            if (_tickEnds.Count == 0)
                return null;

            var timeline = new TickTimeline
            {
                StartTimestampMs = (_tickEnds[0] - _frames[0]).ToUnixTimeMilliseconds(),
                ResidualToleranceMs = _tolerance.TotalMilliseconds,
                WorstResidualMs = WorstResidual.TotalMilliseconds
            };

            for (var i = 1; i < _tickEnds.Count; i++)
                timeline.TickDeltasMs.Add((uint)Math.Clamp((_tickEnds[i] - _tickEnds[i - 1]).TotalMilliseconds, 0, uint.MaxValue));

            foreach (var frame in _frames)
                timeline.FrameMs.Add(frame.TotalMilliseconds);
            foreach (var residual in _residuals)
                timeline.ResidualMs.Add(residual.TotalMilliseconds);
            foreach (var idle in _idles)
                timeline.IdleMs.Add(idle.TotalMilliseconds);
            timeline.ResidualViolationTicks.AddRange(RetainedViolations());

            for (var series = 0; series < _seriesKinds.Count; series++)
            {
                timeline.SeriesNames.Add(_seriesNames[series]);
                timeline.SeriesKinds.Add(KindToProto(_seriesKinds[series]));
                timeline.SeriesParents.Add(_seriesParents[series]);
                timeline.SeriesOffsets.Add((uint)timeline.Values.Count);

                foreach (var row in _values)
                    timeline.Values.Add(series < row.Length ? row[series] : 0);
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
                yield return (uint)(ordinal - oldestRetained);
        }
    }

    private TickFlow BuildFlow()
    {
        var flow = new TickFlow();
        foreach (var (path, samples) in _phaseRings)
        {
            var ordered = samples.Snapshot();
            if (ordered.Length == 0)
                continue;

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
                continue;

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
            return 0;

        var rank = (int)Math.Ceiling(percentile * (sorted.Length - 1));
        return sorted[Math.Clamp(rank, 0, sorted.Length - 1)];
    }

    private List<(string Name, TimeSpan Total, TimeSpan InsideBody)> AccumulateBands(DateTimeOffset tickStart, DateTimeOffset tickEnd, DateTimeOffset bodyStart)
    {
        var result = new List<(string, TimeSpan, TimeSpan)>();
        foreach (var group in _bands
                     .Where(b => b.End >= tickStart && b.Start <= tickEnd)
                     .GroupBy(static b => b.Name, StringComparer.Ordinal))
        {
            // union within the tick: the same pause reported by two sources is counted once
            var ordered = group.OrderBy(static b => b.Start).ToArray();
            var start = Math.Max(ordered[0].Start, tickStart);
            var end = Math.Max(start, Math.Min(ordered[0].End, tickEnd));
            var segments = new List<(DateTimeOffset Start, DateTimeOffset End)> { (start, end) };
            for (var i = 1; i < ordered.Length; i++)
            {
                var s = Math.Max(ordered[i].Start, tickStart);
                var e = Math.Max(s, Math.Min(ordered[i].End, tickEnd));
                if (s > segments[^1].End)
                    segments.Add((s, e));
                else if (e > segments[^1].End)
                    segments[^1] = (segments[^1].Start, e);
            }

            var total = TimeSpan.Zero;
            var insideBody = TimeSpan.Zero;
            foreach (var (segmentStart, segmentEnd) in segments)
            {
                total += segmentEnd - segmentStart;
                var overlapStart = Math.Max(segmentStart, bodyStart);
                var overlapEnd = Math.Min(segmentEnd, tickEnd);
                if (overlapEnd > overlapStart)
                    insideBody += overlapEnd - overlapStart;
            }

            result.Add((group.Key, total, insideBody));
        }

        return result;
    }

    private PhaseKind EnsureBandSeries(string name)
    {
        if (_seriesIndex.TryGetValue(name, out var index))
            return _seriesKinds[index];

        EnsureSeries(name, PhaseKind.ParallelWait, null);
        return PhaseKind.ParallelWait;
    }

    private static void Track(Dictionary<string, PhaseRing> rings, string name, TimeSpan time)
    {
        if (!rings.TryGetValue(name, out var ring))
        {
            ring = new PhaseRing(512);
            rings[name] = ring;
        }

        ring.Add(time.Ticks / 10);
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
                return phase.Kind;
        }

        return PhaseKind.Instrumented;
    }

    private void EnsureSeries(string name, PhaseKind kind, string? parent)
    {
        if (_seriesIndex.ContainsKey(name))
            return;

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
            _frames.RemoveAt(0);
            _residuals.RemoveAt(0);
            _idles.RemoveAt(0);
            _values.RemoveAt(0);
        }

        var oldestRetained = _totalTicks - _tickEnds.Count;
        if (_violationOrdinals.Count > 0)
            _violationOrdinals.RemoveAll(v => v < oldestRetained);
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
                _count++;
        }

        public long[] Snapshot()
        {
            if (_count == 0)
                return [];

            var result = new long[_count];
            var start = _count == _values.Length ? _head : 0;
            for (var i = 0; i < _count; i++)
                result[i] = _values[(start + i) % _values.Length];

            Array.Sort(result);
            return result;
        }
    }
}
