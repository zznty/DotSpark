using System.Globalization;
using DotSpark.Game;

namespace DotSpark.Bench;

internal sealed class BenchOptions
{
    public const string Usage =
        """
        usage: dotspark-bench [--ticks <n>] [--duration <s>] [--tps <n>] [--entities <n>] [--stall-every <n>] [--stall-ms <n>]
                             [--gc-pressure <MB>] [--out <dir>] [--collect] [--live] [--grouping by-pool|by-name|as-one]
                             [--only-ticks-over <ms>] [--profile-out <file>]
        """;

    public long Ticks;
    public bool TicksSet;
    public double DurationSeconds;
    public bool DurationSet;
    public int Tps = 20;
    public int Entities = 4000;
    public int StallEvery = 500;
    public double StallMs = 300;
    public int GcPressureMb = 2;
    public string Out = "artifacts";
    public bool Collect;
    public bool Live;
    public ThreadGrouping Grouping = ThreadGrouping.ByPool;
    public long OnlyTicksOverMs = -1;
    public string? ProfileOut;

    /// <summary>Unbounded when only ticks were requested, 30 s otherwise; whichever limit is hit first stops the loop.</summary>
    public double EffectiveDurationMs =>
        DurationSet ? DurationSeconds * 1000.0 : TicksSet ? double.PositiveInfinity : 30_000.0;

    public static BenchOptions Parse(string[] args)
    {
        var options = new BenchOptions();
        for (var i = 0; i < args.Length; i++)
        {
            var current = args[i];

            string Value()
            {
                if (i + 1 >= args.Length)
                {
                    throw new ArgumentException($"missing value for {current}");
                }

                return args[++i];
            }

            switch (current)
            {
                case "--ticks":
                    options.Ticks = ParseLong(Value(), current);
                    options.TicksSet = true;
                    break;
                case "--duration":
                    options.DurationSeconds = ParseDouble(Value(), current);
                    options.DurationSet = true;
                    break;
                case "--tps":
                    options.Tps = (int)ParseLong(Value(), current);
                    break;
                case "--entities":
                    options.Entities = (int)ParseLong(Value(), current);
                    break;
                case "--stall-every":
                    options.StallEvery = (int)ParseLong(Value(), current);
                    break;
                case "--stall-ms":
                    options.StallMs = ParseDouble(Value(), current);
                    break;
                case "--gc-pressure":
                    options.GcPressureMb = (int)ParseLong(Value(), current);
                    break;
                case "--out":
                    options.Out = Value();
                    break;
                case "--collect":
                    options.Collect = true;
                    break;
                case "--live":
                    options.Live = true;
                    break;
                case "--grouping":
                    options.Grouping = Value() switch
                    {
                        "by-pool" => ThreadGrouping.ByPool,
                        "by-name" => ThreadGrouping.ByName,
                        "as-one" => ThreadGrouping.AsOne,
                        var other => throw new ArgumentException($"unknown grouping '{other}'")
                    };
                    break;
                case "--only-ticks-over":
                    options.OnlyTicksOverMs = ParseLong(Value(), current);
                    break;
                case "--profile-out":
                    options.ProfileOut = Value();
                    break;
                default:
                    throw new ArgumentException($"unknown argument '{current}'");
            }
        }

        if (options.Tps is < 0 or > 200)
        {
            throw new ArgumentException("--tps must be 0..200");
        }

        if (options.Entities < 0)
        {
            throw new ArgumentException("--entities must be >= 0");
        }

        if (options.StallEvery < 0 || options.StallMs < 0)
        {
            throw new ArgumentException("--stall-every/--stall-ms must be >= 0");
        }

        if (options.GcPressureMb < 0)
        {
            throw new ArgumentException("--gc-pressure must be >= 0");
        }

        return options;
    }

    private static long ParseLong(string value, string flag) =>
        long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : throw new ArgumentException($"{flag} expects an integer, got '{value}'");

