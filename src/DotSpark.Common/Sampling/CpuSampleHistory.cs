namespace DotSpark.Sampling;

public sealed class CpuSampleHistory
{
    private const long RetentionMs = 15 * 60 * 1000;

    private readonly record struct Entry(long StartUnixMs, long EndUnixMs, double Process, double System);

    private readonly object _lock = new();
    private readonly List<Entry> _entries = [];

    public void Add(DateTimeOffset end, TimeSpan span, double process, double system)
    {
        if (span <= TimeSpan.Zero)
            return;

        var endMs = end.ToUnixTimeMilliseconds();
        lock (_lock)
        {
            _entries.Add(new Entry(endMs - (long)span.TotalMilliseconds, endMs, process, system));
            if (_entries.Count > 1 && _entries[0].EndUnixMs < endMs - RetentionMs)
                _entries.RemoveAll(entry => entry.EndUnixMs < endMs - RetentionMs);
        }
    }

    public double MeanOver(DateTimeOffset from, DateTimeOffset to, bool system)
    {
        var fromMs = from.ToUnixTimeMilliseconds();
        var toMs = to.ToUnixTimeMilliseconds();
        double weighted = 0;
        double covered = 0;
        lock (_lock)
        {
            foreach (var entry in _entries)
            {
                var overlap = Math.Min(entry.EndUnixMs, toMs) - Math.Max(entry.StartUnixMs, fromMs);
                if (overlap <= 0)
                    continue;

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
