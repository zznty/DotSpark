using DotSpark.Game;

namespace DotSpark.Collection;

/// <summary>
/// spark's "only ticks over" filter: the adapter reports each completed tick, and samples that do not
/// fall inside a tick whose duration exceeded the threshold are dropped before aggregation. When no
/// threshold is configured every sample is accepted.
/// </summary>
public sealed class TickFilter
{
    private readonly long _thresholdMs;
    private readonly Queue<(long Start, long End)> _exceeded = new();
    private readonly object _lock = new();

    public TickFilter(long thresholdMs) => _thresholdMs = thresholdMs;

    public bool Enabled => _thresholdMs > 0;

    public int IncludedTicks { get; private set; }

    public void OnTick(in TickRecord tick)
    {
        if (!Enabled || tick.DurationMs <= _thresholdMs)
        {
            return;
        }

        lock (_lock)
        {
            _exceeded.Enqueue((tick.EndUnixMs - (long)tick.DurationMs, tick.EndUnixMs));
            IncludedTicks++;
        }
    }

    public bool Accept(long unixMs)
    {
        if (!Enabled)
        {
            return true;
        }

        lock (_lock)
        {
            while (_exceeded.Count > 0)
            {
                var (start, end) = _exceeded.Peek();
                if (unixMs < start)
                {
                    return false;
                }

                if (unixMs <= end)
                {
                    return true;
                }

                _exceeded.Dequeue();
            }

            return false;
        }
    }
}
