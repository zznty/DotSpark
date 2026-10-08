using System.Globalization;
using DotSpark.Game;

namespace DotSpark.Bench;

internal sealed class TickTimelineCheck : IDisposable
{
    private const double ResidualTolerance = 0.15;

    private static readonly TimeSpan NestingTolerance = TimeSpan.FromMilliseconds(0.05);

    private readonly IPhaseTimelineSource _source;
    private readonly BenchOptions _options;
    private readonly string[] _paths;
    private readonly int[] _depth;
    private readonly Dictionary<string, int> _index;
    private readonly bool[] _seen;
    private readonly TimeSpan[] _totals;
    private readonly List<TimeSpan> _bandTotals = [];
    private readonly List<string> _bandIndex = [];
    private long _samples;
    private long _lastTick;
    private long _stallsChecked;
    private TimeSpan _frameSum;
    private TimeSpan _worstResidual;
    private long _residualViolations;

    public TickTimelineCheck(BenchOptions options, IPhaseTimelineSource source)
    {
        _options = options;
        _source = source;
        var phases = source.Phases;
        _paths = new string[phases.Count];
        _depth = new int[phases.Count];
        _index = new Dictionary<string, int>(phases.Count, StringComparer.Ordinal);
        for (var i = 0; i < phases.Count; i++)
        {
            var path = phases[i].Path;
            _paths[i] = path;
            _index[path] = i;
            _depth[i] = phases[i].Parent is { Length: > 0 } parent ? _depth[_index[parent]] + 1 : 0;
        }

        _seen = new bool[phases.Count];
        _totals = new TimeSpan[phases.Count];
        source.TickPhases += OnTick;
    }

    private void OnTick(TickPhaseSample sample)
    {
        var tick = sample.Tick;
        if (tick != _lastTick + 1)
            throw new InvalidOperationException(
                $"tick timeline: sample for tick {tick} arrived after {_lastTick}; exactly one sample per tick is required");

        _lastTick = tick;
        _samples++;

        if (sample.FrameMs < TimeSpan.Zero)
            throw new InvalidOperationException($"tick {tick}: negative frame duration {sample.FrameMs}");

        if (sample.Phases.Count != _paths.Length)
            throw new InvalidOperationException(
                $"tick {tick}: {sample.Phases.Count} phase entries for {_paths.Length} declared phases");

        Array.Clear(_seen);
        Span<TimeSpan> values = stackalloc TimeSpan[_paths.Length];
        var topLevel = TimeSpan.Zero;
        var maxChild = TimeSpan.Zero;
        var maxChildPath = string.Empty;
        foreach (var (phasePath, time) in sample.Phases)
        {
            if (!_index.TryGetValue(phasePath, out var i))
                throw new InvalidOperationException($"tick {tick}: undeclared phase '{phasePath}'");

            if (_seen[i])
                throw new InvalidOperationException($"tick {tick}: phase '{phasePath}' appears twice");

            _seen[i] = true;
            if (time < TimeSpan.Zero)
                throw new InvalidOperationException($"tick {tick}: phase '{phasePath}' is negative ({time})");

            values[i] = time;
            _totals[i] += time;
            if (_depth[i] == 0)
            {
                topLevel += time;
            }
            else if (time > maxChild)
            {
                maxChild = time;
                maxChildPath = phasePath;
            }
        }

        for (var i = 0; i < _paths.Length; i++)
        {
            if (!_seen[i])
                throw new InvalidOperationException($"tick {tick}: declared phase '{_paths[i]}' is missing from the sample");
        }

        for (var i = 0; i < _paths.Length; i++)
        {
            if (_depth[i] == 0)
                continue;

            var parent = values[_index[_source.Phases[i].Parent!]];
            if (values[i] > parent + NestingTolerance)
                throw new InvalidOperationException(
                    $"tick {tick}: phase '{_paths[i]}' ({values[i].TotalMilliseconds:F3} ms) exceeds its parent ({parent.TotalMilliseconds:F3} ms)");
        }

        var bandSum = TimeSpan.Zero;
        foreach (var (band, time) in sample.Bands)
        {
            if (time < TimeSpan.Zero)
                throw new InvalidOperationException($"tick {tick}: band '{band}' is negative ({time})");

            var slot = IndexOfBand(band);
            _bandTotals[slot] += time;
            bandSum += time;
        }

        var residual = (sample.FrameMs - topLevel - bandSum).Duration();
        _frameSum += sample.FrameMs;
        if (residual > _worstResidual)
            _worstResidual = residual;

        if (residual > ResidualTolerance * sample.FrameMs)
        {
            _residualViolations++;
            throw new InvalidOperationException(
                $"tick {tick}: residual {residual.TotalMilliseconds:F3} ms exceeds {ResidualTolerance:P0} of frame {sample.FrameMs.TotalMilliseconds:F3} ms " +
                $"(top-level phases {topLevel.TotalMilliseconds:F3} ms, bands {bandSum.TotalMilliseconds:F3} ms)");
        }

        if (_options.StallEvery > 0 && tick % _options.StallEvery == 0)
        {
            _stallsChecked++;
            var stallFloor = TimeSpan.FromMilliseconds(_options.StallMs * 0.85);
            if (maxChild < stallFloor)
                throw new InvalidOperationException(
                    $"stall tick {tick}: largest child phase '{maxChildPath}' is {maxChild.TotalMilliseconds:F1} ms, below {stallFloor.TotalMilliseconds:F1} ms — " +
                    "the stall is not attributed to a phase of the tick's work");

            if (bandSum > TimeSpan.FromMilliseconds(_options.StallMs * 0.15))
                throw new InvalidOperationException(
                    $"stall tick {tick}: bands carry {bandSum.TotalMilliseconds:F1} ms of the {_options.StallMs:F0} ms stall");
        }
    }

    private int IndexOfBand(string band)
    {
        for (var i = 0; i < _bandIndex.Count; i++)
        {
            if (string.Equals(_bandIndex[i], band, StringComparison.Ordinal))
                return i;
        }

        _bandIndex.Add(band);
        _bandTotals.Add(TimeSpan.Zero);
        return _bandIndex.Count - 1;
    }

    public void Report()
    {
        Console.WriteLine(
            $"tick timeline: {_samples} samples of {_paths.Length} declared phases, " +
            $"worst residual {_worstResidual.TotalMilliseconds.ToString("F4", CultureInfo.InvariantCulture)} ms, " +
            $"residual violations {_residualViolations}, stall ticks checked {_stallsChecked}");
        Console.WriteLine($"{"phase",-26}{"total ms",12}{"share",9}  provenance");

        var provenance = _source.InstrumentationProvenance;
        for (var i = 0; i < _paths.Length; i++)
        {
            var share = _frameSum > TimeSpan.Zero ? _totals[i] / _frameSum : 0;
            var indent = new string(' ', _depth[i] * 2);
            provenance.TryGetValue(_paths[i], out var source);
            Console.WriteLine(
                $"{indent + _paths[i],-26}{_totals[i].TotalMilliseconds,12:F1}{share,9:P1}  {source ?? "unreported"}");
        }

        for (var i = 0; i < _bandIndex.Count; i++)
        {
            var share = _frameSum > TimeSpan.Zero ? _bandTotals[i] / _frameSum : 0;
            Console.WriteLine(
                $"{_bandIndex[i],-26}{_bandTotals[i].TotalMilliseconds,12:F1}{share,9:P1}  band: host-independent tick-thread gap");
        }
    }

    public void Dispose() => _source.TickPhases -= OnTick;
}
