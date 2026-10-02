using System.Diagnostics;
using System.Globalization;
using DotSpark.Game;
using DotSpark.Spark;
using Google.Protobuf;

namespace DotSpark.Ipc;

/// <summary>
/// Produces a spark <c>.sparkheap</c> (HeapData protobuf) from a live process, a <c>.gcdump</c> or a
/// core/minidump. The histogram is ranked before it reaches <c>BuildHeap</c> because that builder
/// assigns <c>order</c> from stream position.
/// </summary>
internal static class HeapCommand
{
    public static int Run(string[] args)
    {
        int? pid = null;
        string? gcdump = null;
        string? dump = null;
        var outDir = Environment.CurrentDirectory;

        var reader = new ArgReader(args);
        while (reader.TryNext(out var arg))
        {
            switch (arg)
            {
                case "--pid":
                    pid = ArgReader.Int(reader.Value(arg), arg);
                    break;
                case "--gcdump":
                    gcdump = reader.Value(arg);
                    break;
                case "--dump":
                    dump = reader.Value(arg);
                    break;
                case "--out":
                    outDir = reader.Value(arg);
                    break;
                default:
                    throw new UsageException($"unknown option: {arg}");
            }
        }

        var sources = (pid.HasValue ? 1 : 0) + (gcdump is not null ? 1 : 0) + (dump is not null ? 1 : 0);
        if (sources != 1)
        {
            throw new UsageException("heap requires exactly one of --pid <pid>, --gcdump <file> or --dump <file>");
        }

        HeapHistogram histogram;
        string source;
        string label;
        string runtimeVersion;
        long pauseMs = 0;

        try
        {
            if (pid is int targetPid)
            {
                if (targetPid <= 0)
                {
                    throw new UsageException("--pid must be positive");
                }

                label = targetPid.ToString(CultureInfo.InvariantCulture);
                source = "clrmd-live";
                histogram = ClrMdHeap.CollectLive(targetPid, out pauseMs, out runtimeVersion);
            }
            else
            {
                var path = (gcdump ?? dump)!;
                if (!File.Exists(path))
                {
                    throw new HeapAnalysisException($"file not found: {path}");
                }

                label = Path.GetFileNameWithoutExtension(path);
                if (GcDumpReader.IsGcDumpFile(path))
                {
                    source = GcDumpReader.Source;
                    histogram = GcDumpReader.Read(path);
                    runtimeVersion = string.Empty;
                }
                else if (gcdump is not null)
                {
                    throw new HeapAnalysisException(
                        $"'{path}' is not a dotnet-gcdump file (expected a FastSerialization Graphs.MemoryGraph stream); " +
                        "use --dump for minidumps/core dumps");
                }
                else
                {
                    source = "clrmd-dump";
                    histogram = ClrMdHeap.CollectDump(path, out runtimeVersion);
                }
            }
        }
        catch (HeapAnalysisException ex)
        {
            Console.Error.WriteLine($"heap analysis failed: {ex.Message}");
            if (OperatingSystem.IsLinux() && ex.Permission)
            {
                Console.Error.WriteLine(
                    "hint: reading another process' memory needs ptrace permission; check /proc/sys/kernel/yama/ptrace_scope, " +
                    "or use --dump with a dump collected via `dotnet-dump collect`.");
            }

            return Program.ExitAttachFailed;
        }

        var options = new DotSparkOptions
        {
            OutputDirectory = outDir,
            Comment = $"heap histogram from {source}"
        };

        var environment = SparkEnvironment.From(NullGameAdapter.Instance, options);
        var (processName, uptimeSeconds) = ProcessFacts(pid);
        environment.PlatformName = processName ?? label;
        environment.PlatformVersion = runtimeVersion;
        environment.RuntimeVersion = runtimeVersion.Length > 0 ? runtimeVersion : environment.RuntimeVersion;
        environment.UptimeSeconds = uptimeSeconds;
        environment.HeapUsedBytes = histogram.TotalBytes;
        environment.ExtraMetadata = new Dictionary<string, string>
        {
            ["dotspark.heap.source"] = source,
            ["dotspark.heap.pause_ms"] = pauseMs.ToString(CultureInfo.InvariantCulture),
            ["dotspark.heap.objects"] = histogram.ObjectCount.ToString(CultureInfo.InvariantCulture),
            ["dotspark.heap.types"] = histogram.TypeCount.ToString(CultureInfo.InvariantCulture),
            ["dotspark.heap.gc_state"] = histogram.GcStateInvalid ? "invalid" : "valid"
        };

        var data = SparkDataBuilders.BuildHeap(histogram.Entries, environment);

        string outPath;
        try
        {
            Directory.CreateDirectory(outDir);
            outPath = Path.Combine(outDir, $"dotspark-{label}-{ArgReader.Timestamp()}.sparkheap");
            var temp = outPath + ".tmp";
            File.WriteAllBytes(temp, data.ToByteArray());
            File.Move(temp, outPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"could not write the heap artifact into '{outDir}': {ex.Message}");
            return Program.ExitAttachFailed;
        }

        if (histogram.GcStateInvalid)
        {
            Console.Error.WriteLine(
                "warning: the GC structures were not in a valid state for traversal (the heap was being mutated when it was captured); " +
                "the histogram is probably complete but may be inconsistent");
        }

        Console.WriteLine($"heap source  : {source}{(pid is int p ? $" (pid {p})" : $" ({label})")}");
        if (source == GcDumpReader.Source && GcDumpReader.ToolVersion.Length > 0)
        {
            Console.WriteLine($"heap reader  : dotnet-gcdump {GcDumpReader.ToolVersion}");
        }
        if (runtimeVersion.Length > 0)
        {
            Console.WriteLine($"runtime      : .NET {runtimeVersion}");
        }

        Console.WriteLine($"objects      : {histogram.ObjectCount}");
        Console.WriteLine($"heap bytes   : {histogram.TotalBytes} ({histogram.TotalBytes / 1024.0 / 1024.0:F1} MiB)");
        Console.WriteLine($"types        : {histogram.TypeCount} (cap {ClrMdHeap.MaxEntries}{(histogram.TypeCount > ClrMdHeap.MaxEntries ? ", truncated" : string.Empty)})");
        if (pauseMs > 0)
        {
            Console.WriteLine($"target pause : {pauseMs} ms");
        }

        Console.WriteLine($"heap file    : {outPath} ({new FileInfo(outPath).Length / 1024} KiB, {histogram.Entries.Count} entries)");
        return Program.ExitOk;
    }

    private static (string? ProcessName, long UptimeSeconds) ProcessFacts(int? pid)
    {
        if (pid is not int id)
        {
            return (null, 0);
        }

        try
        {
            using var process = Process.GetProcessById(id);
            var uptime = (long)Math.Max(0, (DateTime.UtcNow - process.StartTime.ToUniversalTime()).TotalSeconds);
            return (process.ProcessName, uptime);
        }
        catch (Exception)
        {
            return (null, 0);
        }
    }
}
