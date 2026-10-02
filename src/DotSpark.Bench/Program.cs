using System.Globalization;
using System.Text;
using DotSpark.Game;
using DotSpark.Sampling;
using DotSpark.Spark.Proto;

namespace DotSpark.Bench;

internal sealed class BenchOptions
{
    public const string Usage =
        """
        usage: dotspark-bench [--ticks <n>] [--duration <s>] [--tps <n>] [--entities <n>] [--stall-every <n>] [--stall-ms <n>]
                             [--gc-pressure <MB>] [--out <dir>] [--collect] [--live] [--grouping by-pool|by-name|as-one]
                             [--only-ticks-over <ms>] [--profile-out <file>]
                             [--background] [--retain <windows>] [--snapshot-every <seconds>]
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
    public bool Background;
    public int RetainWindows;
    public double SnapshotEverySeconds;

    /// <summary>Unbounded when only ticks were requested, 30 s otherwise; whichever limit is hit first ends the loop.</summary>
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
                case "--background":
                    options.Background = true;
                    break;
                case "--retain":
                    options.RetainWindows = (int)ParseLong(Value(), current);
                    break;
                case "--snapshot-every":
                    options.SnapshotEverySeconds = ParseDouble(Value(), current);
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

        if (options.RetainWindows != 0 && options.RetainWindows < 2)
        {
            throw new ArgumentException("--retain must be >= 2 windows (the ring holds the newest 60s window plus the preceding ones)");
        }

        if (options.SnapshotEverySeconds < 0)
        {
            throw new ArgumentException("--snapshot-every must be >= 0 (0 disables periodic snapshots)");
        }

        if (options.SnapshotEverySeconds > 0 && !options.Background && !options.Collect && !options.Live)
        {
            throw new ArgumentException("--snapshot-every needs a running session (--background, --collect or --live)");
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
        using var timeline = new TickTimelineCheck(options, module.Timeline);
        DotSparkSession? session = null;
        try
        {
            if (options.Collect || options.Live || options.Background)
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

            var snapshots = 0;
            if (session is not null && options.SnapshotEverySeconds > 0)
            {
                snapshots = RunWithSnapshots(loop, session, options);
            }
            else
            {
                loop.Join();
            }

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
                else if (options.ProfileOut is not null)
                {
                    var profile = session.SaveSampler(options.ProfileOut);
                    Console.WriteLine($"profile: {profile} ({new FileInfo(profile).Length} bytes)");
                }

                ReportSession(session);
                ReportRing(session, options, snapshots);
            }

            server.Report();
            timeline.Report();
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
        Background = options.Background,
        BackgroundWindows = options.RetainWindows > 0 ? options.RetainWindows : SampleModel.DefaultHistoryWindows,

        // the benchmark is the end-to-end harness: it exercises the bundled sidecar attach path too
        EnableProfilerSidecar = true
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

    private readonly record struct RingSnapshot(
        int Windows,
        int Nodes,
        long Samples,
        int OldestWindow,
        int NewestWindow,
        int NewestTicks);

    /// <summary>Runs the tick loop to completion, exporting a snapshot every <c>--snapshot-every</c> seconds without interrupting collection (the counts must keep growing).</summary>
    private static int RunWithSnapshots(Thread loop, DotSparkSession session, BenchOptions options)
    {
        var sliceMs = (int)Math.Max(100, options.SnapshotEverySeconds * 1000);
        var series = new List<RingSnapshot>();
        while (!loop.Join(sliceMs))
        {
            series.Add(TakeCheckedSnapshot(session, options, series.Count + 1, series));
        }

        // the loop has stopped but the session has not: the last snapshot still holds the newest window
        series.Add(TakeCheckedSnapshot(session, options, series.Count + 1, series));
        ReportRingSeries(series);
        return series.Count;
    }

    private static RingSnapshot TakeCheckedSnapshot(
        DotSparkSession session,
        BenchOptions options,
        int index,
        List<RingSnapshot> previous)
    {
        var path = Path.Combine(options.Out, "snapshots", $"snapshot-{index:D3}.sparkprofile");
        var written = session.TakeSnapshot(path);
        var (windows, nodes, samples) = session.Ring;
        var data = SamplerData.Parser.ParseFrom(File.ReadAllBytes(written));

        var oldest = int.MaxValue;
        var newest = int.MinValue;
        var uncovered = 0;
        foreach (var id in data.TimeWindows)
        {
            if (id < oldest)
            {
                oldest = id;
            }

            if (id > newest)
            {
                newest = id;
            }

            if (!data.TimeWindowStatistics.ContainsKey(id))
            {
                uncovered++;
            }
        }

        var newestTicks = newest == int.MinValue ? 0 : data.TimeWindowStatistics[newest].Ticks;
        var cap = options.RetainWindows > 0 ? options.RetainWindows : SampleModel.DefaultHistoryWindows;
        Console.WriteLine(
            $"snapshot {index}: windows={windows}/{cap} nodes={nodes} samples={samples} " +
            $"timeWindows={data.TimeWindows.Count} uncoveredStats={uncovered} newestWindow={newest} newestTicks={newestTicks} path={written}");

        if (data.TimeWindows.Count == 0)
        {
            throw new InvalidOperationException($"snapshot {index}: SamplerData carries no time_windows");
        }

        if (uncovered > 0)
        {
            throw new InvalidOperationException(
                $"snapshot {index}: {uncovered} time_windows id(s) lack a time_window_statistics entry");
        }

        if (windows <= 0)
        {
            throw new InvalidOperationException($"snapshot {index}: ring retained no windows");
        }

        if (windows > cap)
        {
            throw new InvalidOperationException(
                $"snapshot {index}: retained {windows} windows exceeds the {cap}-window ring cap");
        }

        if (previous.Count > 0 && samples <= previous[^1].Samples)
        {
            throw new InvalidOperationException(
                $"snapshot {index}: samples did not increase ({previous[^1].Samples} -> {samples}); snapshotting must not interrupt collection");
        }

        return new RingSnapshot(windows, nodes, samples, oldest, newest, newestTicks);
    }

    private static void ReportRingSeries(List<RingSnapshot> series)
    {
        var builder = new StringBuilder($"ring series (windows,nodes,samples) x{series.Count}:");
        foreach (var snapshot in series)
        {
            builder.Append($" ({snapshot.Windows},{snapshot.Nodes},{snapshot.Samples})");
        }

        Console.WriteLine(builder.ToString());

        var rotated = series[^1].OldestWindow > series[0].OldestWindow;
        var nodesGrewEveryStep = true;
        for (var i = 1; i < series.Count; i++)
        {
            if (series[i].Nodes <= series[i - 1].Nodes)
            {
                nodesGrewEveryStep = false;
            }
        }

        var final = series[^1];
        Console.WriteLine(
            $"ring rotation observed: {rotated} (oldest window {series[0].OldestWindow} -> {final.OldestWindow}); " +
            $"nodes grew every step: {nodesGrewEveryStep}; final newest window {final.NewestWindow} ticks={final.NewestTicks}");

        if (rotated && nodesGrewEveryStep)
        {
            throw new InvalidOperationException("ring rotated but the node count grew monotonically across every snapshot");
        }

        if (final.NewestTicks <= 0)
        {
            throw new InvalidOperationException(
                $"final snapshot's newest window {final.NewestWindow} carries no ticks");
        }
    }

    private static void ReportRing(DotSparkSession session, BenchOptions options, int snapshots)
    {
        var (windows, nodes, samples) = session.Ring;
        var cap = options.RetainWindows > 0 ? options.RetainWindows : SampleModel.DefaultHistoryWindows;
        Console.WriteLine(
            $"ring: retainedWindows={windows} cap={cap} nodes={nodes} samples={samples} snapshots={snapshots} background={session.Background}");
    }
}
