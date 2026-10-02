using DotSpark.Game;
using DotSpark.Sampling;
using DotSpark.Spark.Proto;

namespace DotSpark.Spark;

public sealed record SparkExportOptions(
    int IntervalMicros,
    ThreadSelection Selection,
    string[] Threads,
    ThreadGroupingKind Grouping,
    bool Ticked,
    long TickLengthThresholdMs,
    int NumberOfIncludedTicks,
    int NumberOfTicks,
    bool AllocationMode,
    string Comment,
    string EngineVersion,
    SocketChannelInfo? ChannelInfo);

public static class SparkDataBuilders
{
    private const double MicrosToMillis = 1.0 / 1000.0;

    public static SamplerData BuildSampler(SampleModel model, SparkEnvironment environment, SparkExportOptions options, TickTimeline? timeline = null)
    {
        var data = new SamplerData
        {
            Metadata = BuildSamplerMetadata(model, environment, options)
        };

        // DotSpark extension (field 9): absent unless the host measured phases, so upstream viewers see an ordinary payload
        if (timeline is not null)
        {
            data.TickTimeline = timeline;
        }

        if (options.ChannelInfo is not null)
        {
            data.ChannelInfo = options.ChannelInfo;
        }

        var windows = model.SnapshotWindows(out var baseWindow);
        if (windows.Length == 0)
        {
            return data;
        }

        data.TimeWindows.AddRange(windows);

        var classSources = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var (threadGroup, thread) in model.Threads.OrderBy(static t => t.Key, StringComparer.Ordinal))
        {
            _ = threadGroup;
            var threadNode = new ThreadNode { Name = thread.Label };
            if (threadNode.Name.Length == 0)
            {
                threadNode.Name = threadGroup;
            }

            for (var i = 0; i < windows.Length; i++)
            {
                threadNode.Times.Add(TimeAt(thread.Times, i) * MicrosToMillis);
            }

            var flattened = new List<StackTraceNode>(128);
            foreach (var root in thread.Roots.Values.OrderByDescending(static n => Total(n)).ThenBy(static n => n.Frame.MethodName, StringComparer.Ordinal))
            {
                threadNode.ChildrenRefs.Add(ExportNode(root, windows.Length, flattened, classSources));
            }

            threadNode.Children.AddRange(flattened);
            data.Threads.Add(threadNode);
        }

        foreach (var (window, stats) in model.WindowStatistics)
        {
            data.TimeWindowStatistics[window] = BuildWindowStatistics(stats);
        }

        // the viewer indexes timeWindowStatistics[id] unguarded for every id in timeWindows
        foreach (var window in windows)
        {
            if (!data.TimeWindowStatistics.ContainsKey(window))
            {
                data.TimeWindowStatistics[window] = new WindowStatistics
                {
                    Duration = SampleModel.WindowSizeMs,
                    StartTime = (long)window * SampleModel.WindowSizeMs - model.WindowJitterMs,
                    EndTime = (long)(window + 1) * SampleModel.WindowSizeMs - model.WindowJitterMs
                };
            }
        }

        foreach (var (className, source) in classSources)
        {
            data.ClassSources[className] = source;
        }

