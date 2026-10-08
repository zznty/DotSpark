using DotSpark.Game;
using Humanizer;
using NLog;
using Torch.Commands;

namespace DotSpark.Se.Commands;

[Category("dspark")]
public class DSparkCommands : CommandModule
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    private TickWatch? _tickMonitor;
    private Timer? _gcMonitorTimer;
    private int _gcMonitorSeen;

    [Command("tps", "show ticks per second, tick durations and cpu usage")]
    public void Tps()
    {
        var session = Plugin.Instance.Profiler?.Active;
        if (session is null)
        {
            Context.Respond("nothing is collecting right now");
            return;
        }

        var env = session.Environment;
        if (env.TpsLast1M < 0)
        {
            Context.Respond("no tick data yet, try again in a bit");
            return;
        }

        Context.Respond($"TPS from last 1m, 5m, 15m: {env.TpsLast1M:F1}, {env.TpsLast5M:F1}, {env.TpsLast15M:F1}");
        if (env.GameTargetTps > 0)
            Context.Respond($"server target is {env.GameTargetTps:F0} TPS");
        if (env.MsptLast1M is { } mspt)
            Context.Respond($"tick durations (min/med/95%ile/max ms) last 1m: {mspt.Min:F1}/{mspt.Median:F1}/{mspt.Percentile95:F1}/{mspt.Max:F1}");
        Context.Respond($"CPU usage from last 1m, 15m: {env.CpuSystemLast1m:P1}, {env.CpuSystemLast15m:P1} (system)");
        Context.Respond($"CPU usage from last 1m, 15m: {env.CpuProcessLast1m:P1}, {env.CpuProcessLast15m:P1} (process)");
    }

    [Command("health", "show or upload a server health report")]
    public void Health()
    {
        var args = new CommandArgs(Context.Args);
        var session = Plugin.Instance.Profiler?.Active;
        if (session is null)
        {
            Context.Respond("nothing is collecting right now");
            return;
        }

        if (args.Subcommand == "upload")
        {
            UploadHealth(session);
            return;
        }

        if (args.Subcommand == "show")
        {
            ShowHealth(session, args.Has("memory"));
            return;
        }

        OpenHealth(session);
    }

    [Command("gc", "show garbage collector statistics")]
    public void Gc()
    {
        var session = Plugin.Instance.Profiler?.Active;
        if (session is null)
        {
            Context.Respond("nothing is collecting right now");
            return;
        }

        var context = session.Context;
        var uptime = TimeSpan.FromSeconds(session.Environment.UptimeSeconds);
        Context.Respond("garbage collector statistics:");
        for (var gen = 0; gen < 3; gen++)
        {
            var count = context.GcCounts[gen];
            if (count == 0)
            {
                Context.Respond($"  Gen{gen} collector: 0 collections");
                continue;
            }

            var total = TimeSpan.Zero;
            foreach (var record in context.GcRecords)
                if (record is { Generation: var g, Completed: true } && g == gen)
                    total += TimeSpan.FromMilliseconds(record.DurationMs);
            var avg = TimeSpan.FromTicks(total.Ticks / Math.Max(1, count));
            var frequency = TimeSpan.FromSeconds((uptime - total).TotalSeconds / Math.Max(1, count));
            Context.Respond($"  Gen{gen} collector: {avg.TotalMilliseconds:F2} ms avg, {count} total collections, every {frequency.Humanize(2)}");
        }
    }

    [Command("gcmonitor", "toggle live garbage collection notifications")]
    public void GcMonitor()
    {
        if (_gcMonitorTimer is not null)
        {
            _gcMonitorTimer.Dispose();
            _gcMonitorTimer = null;
            Context.Respond("GC monitor disabled");
            return;
        }

        if (Plugin.Instance.Profiler?.Active is null)
        {
            Context.Respond("nothing is collecting right now");
            return;
        }

        _gcMonitorSeen = -1;
        _gcMonitorTimer = new Timer(_ => PollGc(), null, TimeSpan.Zero, TimeSpan.FromSeconds(2));
        Context.Respond("GC monitor enabled");
    }

    [Command("tickmonitor", "toggle tick duration spike notifications")]
    public void TickMonitor()
    {
        if (_tickMonitor is not null)
        {
            _tickMonitor.Dispose();
            _tickMonitor = null;
            Context.Respond("tick monitor disabled");
            return;
        }

        var adapter = Plugin.Instance.Adapter;
        var session = Plugin.Instance.Profiler?.Active;
        if (adapter is null || session is null)
        {
            Context.Respond("nothing is collecting right now");
            return;
        }

        var args = new CommandArgs(Context.Args);
        _tickMonitor = new TickWatch(
            adapter,
            () => Plugin.Instance.Profiler?.Active?.Context.GcRecords.Count ?? 0,
            args.Int("threshold"),
            args.Int("threshold-tick"),
            args.Has("without-gc"),
            s => Context.Respond(s));
        Context.Respond("tick monitor enabled");
    }

    [Command("ping", "show player ping averages")]
    public void Ping()
    {
        if (Plugin.Instance.Pings is not { } pings)
        {
            Context.Respond("ping tracking isn't available right now");
            return;
        }

        var args = new CommandArgs(Context.Args);
        if (args.Value("player") is { } player)
        {
            if (pings.Query(player) is { } match)
                Context.Respond($"Player {match.Name} has {match.Ping} ms ping.");
            else
                Context.Respond($"Ping data is not available for '{player}'.");
            return;
        }

        var summary = pings.CurrentSummary();
        var average = pings.Average;
        if (summary.Total == 0 && pings.Samples == 0)
        {
            Context.Respond("There is not enough data to show ping averages yet. Please try again later.");
            return;
        }

        Context.Respond("Average Pings (min/med/95%ile/max ms) from now, last 15m:");
        Context.Respond($" {summary.Min}/{summary.Median:F0}/{summary.Percentile95:F0}/{summary.Max} ms now; " +
            $"{average.Min:F0}/{average.Median:F0}/{average.Percentile95:F0}/{average.Max:F0} ms 15m");
    }

    [Command("heapsummary", "summarize managed heap usage")]
    public void HeapSummary()
    {
        var args = new CommandArgs(Context.Args);
        if (args.Has("run-gc-before"))
        {
            Context.Respond("running the garbage collector...");
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        var info = GC.GetGCMemoryInfo();
        var lines = new List<string>
        {
            $"heap: {info.HeapSizeBytes.Bytes()} / {info.TotalAvailableMemoryBytes.Bytes()}",
            $"committed: {info.TotalCommittedBytes.Bytes()}, fragmented: {info.FragmentedBytes.Bytes()}",
        };
        var generations = info.GenerationInfo;
        for (var i = 0; i < generations.Length && i < 3; i++)
            lines.Add($"  Gen{i}: {generations[i].SizeAfterBytes.Bytes()}, {GC.CollectionCount(i):N0} collections");

        if (args.Has("save-to-file") && Plugin.Instance.Profiler is { } profiler)
        {
            var path = Path.Combine(profiler.ArtifactsDir, $"heapsummary-{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.txt");
            File.WriteAllLines(path, lines);
            Context.Respond($"heap summary written to: {path}");
            return;
        }

        foreach (var line in lines)
            Context.Respond(line);
    }

    [Command("heapdump", "write a full heap dump to disk")]
    public void HeapDump()
    {
        Context.Respond("heap dumps aren't available in-process; attaching a profiler here would suspend the server");
    }

    private void ShowHealth(DotSparkSession session, bool detailedMemory)
    {
        var env = session.Environment;
        Context.Respond("server health report:");
        if (env.TpsLast1M >= 0)
            Context.Respond($"  TPS last 1m, 5m, 15m: {env.TpsLast1M:F1}, {env.TpsLast5M:F1}, {env.TpsLast15M:F1}");
        Context.Respond($"  CPU last 1m, 15m: {env.CpuProcessLast1m:P1}, {env.CpuProcessLast15m:P1} (process)");
        Context.Respond($"  memory: {env.HeapUsedBytes.Bytes()} / {env.HeapMaxBytes.Bytes()} heap");
        if (detailedMemory && env.GenerationSizes is { Length: >= 3 } sizes)
            Context.Respond($"  generations: Gen0 {sizes[0].Bytes()}, Gen1 {sizes[1].Bytes()}, Gen2 {sizes[2].Bytes()}");
        if (env.DiskTotalBytes > 0)
            Context.Respond($"  disk: {env.DiskUsedBytes.Bytes()} / {env.DiskTotalBytes.Bytes()}");
        if (env.World is { } world)
            Context.Respond($"  world: {world.Players:N0} players, {world.Entities:N0} entities in {world.Chunks:N0} chunks");
    }

    private async void UploadHealth(DotSparkSession session)
    {
        try
        {
            Context.Respond("generating server health report...");
            using var bytebin = new DotSpark.Viewer.BytebinClient(new DotSparkOptions().BytebinUrl);
            var key = await bytebin.PostAsync(session.BuildHealth(), "application/x-spark-health", null);
            Context.Respond("health report:");
            Context.Respond(new DotSparkOptions().ViewerUrl + key);
        }
        catch (Exception e)
        {
            Log.Warn(e, "health upload failed");
            Context.Respond($"health upload failed: {e.Message}");
        }
    }

    private async void OpenHealth(DotSparkSession _)
    {
        try
        {
            if (Plugin.Instance.Live is null)
            {
                Context.Respond("the live viewer isn't running");
                return;
            }

            var live = await Plugin.Instance.Live.StartAsync();
            Context.Respond($"live health dashboard: {live.ViewerUrl}");
        }
        catch (Exception e)
        {
            Log.Warn(e, "health dashboard failed");
            Context.Respond($"health dashboard failed: {e.Message}");
        }
    }

    private void PollGc()
    {
        try
        {
            var records = Plugin.Instance.Profiler?.Active?.Context.GcRecords;
            if (records is null)
                return;
            DotSpark.Collection.GcRecord[] snapshot;
            lock (records)
                snapshot = records.ToArray();
            if (_gcMonitorSeen < 0)
            {
                _gcMonitorSeen = snapshot.Length;
                return;
            }

            for (var i = _gcMonitorSeen; i < snapshot.Length; i++)
            {
                var record = snapshot[i];
                if (!record.Completed)
                    continue;
                var cause = record.Reason.Length == 0 ? string.Empty : $" ({record.Reason})";
                Context.Respond($"Gen{record.Generation} GC{cause} lasting {record.DurationMs:F1} ms");
            }

            _gcMonitorSeen = snapshot.Length;
        }
        catch (Exception e)
        {
            Log.Warn(e, "GC monitor poll failed");
        }
    }

    private sealed class TickWatch : IDisposable
    {
        private const int Window = 60;

        private readonly Func<int> _gcCount;
        private readonly Action<string> _respond;
        private readonly int? _percent;
        private readonly TimeSpan? _absolute;
        private readonly bool _withoutGc;
        private readonly Queue<TimeSpan> _recent = new();
        private TimeSpan _sum;
        private int _lastGcCount;
        private bool _disposed;

        public TickWatch(
            SeGameAdapter adapter, Func<int> gcCount, int? percent, int? absoluteMs, bool withoutGc, Action<string> respond)
        {
            _gcCount = gcCount;
            _respond = respond;
            _percent = percent;
            _absolute = absoluteMs is { } ms ? TimeSpan.FromMilliseconds(ms) : null;
            _withoutGc = withoutGc;
            _lastGcCount = gcCount();
            adapter.TickCompleted += OnTick;
            Adapter = adapter;
        }

        private SeGameAdapter Adapter { get; }

        private void OnTick(TickRecord tick)
        {
            if (_disposed)
                return;

            var gcCount = _gcCount();
            var collected = gcCount != _lastGcCount;
            _lastGcCount = gcCount;
            if (_withoutGc && collected)
            {
                _recent.Clear();
                _sum = TimeSpan.Zero;
                return;
            }

            _recent.Enqueue(tick.Duration);
            _sum += tick.Duration;
            if (_recent.Count > Window)
                _sum -= _recent.Dequeue();

            var average = TimeSpan.FromTicks(_sum.Ticks / _recent.Count);
            var threshold = _absolute ?? average * (1 + (_percent ?? 100) / 100.0);
            if (_recent.Count >= 10 && tick.Duration > threshold)
                _respond($"tick {tick.Tick:N0} took {tick.Duration.Humanize(2)} (average {average.Humanize(2)})");
        }

        public void Dispose()
        {
            _disposed = true;
            Adapter.TickCompleted -= OnTick;
        }
    }
}
