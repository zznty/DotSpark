using DotSpark.Game;
using DotSpark.Sampling;
using DotSpark.Spark.Proto;

namespace DotSpark.Spark;

/// <summary>Everything the export builders can read at export time. Filled by the collectors.</summary>
public sealed class SparkEnvironment
{
    public string PlatformName { get; set; } = "DotSpark";

    public string PlatformVersion { get; set; } = string.Empty;

    public string Brand { get; set; } = ".NET";

    public string RuntimeVersion { get; set; } = Environment.Version.ToString();

    public PlatformType PlatformType { get; set; } = PlatformType.Application;

    public string ServerName { get; set; } = Environment.MachineName;

    public string CreatorName { get; set; } = Environment.UserName;

    public bool CreatorIsPlayer { get; set; }

    public long UptimeSeconds { get; set; }

    public double CpuProcessLast1m { get; set; }

    public double CpuProcessLast15m { get; set; }

    public double CpuSystemLast1m { get; set; }

    public double CpuSystemLast15m { get; set; }

    public int CpuThreads { get; set; } = Environment.ProcessorCount;

    public string CpuModel { get; set; } = string.Empty;

    public long PhysicalUsedBytes { get; set; }

    public long PhysicalTotalBytes { get; set; }

    public long SwapUsedBytes { get; set; }

    public long SwapTotalBytes { get; set; }

    public long HeapUsedBytes { get; set; }

    public long HeapCommittedBytes { get; set; }

    public long HeapMaxBytes { get; set; }

    public long NonHeapUsedBytes { get; set; }

    public IReadOnlyList<SourceEntry> Sources { get; set; } = [];

    public IReadOnlyDictionary<string, string> ServerConfigurations { get; set; } = new Dictionary<string, string>();

    public IReadOnlyDictionary<string, string> ExtraMetadata { get; set; } = new Dictionary<string, string>();

    /// <summary>GC collection counts and accumulated pause time, per generation index (0..2).</summary>
    public long[] GcCounts { get; set; } = new long[3];

    public double[] GcTotalMs { get; set; } = new double[3];

    /// <summary>Per-generation heap sizes (gen0, gen1, gen2, loh, poh); -1 when unknown.</summary>
    public long[] GenerationSizes { get; set; } = [-1, -1, -1, -1, -1];

    public long AllocationBytes { get; set; }

    public WorldInfo? World { get; set; }

    public int PlayerCount { get; set; }

    public double Tps { get; set; } = -1;

    public double Mspt { get; set; } = -1;

    public MetricSeriesStore? Series { get; set; }

    public static SparkEnvironment From(IGameAdapter adapter, DotSparkOptions options)
    {
        var environment = new SparkEnvironment
        {
            PlatformName = adapter.Name,
            PlatformVersion = adapter.Version,
            Brand = ".NET " + Environment.Version,
            PlatformType = adapter.PlatformType,
            ServerName = options.ServerName,
            CreatorName = options.CreatorName,
            CreatorIsPlayer = options.CreatorIsPlayer,
            Sources = adapter.KnownSources,
            ServerConfigurations = adapter.ServerConfigurations,
            ExtraMetadata = adapter.ExtraMetadata,
            PlayerCount = adapter.PlayerCount,
            World = adapter.PollWorldInfo()
        };
        return environment;
    }
}

public static class SparkMetadataBuilders
{
    internal const int DataVersion = 2;

    public static CommandSenderMetadata BuildCreator(SparkEnvironment environment) => new()
    {
        Type = environment.CreatorIsPlayer
            ? CommandSenderMetadata.Types.Type.Player
            : CommandSenderMetadata.Types.Type.Other,
        Name = environment.CreatorName,
        UniqueId = string.Empty
    };

    public static PlatformMetadata BuildPlatform(SparkEnvironment environment) => new()
    {
        Type = (PlatformMetadata.Types.Type)environment.PlatformType,
        Name = environment.PlatformName,
        Version = environment.PlatformVersion,
        MinecraftVersion = string.Empty,
        SparkDataVersion = DataVersion,
        Brand = environment.Brand,
        SparkVersion = typeof(SparkMetadataBuilders).Assembly.GetName().Version?.ToString() ?? "0.0.0"
    };

    public static PluginOrModMetadata BuildPlugin(SourceEntry entry) => new()
    {
        Name = entry.Name,
        Version = entry.Version ?? string.Empty,
        Author = entry.Author ?? string.Empty,
        Description = entry.Description ?? string.Empty,
        Builtin = entry.Builtin
    };

