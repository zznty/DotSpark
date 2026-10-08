using DotSpark.Game;
using DotSpark.Sampling;
using DotSpark.Spark.Proto;
using System.Text.Json;

namespace DotSpark.Spark;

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

    public double CpuProcessLast1m { get; set; } = -1;

    public double CpuProcessLast15m { get; set; } = -1;

    public double CpuSystemLast1m { get; set; } = -1;

    public double CpuSystemLast15m { get; set; } = -1;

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

    public long[] GcCounts { get; set; } = new long[3];

    public double[] GcTotalMs { get; set; } = new double[3];

    public long[] GenerationSizes { get; set; } = [-1, -1, -1, -1, -1];

    public long AllocationBytes { get; set; }

    public WorldInfo? World { get; set; }

    public int PlayerCount { get; set; }

    public double TpsLast1M { get; set; } = -1;

    public double TpsLast5M { get; set; } = -1;

    public double TpsLast15M { get; set; } = -1;

    // Pooled tick-duration rollups over the last 1/5 windows; null when no ticks were seen.
    public RollingAverage? MsptLast1M { get; set; }

    public RollingAverage? MsptLast5M { get; set; }

    public double GameTargetTps { get; set; }

    public double GameMaxIdealMspt { get; set; }

    // Always emitted; zeros mean the probe failed (the viewer's disk widget dereferences this unconditionally).
    public long DiskUsedBytes { get; set; }

    public long DiskTotalBytes { get; set; }

    public MetricSeriesStore? Series { get; set; }

    public static SparkEnvironment From(IGameAdapter adapter, DotSparkOptions options)
    {
        var (diskUsed, diskTotal) = ProbeDisk();
        return new SparkEnvironment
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
            World = adapter.PollWorldInfo(),
            DiskUsedBytes = diskUsed,
            DiskTotalBytes = diskTotal
        };
    }

    private static (long Used, long Total) ProbeDisk()
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(".")) ?? "/";
            var drive = new DriveInfo(root);
            return (drive.TotalSize - drive.AvailableFreeSpace, drive.TotalSize);
        }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return (0, 0);
        }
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

    // Both string maps are JSON by contract (upstream serializes JsonElements; the viewer
    // JSON.parses every value). Adapter values are flat strings, so they are stored quoted.
    public static string AsJson(string value) => JsonSerializer.Serialize(value);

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
                    Last1M = Math.Max(0, environment.CpuProcessLast1m),
                    Last15M = Math.Max(0, environment.CpuProcessLast15m)
                },
                SystemUsage = new SystemStatistics.Types.Cpu.Types.Usage
                {
                    Last1M = Math.Max(0, environment.CpuSystemLast1m),
                    Last15M = Math.Max(0, environment.CpuSystemLast15m)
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
            Disk = new SystemStatistics.Types.Disk
            {
                Used = environment.DiskUsedBytes,
                Total = environment.DiskTotalBytes
            },
            Os = new SystemStatistics.Types.Os
            {
                Arch = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(),
                Name = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
                Version = Environment.OSVersion.Version.ToString()
            },
            // The viewer dereferences java unconditionally; a .NET runtime answers with its own version.
            // The Jvm tab stays hidden: there are no JVM flags to show (see the gated vmArgs check).
            Java = new SystemStatistics.Types.Java
            {
                Vendor = "Microsoft",
                Version = environment.RuntimeVersion,
                VendorVersion = environment.RuntimeVersion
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
                continue;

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

    private static RollingAverageValues BuildRolling(RollingAverage average) => new()
    {
        Mean = average.Mean,
        Max = average.Max,
        Min = average.Min,
        Median = average.Median,
        Percentile95 = average.Percentile95
    };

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
            }
        };

        // tps/mspt are emitted only from real window measurements: the TPS widget renders the 1m/5m/15m scalars and
        // the MSPT widget dereferences mspt.last5M, so a partially filled message is worse than an absent one (design/05)
        if (environment.TpsLast1M >= 0)
        {
            stats.Tps = new PlatformStatistics.Types.Tps
            {
                Last1M = environment.TpsLast1M,
                Last5M = environment.TpsLast5M >= 0 ? environment.TpsLast5M : environment.TpsLast1M,
                Last15M = environment.TpsLast15M >= 0 ? environment.TpsLast15M : environment.TpsLast1M,
                GameTargetTps = (int)Math.Round(environment.GameTargetTps)
            };
        }

        if (environment.MsptLast5M is { } mspt)
        {
            stats.Mspt = new PlatformStatistics.Types.Mspt
            {
                Last1M = BuildRolling(environment.MsptLast1M ?? mspt),
                Last5M = BuildRolling(mspt),
                GameMaxIdealMspt = (int)Math.Round(environment.GameMaxIdealMspt)
            };
        }

        string[] poolNames = ["Gen0", "Gen1", "Gen2", "LOH", "POH"];
        for (var i = 0; i < environment.GenerationSizes.Length; i++)
        {
            var size = environment.GenerationSizes[i];
            if (size < 0)
                continue;

            stats.Memory.Pools.Add(new PlatformStatistics.Types.Memory.Types.MemoryPool
            {
                Name = poolNames[i],
                Usage = new MemoryUsage { Used = size, Committed = size, Max = -1 }
            });
        }

        foreach (var (name, gc) in BuildSystem(environment).Gc)
            stats.Gc[name] = new PlatformStatistics.Types.Gc
            {
                Total = gc.Total,
                AvgTime = gc.AvgTime,
                AvgFrequency = gc.AvgFrequency
            };

        if (environment.World is { } world)
        {
            stats.World = new WorldStatistics { TotalEntities = world.Entities };
            foreach (var (type, count) in world.EntityTypes)
                stats.World.EntityCounts[type] = count;
            foreach (var pack in world.DataPacks)
                stats.World.DataPacks.Add(new WorldStatistics.Types.DataPack
                {
                    Name = pack.Name,
                    Description = pack.Description,
                    Source = pack.Source,
                    Builtin = pack.BuiltIn
                });

            var region = new WorldStatistics.Types.Region { TotalEntities = world.Entities };
            foreach (var chunk in world.ChunkBreakdown.OrderByDescending(static c => c.TotalEntities))
            {
                var row = new WorldStatistics.Types.Chunk
                {
                    X = chunk.X,
                    Z = chunk.Z,
                    TotalEntities = chunk.TotalEntities
                };
                foreach (var (type, count) in chunk.EntityCounts)
                    row.EntityCounts[type] = count;
                region.Chunks.Add(row);
            }
            stats.World.Worlds.Add(new WorldStatistics.Types.World
            {
                Name = world.WorldName,
                TotalEntities = world.Entities,
                Regions = { region }
            });
        }

        return stats;
    }

    public static Metrics? BuildMetrics(SparkEnvironment environment)
    {
        if (environment.Series is not { Count: > 0 } series)
            return null;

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
