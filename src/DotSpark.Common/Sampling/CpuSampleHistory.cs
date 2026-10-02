namespace DotSpark.Sampling;

/// <summary>Time-weighted rolling CPU fractions: each measurement counts for the span it covers, so a collection
/// gap (idle profiler, stalled timer, suspended process) does not dilute the average with zeros.</summary>
public sealed class CpuSampleHistory
{
    private const long RetentionMs = 15 * 60 * 1000;

    private readonly record struct Entry(long StartUnixMs, long EndUnixMs, double Process, double System);

    private readonly object _lock = new();
    private readonly List<Entry> _entries = [];

    /// <summary>Records one measurement over <paramref name="spanMs"/> of wall time; entries older than the retention window are dropped.</summary>
    public void Add(long endUnixMs, double spanMs, double process, double system)
    {
        if (spanMs <= 0)
        {
            return;
        }

        lock (_lock)
        {
            _entries.Add(new Entry(endUnixMs - (long)spanMs, endUnixMs, process, system));
            if (_entries.Count > 1 && _entries[0].EndUnixMs < endUnixMs - RetentionMs)
            {
                _entries.RemoveAll(entry => entry.EndUnixMs < endUnixMs - RetentionMs);
            }
        }
    }

    /// <summary>Span-weighted average over the requested range, or -1 when no measurement overlaps it.</summary>
    public double MeanOver(long fromUnixMs, long toUnixMs, bool system)
    {
        double weighted = 0;
        double covered = 0;
        lock (_lock)
        {
            foreach (var entry in _entries)
            {
                var overlap = Math.Min(entry.EndUnixMs, toUnixMs) - Math.Max(entry.StartUnixMs, fromUnixMs);
                if (overlap <= 0)
                {
                    continue;
                }

                weighted += (system ? entry.System : entry.Process) * overlap;
                covered += overlap;
            }
        }

        return covered > 0 ? weighted / covered : -1;
    }

    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _entries.Count;
            }
        }
    }
}
