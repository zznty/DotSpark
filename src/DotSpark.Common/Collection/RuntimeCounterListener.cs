using System.Diagnostics.Tracing;

namespace DotSpark.Collection;

// In-process System.Runtime counter listener. RuntimeEventSource is a managed EventSource
// (GUID 49592C0F-5A05-516D-AA4B-A64E02026C89), so no EventPipe session is needed in-process.
public sealed class RuntimeCounterListener(CollectionContext context, int intervalSeconds = 10) : EventListener
{
    protected override void OnEventSourceCreated(EventSource eventSource)
    {
        if (eventSource.Name != "System.Runtime")
            return;

        EnableEvents(eventSource, EventLevel.Informational, EventKeywords.None, new Dictionary<string, string?>
        {
            ["EventCounterIntervalSec"] = intervalSeconds.ToString()
        });
    }

    protected override void OnEventWritten(EventWrittenEventArgs eventData)
    {
        if (eventData.EventName != "EventCounters" || eventData.Payload is not { Count: > 0 })
            return;
        if (eventData.Payload[0] is not IDictionary<string, object?> payload)
            return;
        if (payload.TryGetValue("Name", out var rawName) && rawName is string name)
            Apply(name, payload);
    }

    private void Apply(string name, IDictionary<string, object?> payload)
    {
        var mean = ReadDouble(payload, "Mean");
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        switch (name)
        {
            // The counter reports percent (6.25 = one core of sixteen); everything downstream reads fractions.
            case "cpu-usage":
                context.CpuProcessPercent = mean / 100.0;
                if (context.Series.ShouldRecord(now))
                    context.Series.Record(now, mean / 100.0);
                break;
            case "gc-heap-size":
                context.HeapSizeBytes = (long)(mean * 1_000_000);
                break;
            case "gen-0-size":
                context.GenerationSizes[0] = (long)mean;
                break;
            case "gen-1-size":
                context.GenerationSizes[1] = (long)mean;
                break;
            case "gen-2-size":
                context.GenerationSizes[2] = (long)mean;
                break;
            case "loh-size":
                context.GenerationSizes[3] = (long)mean;
                break;
            case "poh-size":
                context.GenerationSizes[4] = (long)mean;
                break;
            case "gc-committed":
                context.GcCommittedBytes = (long)(mean * 1_000_000);
                break;
            case "alloc-rate":
                context.AllocationBytes += (long)mean;
                break;
            case "time-in-gc":
                context.LastTimeInGcPercent = mean;
                break;
            case "total-pause-time-by-gc":
                context.TotalPauseMs = (long)mean;
                break;
            case "gen-0-gc-count":
                context.GcCounts[0] = (long)mean;
                break;
            case "gen-1-gc-count":
                context.GcCounts[1] = (long)mean;
                break;
            case "gen-2-gc-count":
                context.GcCounts[2] = (long)mean;
                break;
            case "threadpool-thread-count":
                context.ThreadPoolThreads = (int)mean;
                break;
            case "working-set":
                context.WorkingSetBytes = (long)(mean * 1_000_000);
                break;
        }
    }

    private static double ReadDouble(IDictionary<string, object?> payload, string key) =>
        payload.TryGetValue(key, out var value) && value is not null ? Convert.ToDouble(value) : 0;
}