    public static SystemStatistics BuildSystem(SparkEnvironment environment)
    {
        var stats = new SystemStatistics
        {
            Uptime = environment.UptimeSeconds,
            Cpu = new SystemStatistics.Types.Cpu
            {
                Threads = environment.CpuThreads,
                ModelName = environment.CpuModel,
                ProcessUsage = new SystemStatistics.Types.Cpu.Types.Usage
                {
                    Last1M = environment.CpuProcessLast1m,
                    Last15M = environment.CpuProcessLast15m
                },
                SystemUsage = new SystemStatistics.Types.Cpu.Types.Usage
                {
                    Last1M = environment.CpuSystemLast1m,
                    Last15M = environment.CpuSystemLast15m
                }
            },
            Memory = new SystemStatistics.Types.Memory
            {
                Physical = new SystemStatistics.Types.Memory.Types.MemoryPool
                {
                    Used = environment.PhysicalUsedBytes,
                    Total = environment.PhysicalTotalBytes
                },
                Swap = new SystemStatistics.Types.Memory.Types.MemoryPool
                {
                    Used = environment.SwapUsedBytes,
                    Total = environment.SwapTotalBytes
                }
            },
            Os = new SystemStatistics.Types.Os
            {
                Arch = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(),
                Name = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
                Version = Environment.OSVersion.Version.ToString()
            },
            Jvm = new SystemStatistics.Types.Jvm
            {
                Name = "CoreCLR",
                Vendor = "Microsoft",
                Version = environment.RuntimeVersion
            }
        };

        for (var generation = 0; generation < environment.GcCounts.Length; generation++)
        {
            var count = environment.GcCounts[generation];
            if (count <= 0)
            {
                continue;
            }

            var totalMs = environment.GcTotalMs[generation];
            stats.Gc[$"Gen{generation}"] = new SystemStatistics.Types.Gc
            {
                Total = count,
                AvgTime = totalMs / count,
                AvgFrequency = environment.UptimeSeconds > 0 ? environment.UptimeSeconds * 1000.0 / count : 0
            };
        }

        return stats;
    }

    public static PlatformStatistics BuildPlatformStatistics(SparkEnvironment environment)
    {
        var stats = new PlatformStatistics
        {
            Uptime = environment.UptimeSeconds,
            PlayerCount = environment.PlayerCount,
            Memory = new PlatformStatistics.Types.Memory
            {
                Heap = new MemoryUsage
                {
                    Used = environment.HeapUsedBytes,
                    Committed = environment.HeapCommittedBytes,
                    Max = environment.HeapMaxBytes
                },
                NonHeap = new MemoryUsage
                {
                    Used = environment.NonHeapUsedBytes,
                    Committed = environment.NonHeapUsedBytes,
                    Max = -1
                }
            },
            Tps = new PlatformStatistics.Types.Tps
            {
                Last1M = environment.Tps,
                Last5M = environment.Tps,
                Last15M = environment.Tps,
                GameTargetTps = 20
            },
            Mspt = new PlatformStatistics.Types.Mspt
            {
                GameMaxIdealMspt = 50
            }
        };

        string[] poolNames = ["Gen0", "Gen1", "Gen2", "LOH", "POH"];
        for (var i = 0; i < environment.GenerationSizes.Length; i++)
        {
            var size = environment.GenerationSizes[i];
            if (size < 0)
            {
                continue;
            }

            stats.Memory.Pools.Add(new PlatformStatistics.Types.Memory.Types.MemoryPool
            {
                Name = poolNames[i],
                Usage = new MemoryUsage { Used = size, Committed = size, Max = -1 }
            });
        }

        foreach (var (name, gc) in BuildSystem(environment).Gc)
        {
            stats.Gc[name] = new PlatformStatistics.Types.Gc
            {
                Total = gc.Total,
                AvgTime = gc.AvgTime,
                AvgFrequency = gc.AvgFrequency
            };
        }

        if (environment.World is { } world)
        {
            stats.World = new WorldStatistics
            {
                TotalEntities = world.Entities,
                EntityCounts = { ["entities"] = world.Entities }
            };
        }

        return stats;
    }

    public static Metrics? BuildMetrics(SparkEnvironment environment)
    {
        if (environment.Series is not { Count: > 0 } series)
        {
            return null;
        }

        var metrics = new Metrics();

        var (cpuStart, cpuDeltas, cpuValues) = series.Snapshot();
        if (cpuValues.Length > 1)
        {
            var cpu = new DoubleMetricSeries { StartTimestampMs = cpuStart };
            cpu.TimestampDeltasMs.AddRange(cpuDeltas);
            cpu.Values.AddRange(cpuValues);
            metrics.CpuUsageProcess = cpu;
        }

        return metrics;
    }
}
