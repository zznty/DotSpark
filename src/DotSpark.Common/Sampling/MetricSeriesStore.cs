namespace DotSpark.Sampling;

/// <summary>
/// Fixed-interval time series with delta-encoded timestamps, matching the shape spark's metric
/// series use on the wire (`start_timestamp_ms` + `repeated uint32 timestamp_deltas_ms` + values).
/// Retention is one hour at the configured interval, the same order of magnitude spark keeps.
/// </summary>
public sealed class MetricSeriesStore
{
    public const int RetentionMs = 3_600_000;

    private readonly List<long> _timestamps = new(512);
    private readonly List<double> _values = new(512);
    private readonly List<RollingAverage> _averages = new(512);
    private readonly object _lock = new();

    public MetricSeriesStore(int intervalMs = 10_000) => IntervalMs = intervalMs;

    public int IntervalMs { get; }

    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _timestamps.Count;
            }
        }
    }

    public bool ShouldRecord(long unixMs)
    {
        lock (_lock)
        {
            return _timestamps.Count == 0 || _timestamps[^1] <= unixMs - IntervalMs;
        }
    }

    public void Record(long unixMs, double value)
    {
        lock (_lock)
        {
            Trim(unixMs);
            _timestamps.Add(unixMs);
            _values.Add(value);
        }
    }

    public void RecordAverage(long unixMs, double mean, double max, double min, double median, double p95)
    {
        lock (_lock)
        {
            Trim(unixMs);
            _timestamps.Add(unixMs);
            _averages.Add(new RollingAverage(mean, max, min, median, p95));
        }
    }

    public (long StartTimestampMs, uint[] Deltas, double[] Values) Snapshot()
    {
        lock (_lock)
        {
            if (_timestamps.Count == 0)
            {
                return (0, [], []);
            }

            var start = _timestamps[0];
            var deltas = new uint[_timestamps.Count];
            for (var i = 1; i < _timestamps.Count; i++)
            {
                deltas[i] = (uint)Math.Clamp(_timestamps[i] - _timestamps[i - 1], 0, uint.MaxValue);
            }

            return (start, deltas, [.. _values]);
        }
    }

    public (long StartTimestampMs, uint[] Deltas, RollingAverage[] Values) SnapshotAverages()
    {
        lock (_lock)
        {
            if (_timestamps.Count == 0)
            {
                return (0, [], []);
            }

            var start = _timestamps[0];
            var deltas = new uint[_timestamps.Count];
            for (var i = 1; i < _timestamps.Count; i++)
            {
                deltas[i] = (uint)Math.Clamp(_timestamps[i] - _timestamps[i - 1], 0, uint.MaxValue);
            }

            return (start, deltas, [.. _averages]);
        }
    }

    private void Trim(long now)
    {
        while (_timestamps.Count > 0 && _timestamps[0] < now - RetentionMs)
        {
            _timestamps.RemoveAt(0);
            if (_values.Count > 0)
            {
                _values.RemoveAt(0);
            }

            if (_averages.Count > 0)
            {
                _averages.RemoveAt(0);
            }
        }
    }
}

public readonly record struct RollingAverage(double Mean, double Max, double Min, double Median, double Percentile95)
{
    public static RollingAverage FromValues(ReadOnlySpan<double> values)
    {
        if (values.Length == 0)
        {
            return default;
        }

        var sorted = values.ToArray();
        Array.Sort(sorted);
        double sum = 0;
        var max = double.MinValue;
        var min = double.MaxValue;
        foreach (var value in values)
        {
            sum += value;
            if (value > max)
            {
                max = value;
            }

            if (value < min)
            {
                min = value;
            }
        }

        return new RollingAverage(sum / values.Length, max, min, Percentile(sorted, 0.5), Percentile(sorted, 0.95));
    }

    public static double Percentile(double[] sorted, double percentile)
    {
        if (sorted.Length == 0)
        {
            return 0;
        }

        var rank = (int)Math.Ceiling(percentile * (sorted.Length - 1));
        return sorted[Math.Clamp(rank, 0, sorted.Length - 1)];
    }
}
