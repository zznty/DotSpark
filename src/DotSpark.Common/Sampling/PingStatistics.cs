namespace DotSpark.Sampling;

public sealed class PingStatistics(Func<IReadOnlyDictionary<string, int>> poll, Action<RollingAverage>? recorded = null)
{
    public static readonly TimeSpan QueryInterval = TimeSpan.FromSeconds(10);
    private const int WindowEntries = 90;

    private readonly Queue<double> _medians = new();
    private DateTimeOffset _lastPoll;

    public PingSummary CurrentSummary()
    {
        var values = poll().Values.Where(ping => ping > 0).ToArray();
        return values.Length == 0 ? new PingSummary([0]) : new PingSummary(values);
    }

    public (string Name, int Ping)? Query(string name)
    {
        var pings = poll();
        if (pings.TryGetValue(name, out var exact))
            return (name, exact);

        foreach (var (candidate, ping) in pings)
            if (candidate.Equals(name, StringComparison.OrdinalIgnoreCase))
                return (candidate, ping);

        return null;
    }

    public RollingAverage Average => RollingAverage.FromValues(_medians.ToArray());

    public int Samples => _medians.Count;

    public void PollIfDue(DateTimeOffset now)
    {
        if (now - _lastPoll < QueryInterval)
            return;
        _lastPoll = now;

        var summary = CurrentSummary();
        if (summary.Total == 0)
            return;

        if (_medians.Count == WindowEntries)
            _medians.Dequeue();
        _medians.Enqueue(summary.Median);
        recorded?.Invoke(new RollingAverage(summary.Mean, summary.Max, summary.Min, summary.Median, summary.Percentile95));
    }
}

public readonly record struct PingSummary
{
    public int[] Values { get; }
    public int Total { get; }
    public double Mean { get; }
    public int Max { get; }
    public int Min { get; }

    public PingSummary(int[] values)
    {
        Array.Sort(values);
        Values = values;

        var total = 0;
        foreach (var value in values)
            total += value;
        Total = total;
        Mean = values.Length == 0 ? 0 : (double)total / values.Length;
        Max = values.Length == 0 ? 0 : values[^1];
        Min = values.Length == 0 ? 0 : values[0];
    }

    public int Percentile(double percentile)
    {
        if (Values.Length == 0)
            return 0;

        var rank = (int)Math.Ceiling(percentile * (Values.Length - 1));
        return Values[Math.Clamp(rank, 0, Values.Length - 1)];
    }

    public double Median => Percentile(0.5);

    public double Percentile95 => Percentile(0.95);
}
