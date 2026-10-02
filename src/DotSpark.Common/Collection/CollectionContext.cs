using DotSpark.Sampling;
using DotSpark.Symbolication;

namespace DotSpark.Collection;

/// <summary>Shared state every collector writes into. One instance per profiling session.</summary>
public sealed class CollectionContext : IDisposable
{
    public CollectionContext(DotSparkOptions options, SampleModel model, SymbolResolverChain resolvers, ManagedMethodTable? methods = null)
    {
        Options = options;
        Timeline = new TickTimelineModel(options.TimelineTicks, options.TimelineToleranceMs);
        ManagedMethods = methods ?? new ManagedMethodTable();
        Model = model;
        Resolvers = resolvers;
        Pid = options.Pid != 0 ? options.Pid : Environment.ProcessId;
        IsSelf = Pid == Environment.ProcessId;
        ThreadNames = new ThreadNameMap(Pid);
    }

    public DotSparkOptions Options { get; }

    public SampleModel Model { get; }

    public SymbolResolverChain Resolvers { get; }

    public ManagedMethodTable ManagedMethods { get; }

    public TickFilter TickFilter { get; set; } = new(0);

    public int Pid { get; }

    public bool IsSelf { get; }

    public ThreadNameMap ThreadNames { get; }

    public MetricSeriesStore Series { get; } = new();

    /// <summary>Tick timeline: instrumented phases plus the process-wide bands (GC pause / EE suspension).</summary>
    public TickTimelineModel Timeline { get; }

    public long SampleCount;

    public long DroppedSamples;

    public List<GcRecord> GcRecords { get; } = [];

    public long[] GenerationSizes { get; } = [-1, -1, -1, -1, -1];

    public long[] GcCounts { get; } = new long[3];

    public long HeapSizeBytes { get; set; }

    public long GcCommittedBytes { get; set; }

    public long FragmentedBytes { get; set; }

    public long PromotedBytes { get; set; }

    public long PinnedObjects { get; set; }

    public long GcHandles { get; set; }

    public long TotalPauseMs { get; set; }

    public long AllocationBytes { get; set; }

    public long WorkingSetBytes { get; set; }

    public int ThreadPoolThreads { get; set; }

    public double CpuProcessPercent { get; set; }

    public double LastTimeInGcPercent { get; set; }

    public void GcStart(int generation, string reason, double relativeMs) =>
        GcRecords.Add(new GcRecord(generation, reason, relativeMs, 0, false));

    public void GcStop(double relativeMs)
    {
        for (var i = GcRecords.Count - 1; i >= 0; i--)
        {
            if (!GcRecords[i].Completed)
            {
                GcRecords[i] = GcRecords[i] with { DurationMs = relativeMs - GcRecords[i].StartRelativeMs, Completed = true };
                TotalPauseMs += (long)GcRecords[i].DurationMs;
                return;
            }
        }
    }

    public void Dispose() => ThreadNames.Dispose();
}

public readonly record struct GcRecord(int Generation, string Reason, double StartRelativeMs, double DurationMs, bool Completed);
