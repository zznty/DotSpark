namespace DotSpark.Collection;

/// <summary>
/// Polls <see cref="GC.GetGCMemoryInfo"/> for heap shape and per-collection pause data that the
/// runtime's counters do not expose. Cheap enough to run continuously; used as the GC-record source
/// when the CLR event provider is unavailable (for example on NativeAOT targets).
/// </summary>
public sealed class GcPoller : IDisposable
{
    private readonly CollectionContext _context;
    private readonly Timer _timer;
    private long _lastIndex;
    private long _lastPauseMs;
    private int[] _lastCounts = new int[3];

    public GcPoller(CollectionContext context, int intervalMs = 1000)
    {
        _context = context;
        _timer = new Timer(_ => Poll(), null, intervalMs, intervalMs);
    }

    public void Poll()
    {
        try
        {
            var info = GC.GetGCMemoryInfo();
            _context.HeapSizeBytes = info.HeapSizeBytes;
            _context.FragmentedBytes = info.FragmentedBytes;
            _context.GcCommittedBytes = info.TotalCommittedBytes;
            _context.PromotedBytes = info.PromotedBytes;
            _context.PinnedObjects = info.PinnedObjectsCount;

            var generations = info.GenerationInfo;
            for (var i = 0; i < generations.Length && i < 5; i++)
            {
                _context.GenerationSizes[i] = generations[i].SizeAfterBytes;
            }

            if (info.Index != _lastIndex && info.Index > 0)
            {
                _lastIndex = info.Index;
                var pauseMs = 0.0;
                foreach (var duration in info.PauseDurations)
                {
                    pauseMs += duration.TotalMilliseconds;
                }

                _context.GcRecords.Add(new GcRecord(info.Generation, string.Empty, 0, pauseMs, true));
                _context.TotalPauseMs += (long)pauseMs;
                _lastPauseMs += (long)pauseMs;
            }

            for (var generation = 0; generation < 3; generation++)
            {
                var count = GC.CollectionCount(generation);
                if (count != _lastCounts[generation])
                {
                    _context.GcCounts[generation] = count;
                    _lastCounts[generation] = count;
                }
            }

            _ = _lastPauseMs;
            _context.LastTimeInGcPercent = info.PauseTimePercentage;
        }
        catch (Exception)
        {
        }
    }

    public void Dispose() => _timer.Dispose();
}
