using DotSpark.Game;

namespace DotSpark.Collection;

public sealed class TickFilter(TimeSpan threshold)
{
    private readonly Queue<(DateTimeOffset Start, DateTimeOffset End)> _exceeded = new();
    private readonly object _lock = new();

    public bool Enabled => threshold > TimeSpan.Zero;

    public int IncludedTicks { get; private set; }

    public void OnTick(in TickRecord tick)
    {
        if (!Enabled || tick.Duration <= threshold)
            return;

        lock (_lock)
        {
            _exceeded.Enqueue((tick.EndTime - tick.Duration, tick.EndTime));
            IncludedTicks++;
        }
    }

    public bool Accept(DateTimeOffset time)
    {
        if (!Enabled)
            return true;

        lock (_lock)
        {
            while (_exceeded.Count > 0)
            {
                var (start, end) = _exceeded.Peek();
                if (time < start)
                    return false;
                if (time <= end)
                    return true;
                _exceeded.Dequeue();
            }

            return false;
        }
    }
}
