using DotSpark;
using DotSpark.Game;

var command = args.Length > 0 ? args[0] : "help";
var rest = args.Length > 1 ? args[1..] : [];

switch (command)
{
    case "collect":
        return await CollectAsync(rest);
    case "help":
    case "--help":
    case "-h":
        PrintUsage();
        return 0;
    default:
        Console.Error.WriteLine($"unknown command: {command}");
        PrintUsage();
        return 1;
}

static void PrintUsage() => Console.WriteLine("""
dotspark — spark-compatible profiler for .NET

  dotspark collect [--duration <seconds>] [--out <dir>] [--live] [--auto-trust] [--pid <pid>]
                   [--interval <micros>] [--grouping by-pool|by-name|as-one]
                   [--only-ticks-over <ms>] [--comment <text>] [--no-perfmap] [--no-counters]
                   [--profiler <path-to-DotSparkProfiler.so>]

Self-profiling writes <out>/dotspark-<timestamp>.sparkprofile (raw SamplerData protobuf) and
<out>/dotspark-<timestamp>.sparkhealth. Drop the profile on https://spark.lucko.me or serve it from a
bytebin-compatible store; --live prints a viewer URL backed by a bytesocks channel.

--profiler connects to a DotSparkProfiler sidecar that is already loaded in this process (set
CORECLR_ENABLE_PROFILING=1, CORECLR_PROFILER={cf01371d-f5b9-4800-8e8c-c2a42425ec4c} and
CORECLR_PROFILER_PATH=<published .so> before starting it) and folds its GC/JIT counters into the
exported metadata.
""");

static async Task<int> CollectAsync(string[] args)
{
    var options = new DotSparkOptions();
    var sidecarPath = System.Environment.GetEnvironmentVariable("DOTSPARK_PROFILER");
    if (!string.IsNullOrEmpty(sidecarPath))
    {
        options.ProfilerPath = sidecarPath;
        options.EnableProfilerSidecar = true;
    }

    var duration = TimeSpan.FromSeconds(30);
    var live = false;
    var autoTrust = false;

    for (var i = 0; i < args.Length; i++)
    {
        switch (args[i])
        {
            case "--duration":
                if (!TryDouble(args, ref i, out var seconds))
                {
                    return 2;
                }

                duration = TimeSpan.FromSeconds(seconds);
                break;
            case "--out":
                if (!TryString(args, ref i, out var directory))
                {
                    return 2;
                }

                options.OutputDirectory = directory;
                break;
            case "--pid":
                if (!TryInt(args, ref i, out var pid))
                {
                    return 2;
                }

                options.Pid = pid;
                break;
            case "--interval":
                if (!TryInt(args, ref i, out var micros))
                {
                    return 2;
                }

                options.IntervalMicros = micros;
                break;
            case "--comment":
                if (!TryString(args, ref i, out var comment))
                {
                    return 2;
                }

                options.Comment = comment;
                break;
            case "--only-ticks-over":
                if (!TryLong(args, ref i, out var threshold))
                {
                    return 2;
                }

                options.OnlyTicksOverMs = threshold;
                break;
            case "--grouping":
                if (!TryString(args, ref i, out var grouping))
                {
                    return 2;
                }

                switch (grouping)
                {
                    case "by-pool":
                        options.Grouping = ThreadGrouping.ByPool;
                        break;
                    case "by-name":
                        options.Grouping = ThreadGrouping.ByName;
                        break;
                    case "as-one":
                        options.Grouping = ThreadGrouping.AsOne;
                        break;
                    default:
                        Console.Error.WriteLine("unknown thread grouping (expected by-pool, by-name or as-one)");
                        return 2;
                }

                break;
            case "--live":
                live = true;
                break;
            case "--auto-trust":
                autoTrust = true;
                break;
            case "--no-perfmap":
                options.EnablePerfMap = false;
                break;
            case "--no-counters":
                options.EnableRuntimeCounters = false;
                break;
            case "--profiler":
                if (!TryString(args, ref i, out var profilerPath))
                {
                    return 2;
                }

                options.ProfilerPath = profilerPath;
                options.EnableProfilerSidecar = true;
                break;
            default:
                Console.Error.WriteLine($"unknown option: {args[i]}");
                return 2;
        }
    }

    Directory.CreateDirectory(options.OutputDirectory);

    using var session = new DotSparkSession(NullGameAdapter.Instance, options);
    session.Start();
    var target = options.Pid == 0 ? System.Environment.ProcessId : options.Pid;
    Console.WriteLine($"collecting for {duration.TotalSeconds:0}s (pid {target})...");

    if (live)
    {
        try
        {
            var liveSession = await session.StartLiveAsync();
            liveSession.AutoTrust = autoTrust;
            Console.WriteLine($"live viewer: {liveSession.ViewerUrl}");
            if (liveSession.PendingClients.Count > 0)
            {
                Console.WriteLine($"viewer clients awaiting approval: {string.Join(", ", liveSession.PendingClients)} (use --auto-trust to accept automatically)");
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"live session unavailable: {ex.Message}");
        }
    }

    var deadline = DateTime.UtcNow + duration;
    while (DateTime.UtcNow < deadline)
    {
        await Task.Delay(1000);
        if (live)
        {
            await session.PublishLiveAsync();
        }
    }

    var environment = session.Stop();
    var sampler = session.SaveSampler();
    var health = session.SaveHealth();

    Console.WriteLine($"samples      : {session.Context.SampleCount} (dropped {session.Context.DroppedSamples})");
    Console.WriteLine($"ticks        : {session.TickCount}");
    Console.WriteLine($"gc records   : {session.Context.GcRecords.Count} (pause {session.Context.TotalPauseMs} ms)");
    Console.WriteLine($"managed mthds: {session.Context.ManagedMethods.Count}");
    Console.WriteLine($"heap         : {environment.HeapUsedBytes / 1024 / 1024} MiB");
    Console.WriteLine($"profile      : {sampler} ({new FileInfo(sampler).Length / 1024} KiB)");
    Console.WriteLine($"health       : {health} ({new FileInfo(health).Length / 1024} KiB)");
    Console.WriteLine("open the profile at https://spark.lucko.me (drag & drop) or upload it to a bytebin host");
    return session.Context.SampleCount > 0 ? 0 : 3;
}

static bool TryString(string[] args, ref int index, out string value)
{
    if (index + 1 >= args.Length)
    {
        Console.Error.WriteLine($"missing value for {args[index]}");
        value = string.Empty;
        return false;
    }

    value = args[++index];
    return true;
}

static bool TryInt(string[] args, ref int index, out int value)
{
    value = 0;
    if (!TryString(args, ref index, out var raw))
    {
        return false;
    }

    if (int.TryParse(raw, out value))
    {
        return true;
    }

    Console.Error.WriteLine($"invalid integer: {raw}");
    return false;
}

static bool TryLong(string[] args, ref int index, out long value)
{
    value = 0;
    if (!TryString(args, ref index, out var raw))
    {
        return false;
    }

    if (long.TryParse(raw, out value))
    {
        return true;
    }

    Console.Error.WriteLine($"invalid integer: {raw}");
    return false;
}

static bool TryDouble(string[] args, ref int index, out double value)
{
    value = 0;
    if (!TryString(args, ref index, out var raw))
    {
        return false;
    }

    if (double.TryParse(raw, out value))
    {
        return true;
    }

    Console.Error.WriteLine($"invalid number: {raw}");
    return false;
}