        return data;
    }

    private static long Total(SampleNode node)
    {
        long total = 0;
        foreach (var value in node.Times)
        {
            total += value;
        }

        return total;
    }

    private static long TimeAt(long[] array, int index) => index >= 0 && index < array.Length ? array[index] : 0;

    private static int ExportNode(SampleNode node, int windowCount, List<StackTraceNode> flattened, Dictionary<string, string> classSources)
    {
        var proto = new StackTraceNode
        {
            ClassName = node.Frame.ClassName,
            MethodName = node.Frame.MethodName
        };

        // the viewer truthiness-tests these, so an unknown line stays absent rather than -1 (spark omits it too)
        if (node.Frame.MethodDesc is { Length: > 0 } description)
        {
            proto.MethodDesc = description;
        }

        if (node.Frame.LineNumber >= 0)
        {
            proto.LineNumber = node.Frame.LineNumber;
        }

        for (var i = 0; i < windowCount; i++)
        {
            proto.Times.Add(TimeAt(node.Times, i) * MicrosToMillis);
        }

        if (node.Children is { Count: > 0 } children)
        {
            foreach (var child in children.Values.OrderByDescending(static n => Total(n)).ThenBy(static n => n.Frame.MethodName, StringComparer.Ordinal))
            {
                proto.ChildrenRefs.Add(ExportNode(child, windowCount, flattened, classSources));
            }
        }

        if (node.Frame.ClassName.Length != 0)
        {
            classSources.TryAdd(node.Frame.ClassName, node.Frame.Source);
        }

        var index = flattened.Count;
        flattened.Add(proto);
        return index;
    }

    private static SamplerMetadata BuildSamplerMetadata(SampleModel model, SparkEnvironment environment, SparkExportOptions options)
    {
        var metadata = new SamplerMetadata
        {
            Creator = SparkMetadataBuilders.BuildCreator(environment),
            StartTime = model.StartUnixMs,
            EndTime = model.EndUnixMs,
            Interval = options.IntervalMicros,
            Comment = options.Comment,
            PlatformMetadata = SparkMetadataBuilders.BuildPlatform(environment),
            PlatformStatistics = SparkMetadataBuilders.BuildPlatformStatistics(environment),
            SystemStatistics = SparkMetadataBuilders.BuildSystem(environment),
            NumberOfTicks = options.NumberOfTicks,
            SamplerMode = options.AllocationMode
                ? SamplerMetadata.Types.SamplerMode.Allocation
                : SamplerMetadata.Types.SamplerMode.Execution,
            SamplerEngine = SamplerMetadata.Types.SamplerEngine.Async,
            SamplerEngineVersion = options.EngineVersion,
            ThreadDumper = new SamplerMetadata.Types.ThreadDumper
            {
                Type = options.Selection switch
                {
                    ThreadSelection.All => SamplerMetadata.Types.ThreadDumper.Types.Type.All,
                    ThreadSelection.Regex => SamplerMetadata.Types.ThreadDumper.Types.Type.Regex,
                    ThreadSelection.Specific => SamplerMetadata.Types.ThreadDumper.Types.Type.Specific,
                    _ => SamplerMetadata.Types.ThreadDumper.Types.Type.All
                },
            },
            DataAggregator = new SamplerMetadata.Types.DataAggregator
            {
                Type = options.Ticked
                    ? SamplerMetadata.Types.DataAggregator.Types.Type.Ticked
                    : SamplerMetadata.Types.DataAggregator.Types.Type.Simple,
                ThreadGrouper = options.Grouping switch
                {
                    ThreadGroupingKind.ByName => SamplerMetadata.Types.DataAggregator.Types.ThreadGrouper.ByName,
                    ThreadGroupingKind.AsOne => SamplerMetadata.Types.DataAggregator.Types.ThreadGrouper.AsOne,
                    _ => SamplerMetadata.Types.DataAggregator.Types.ThreadGrouper.ByPool
                },
                NumberOfIncludedTicks = options.NumberOfIncludedTicks
            }
        };

        metadata.ThreadDumper.Patterns.AddRange(options.Threads);

        if (options.Ticked)
        {
            metadata.DataAggregator.TickLengthThreshold = options.TickLengthThresholdMs;
        }

        foreach (var (key, value) in environment.ServerConfigurations)
        {
            metadata.ServerConfigurations[key] = value;
        }

        foreach (var (key, value) in environment.ExtraMetadata)
        {
            metadata.ExtraPlatformMetadata[key] = value;
        }

        foreach (var source in environment.Sources)
        {
            metadata.Sources[source.Name] = SparkMetadataBuilders.BuildPlugin(source);
        }

        if (SparkMetadataBuilders.BuildMetrics(environment) is { } metrics)
        {
            metadata.Metrics = metrics;
        }

        return metadata;
    }

    private static WindowStatistics BuildWindowStatistics(WindowStatisticsSnapshot stats) => new()
    {
        Ticks = stats.Ticks,
        // -1 means "no CPU sample"; the wire cannot say that and a negative percentage is worse than zero, so clamp at the boundary
        CpuProcess = Math.Max(0, stats.CpuProcess),
        CpuSystem = Math.Max(0, stats.CpuSystem),
        Tps = stats.Tps,
        MsptMedian = stats.MsptMedian,
        MsptMax = stats.MsptMax,
        Players = stats.Players,
        Entities = stats.Entities,
        TileEntities = stats.TileEntities,
        Chunks = stats.Chunks,
        StartTime = stats.StartUnixMs,
        EndTime = stats.EndUnixMs,
        Duration = stats.DurationMs
    };

    public static HeapData BuildHeap(IReadOnlyList<(string Type, int Instances, long Bytes)> entries, SparkEnvironment environment)
    {
        var data = new HeapData
        {
            Metadata = new HeapMetadata
            {
                Creator = SparkMetadataBuilders.BuildCreator(environment),
                PlatformMetadata = SparkMetadataBuilders.BuildPlatform(environment),
                PlatformStatistics = SparkMetadataBuilders.BuildPlatformStatistics(environment),
                SystemStatistics = SparkMetadataBuilders.BuildSystem(environment),
                GeneratedTime = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            }
        };

        if (SparkMetadataBuilders.BuildMetrics(environment) is { } metrics)
        {
            data.Metadata.Metrics = metrics;
        }

        foreach (var (key, value) in environment.ServerConfigurations)
        {
            data.Metadata.ServerConfigurations[key] = value;
        }

        foreach (var source in environment.Sources)
        {
            data.Metadata.Sources[source.Name] = SparkMetadataBuilders.BuildPlugin(source);
        }

        foreach (var (key, value) in environment.ExtraMetadata)
        {
            data.Metadata.ExtraPlatformMetadata[key] = value;
        }

        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            data.Entries.Add(new HeapEntry
            {
                Order = i + 1,
                Instances = entry.Instances,
                Size = entry.Bytes,
                Type = entry.Type
            });
        }

        return data;
    }

    public static HealthData BuildHealth(SampleModel model, SparkEnvironment environment, SocketChannelInfo? channelInfo)
    {
        var data = new HealthData
        {
            Metadata = new HealthMetadata
            {
                Creator = SparkMetadataBuilders.BuildCreator(environment),
                PlatformMetadata = SparkMetadataBuilders.BuildPlatform(environment),
                PlatformStatistics = SparkMetadataBuilders.BuildPlatformStatistics(environment),
                SystemStatistics = SparkMetadataBuilders.BuildSystem(environment),
                GeneratedTime = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            }
        };

        if (channelInfo is not null)
        {
            data.ChannelInfo = channelInfo;
        }

        // every covered window gets an entry so the health view has a continuous timeline, even without ticks
        foreach (var window in model.SnapshotWindows(out _))
        {
            var stats = model.GetOrAddWindowStatistics(window);
            if (stats.CpuProcess < 0)
            {
                stats.CpuProcess = environment.CpuProcessLast1m;
            }

            if (stats.CpuSystem < 0)
            {
                stats.CpuSystem = environment.CpuSystemLast1m;
            }
            data.TimeWindowStatistics[window] = BuildWindowStatistics(stats);
        }

        foreach (var (key, value) in environment.ServerConfigurations)
        {
            data.Metadata.ServerConfigurations[key] = value;
        }

        foreach (var source in environment.Sources)
        {
            data.Metadata.Sources[source.Name] = SparkMetadataBuilders.BuildPlugin(source);
        }

        foreach (var (key, value) in environment.ExtraMetadata)
        {
            data.Metadata.ExtraPlatformMetadata[key] = value;
        }

        if (SparkMetadataBuilders.BuildMetrics(environment) is { } metrics)
        {
            data.Metadata.Metrics = metrics;
        }

        return data;
    }
}