    private static double ParseDouble(string value, string flag) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : throw new ArgumentException($"{flag} expects a number, got '{value}'");
}

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        if (Array.IndexOf(args, "--help") >= 0 || Array.IndexOf(args, "-h") >= 0)
        {
            Console.WriteLine(BenchOptions.Usage);
            return 0;
        }

        BenchOptions options;
        try
        {
            options = BenchOptions.Parse(args);
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine($"dotspark-bench: {ex.Message}");
            Console.Error.WriteLine(BenchOptions.Usage);
            return 2;
        }

        var module = new BenchModule(options);
        var server = new Server(options, module);
        DotSparkSession? session = null;
        try
        {
            if (options.Collect || options.Live)
            {
                session = new DotSparkSession(module, BuildCollectOptions(options));
                session.Start();
            }

            using var liveToken = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            if (options.Live && session is not null)
            {
                await StartLiveAsync(session, liveToken.Token).ConfigureAwait(false);
            }

            var loop = new Thread(server.Run) { Name = "bench-tick", IsBackground = false };
            loop.Start();
            loop.Join();

            if (session is not null)
            {
                session.Stop();

                if (options.Live)
                {
                    try
                    {
                        await session.PublishLiveAsync(liveToken.Token).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        Console.WriteLine($"live publish failed (continuing): {ex.Message}");
                    }
                }

                if (options.Collect)
                {
                    var profile = session.SaveSampler(options.ProfileOut);
                    var health = session.SaveHealth();
                    ReportArtifacts(profile, health);
                }

                ReportSession(session);
            }

            server.Report();
            return 0;
        }
        finally
        {
            if (session is not null)
            {
                session.Dispose();
            }
            else
            {
                module.Dispose();
            }

            server.Dispose();
        }
    }

    private static async Task StartLiveAsync(DotSparkSession session, CancellationToken token)
    {
        try
        {
            var live = await session.StartLiveAsync(token).ConfigureAwait(false);
            Console.WriteLine($"live viewer: {live.ViewerUrl}");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Console.WriteLine($"live unavailable (continuing): {ex.Message}");
        }
    }

    private static DotSparkOptions BuildCollectOptions(BenchOptions options) => new()
    {
        OutputDirectory = options.Out,
        ServerName = "DotSpark.Bench",
        Comment = "synthetic game benchmark",
        CreatorName = "DotSpark.Bench",
        Pid = 0,
        IntervalMicros = 4_000,
        Grouping = options.Grouping,
        OnlyTicksOverMs = options.OnlyTicksOverMs,
        EnablePerfMap = true,
        EnableRuntimeCounters = true,
        EnableProfilerSidecar = false
    };

    private static void ReportArtifacts(string profilePath, string healthPath)
    {
        var profileSize = new FileInfo(profilePath).Length;
        var healthSize = new FileInfo(healthPath).Length;

        Span<byte> header = stackalloc byte[8];
        using var stream = File.OpenRead(profilePath);
        var read = stream.Read(header);

        // SamplerData's fields are all length-delimited, so the first tag's wire type is always 2.
        var headerOk = read > 0 && (header[0] & 0x07) == 0x02;

        Console.WriteLine($"profile: {profilePath} ({profileSize} bytes)");
        Console.WriteLine($"health: {healthPath} ({healthSize} bytes)");
        Console.WriteLine($"profile > 200 KiB: {profileSize > 200 * 1024}");
        Console.WriteLine($"profile header: {Convert.ToHexString(header[..read])} (length-delimited tag: {headerOk})");
    }

    private static void ReportSession(DotSparkSession session)
    {
        var context = session.Context;
        Console.WriteLine($"samples: {context.SampleCount}");
        Console.WriteLine($"dropped samples: {context.DroppedSamples}");
        Console.WriteLine($"managed methods: {context.ManagedMethods.Count}");
        Console.WriteLine($"gc records: {context.GcRecords.Count}");
        Console.WriteLine($"total pause ms: {context.TotalPauseMs}");
        Console.WriteLine($"samples > 1000: {context.SampleCount > 1000}");
        Console.WriteLine($"managed methods > 100: {context.ManagedMethods.Count > 100}");
    }
}
