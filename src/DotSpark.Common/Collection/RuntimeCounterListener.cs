using System.Diagnostics.Tracing;

namespace DotSpark.Collection;

/// <summary>
/// In-process <c>System.Runtime</c> counter listener. <c>RuntimeEventSource</c> is a real managed
/// EventSource (GUID 49592C0F-5A05-516D-AA4B-A64E02026C89), so no EventPipe session is needed when we
/// are hosted inside the profiled process; the counter values feed the environment and the metric
/// series used by the health/sampler exports.
/// </summary>
public sealed class RuntimeCounterListener : EventListener
{
    private readonly CollectionContext _context;
    private readonly int _intervalSeconds;

    public RuntimeCounterListener(CollectionContext context, int intervalSeconds = 10)
    {
        _context = context;
        _intervalSeconds = intervalSeconds;
    }

    protected override void OnEventSourceCreated(EventSource eventSource)
    {
        if (eventSource.Name != "System.Runtime")
        {
            return;
        }

        EnableEvents(eventSource, EventLevel.Informational, EventKeywords.None, new Dictionary<string, string?>
        {
            ["EventCounterIntervalSec"] = _intervalSeconds.ToString()
        });
    }

    protected override void OnEventWritten(EventWrittenEventArgs eventData)
    {
        if (eventData.EventName != "EventCounters" || eventData.Payload is not { Count: > 0 })
        {
            return;
        }

        if (eventData.Payload[0] is not IDictionary<string, object?> payload)
        {
            return;
        }

        if (payload.TryGetValue("Name", out var rawName) && rawName is string name)
        {
            Apply(name, payload);
        }
    }

    private void Apply(string name, IDictionary<string, object?> payload)
    {
        var mean = ReadDouble(payload, "Mean");
        var max = ReadDouble(payload, "Max");
        var min = ReadDouble(payload, "Min");
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        switch (name)
        {
            case "cpu-usage":
                _context.CpuProcessPercent = mean;
                break;
            case "gc-heap-size":
                _context.HeapSizeBytes = (long)(mean * 1_000_000);
                break;
            case "gen-0-size":
                _context.GenerationSizes[0] = (long)mean;
                break;
            case "gen-1-size":
                _context.GenerationSizes[1] = (long)mean;
                break;
            case "gen-2-size":
                _context.GenerationSizes[2] = (long)mean;
                break;
            case "loh-size":
                _context.GenerationSizes[3] = (long)mean;
                break;
            case "poh-size":
                _context.GenerationSizes[4] = (long)mean;
                break;
            case "gc-committed":
                _context.GcCommittedBytes = (long)(mean * 1_000_000);
                break;
            case "alloc-rate":
                if (_context.Series.ShouldRecord(now))
                {
                    _context.Series.Record(now, mean);
                }

                _context.AllocationBytes += (long)mean;
                break;
            case "time-in-gc":
                _context.LastTimeInGcPercent = mean;
                break;
            case "total-pause-time-by-gc":
                _context.TotalPauseMs = (long)mean;
                break;
            case "gen-0-gc-count":
                _context.GcCounts[0] = (long)mean;
                break;
            case "gen-1-gc-count":
                _context.GcCounts[1] = (long)mean;
                break;
            case "gen-2-gc-count":
                _context.GcCounts[2] = (long)mean;
                break;
            case "threadpool-thread-count":
                _context.ThreadPoolThreads = (int)mean;
                break;
            case "working-set":
                _context.WorkingSetBytes = (long)(mean * 1_000_000);
                break;
            default:
                return;
        }

        _ = max;
        _ = min;
    }

    private static double ReadDouble(IDictionary<string, object?> payload, string key) =>
        payload.TryGetValue(key, out var value) && value is not null ? Convert.ToDouble(value) : 0;
}
