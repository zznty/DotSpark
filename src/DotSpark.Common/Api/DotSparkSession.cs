using DotSpark.Collection;
using DotSpark.Game;
using DotSpark.Sampling;
using DotSpark.Profiler.Abstractions;
using DotSpark.Spark;
using DotSpark.Spark.Proto;
using DotSpark.Symbolication;
using DotSpark.Viewer;
using Google.Protobuf;

namespace DotSpark;

/// <summary>
/// Owns one profiling run: wires the collectors, feeds the sample model from the game adapter's tick
/// stream, and produces spark artifacts. Everything collected is kept — there is no reduced mode.
/// </summary>
public sealed class DotSparkSession : IDisposable
{
    private const string EngineVersion = "dotspark/1.0 (EventPipe sample profiler + CLR events)";

    private readonly IGameAdapter _adapter;
    private readonly DotSparkOptions _options;
    private readonly CollectionContext _context;
    private readonly EventPipeCollector _eventPipe;
    private readonly RuntimeCounterListener? _counters;
    private readonly GcPoller _gcPoller;
    private readonly TickFilter _tickFilter;
    private readonly ThreadGrouper _grouper;
    private readonly long _startUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private readonly long _startTicks = System.Environment.TickCount64;
    private readonly PerfMapResolver _perfMap;
    private bool _perfMapEnabled;
    private long _tickCount;
    private double _lastTickMs;
    private LiveSession? _live;
    private IDotSparkProfilerControl? _sidecar;
    private string _sidecarError = string.Empty;

    public DotSparkSession(IGameAdapter adapter, DotSparkOptions options)
    {
        _adapter = adapter;
        _options = options;
        _grouper = new ThreadGrouper((ThreadGroupingKind)(int)options.Grouping);
        _tickFilter = new TickFilter(options.OnlyTicksOverMs);
        Model = new SampleModel(Random.Shared.Next(-30_000, 30_000));

        var pid = options.Pid != 0 ? options.Pid : System.Environment.ProcessId;
        var modules = NativeModuleMap.FromProcMaps(pid);
        var methods = new ManagedMethodTable();
        _perfMap = new PerfMapResolver(pid);
        _context = new CollectionContext(options, Model, new SymbolResolverChain([
            methods,
            _perfMap,
            new ElfSymbolResolver(modules),
            new UnknownSymbolResolver()
        ]), methods);
        _context.TickFilter = _tickFilter;

        Environment = SparkEnvironment.From(adapter, options);
        _eventPipe = new EventPipeCollector(_context);
        _gcPoller = new GcPoller(_context);
        if (options.EnableRuntimeCounters && _context.IsSelf)
        {
            _counters = new RuntimeCounterListener(_context);
        }
    }

    public SparkEnvironment Environment { get; }

    public SampleModel Model { get; }

    public CollectionContext Context => _context;

    public long StartUnixMs => _startUnixMs;

    public long TickCount => Interlocked.Read(ref _tickCount);

    public string EngineVersionString => EngineVersion;

    public static string DefaultExtension => "sparkprofile";

    public void Start()
    {
        if (_options.EnablePerfMap && OperatingSystem.IsLinux())
        {
            _perfMapEnabled = PerfMapBootstrap.TryEnable(_context.Pid, out _);
            if (_perfMapEnabled)
            {
                _perfMap.Refresh();
            }
        }

        if (_options.EnableProfilerSidecar && _options.ProfilerPath.Length != 0)
        {
            if (ProfilerControlHost.TryConnect(_options.ProfilerPath, out var control, out var error))
            {
                _sidecar = control;
            }
            else
            {
                _sidecarError = error;
            }
        }

        _adapter.TickCompleted += OnTick;
        _eventPipe.Start();
        Model.SetBounds(_startUnixMs, _startUnixMs);
    }

    public SparkEnvironment Stop()
    {
        _adapter.TickCompleted -= OnTick;
        _eventPipe.Stop();
        _counters?.Dispose();
        _gcPoller.Poll();

        var endUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Model.SetBounds(_startUnixMs, endUnixMs);
        FinalizeWindowStatistics();

        Environment.UptimeSeconds = Math.Max(1, (System.Environment.TickCount64 - _startTicks) / 1000);
        Environment.HeapUsedBytes = Math.Max(_context.HeapSizeBytes, GC.GetTotalMemory(false));
        Environment.HeapCommittedBytes = _context.GcCommittedBytes;
        Environment.HeapMaxBytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        Environment.NonHeapUsedBytes = 0;
        Environment.GenerationSizes = _context.GenerationSizes;
        Environment.GcCounts = _context.GcCounts;
        Environment.CpuProcessLast1m = _context.CpuProcessPercent;
        Environment.CpuSystemLast1m = 0;
        Environment.AllocationBytes = _context.AllocationBytes;
        Environment.Series = _context.Series;
        Environment.ServerConfigurations = _adapter.ServerConfigurations;
        Environment.ExtraMetadata = BuildExtraMetadata(endUnixMs);
        Environment.World = _adapter.PollWorldInfo() ?? Environment.World;
        Environment.PlayerCount = _adapter.PlayerCount;

        if (_perfMapEnabled)
        {
            PerfMapBootstrap.Disable(_context.Pid);
        }

        CaptureSidecar();

        return Environment;
    }

    public IDotSparkProfilerControl? Sidecar => _sidecar;

    /// <summary>Folds sidecar counters into the provenance metadata and backfills GC reasons that the
    /// event stream could not provide (the profiler sees GarbageCollectionStarted's reason).</summary>
    private void CaptureSidecar()
    {
        if (_sidecar is null)
        {
            if (_sidecarError.Length != 0)
            {
                _sidecarKeys = [("dotspark.sidecar.error", _sidecarError)];
            }

            return;
        }

        var logPath = _sidecar.GetLogPath();
        var keys = new List<(string Key, string Value)>
        {
            ("dotspark.sidecar.events", _sidecar.GetEventCount().ToString()),
            ("dotspark.sidecar.gc", _sidecar.GetGcCount().ToString()),
            ("dotspark.sidecar.jit", _sidecar.GetJitMethodCount().ToString()),
            ("dotspark.sidecar.log", logPath)
        };

        if (logPath.Length != 0 && File.Exists(logPath))
        {
            var reasons = new List<string>();
            try
            {
                foreach (var line in File.ReadLines(logPath))
                {
                    var parts = line.Split('\t');
                    if (parts.Length >= 3 && parts[1].Contains("Gc", StringComparison.OrdinalIgnoreCase))
                    {
                        reasons.Add(parts[2].Trim());
                    }
                }
            }
            catch (IOException)
            {
            }

            keys.Add(("dotspark.sidecar.gcLogLines", reasons.Count.ToString()));

            for (int i = 0, r = 0; i < _context.GcRecords.Count && r < reasons.Count; i++)
            {
                if (_context.GcRecords[i].Reason.Length != 0)
                {
                    continue;
                }

                _context.GcRecords[i] = _context.GcRecords[i] with { Reason = reasons[r++] };
            }
        }

        _sidecarKeys = keys;
    }

    private List<(string Key, string Value)> _sidecarKeys = [];

    private Dictionary<string, string> BuildExtraMetadata(long endUnixMs)
    {
        var extra = new Dictionary<string, string>(_adapter.ExtraMetadata)
        {
            ["dotspark.engine"] = EngineVersion,
            ["dotspark.samples"] = _context.SampleCount.ToString(),
            ["dotspark.droppedSamples"] = _context.DroppedSamples.ToString(),
            ["dotspark.gcCollections"] = _context.GcRecords.Count.ToString(),
            ["dotspark.totalPauseMs"] = _context.TotalPauseMs.ToString(),
            ["dotspark.perfmap"] = _perfMapEnabled ? "on-demand" : "off",
            ["dotspark.durationMs"] = (endUnixMs - _startUnixMs).ToString()
        };

        if (_eventPipe.LastError.Length != 0)
        {
            extra["dotspark.error"] = _eventPipe.LastError;
        }

        if (_context.GcRecords.Count > 0)
        {
            var last = _context.GcRecords[^1];
            extra["dotspark.lastGc"] = $"{last.Generation}:{last.Reason}:{last.DurationMs:F1}ms";
        }

        foreach (var (key, value) in _sidecarKeys)
        {
            extra[key] = value;
        }

        extra["dotspark.managedMethods"] = _context.ManagedMethods.Count.ToString();

        return extra;
    }

    private void OnTick(TickRecord tick)
    {
        Interlocked.Increment(ref _tickCount);
        _lastTickMs = tick.DurationMs;
        _tickFilter.OnTick(tick);

        if (!_tickFilter.Enabled || _tickFilter.Accept(tick.EndUnixMs))
        {
            var window = Model.WindowOf(tick.EndUnixMs);
            var stats = Model.GetOrAddWindowStatistics(window);
            stats.Ticks++;
            stats.TickDurations.Add(tick.DurationMs);
            if (tick.DurationMs > stats.MsptMax)
            {
                stats.MsptMax = tick.DurationMs;
            }

            // tps is a wall-clock rate (ticks per second of the observed span), never derived from the
            // tick's work duration -- that measures throughput of the tick body, not the tick rate
            var tickStart = tick.EndUnixMs - (long)Math.Max(0, tick.DurationMs);
            stats.ObservedStartUnixMs = stats.ObservedStartUnixMs == 0 ? tickStart : Math.Min(stats.ObservedStartUnixMs, tickStart);
            stats.ObservedEndUnixMs = Math.Max(stats.ObservedEndUnixMs, tick.EndUnixMs);
        }

        var newestWindow = Model.WindowOf(tick.EndUnixMs);
        Model.Prune(newestWindow);
    }

    private void FinalizeWindowStatistics()
    {
        var world = _adapter.PollWorldInfo() ?? Environment.World;
        var averageTick = _adapter.LastTickDurationMs > 0 ? _adapter.LastTickDurationMs : _lastTickMs;
        foreach (var (window, stats) in Model.WindowStatistics)
        {
            if (stats.TickDurations.Count > 0)
            {
                var sorted = stats.TickDurations.ToArray();
                Array.Sort(sorted);
                stats.MsptMedian = RollingAverage.Percentile(sorted, 0.5);
                var span = stats.ObservedEndUnixMs - stats.ObservedStartUnixMs;
                if (span > 0)
                {
                    stats.DurationMs = (int)Math.Clamp(span, 1, int.MaxValue);
                    stats.StartUnixMs = stats.ObservedStartUnixMs;
                    stats.EndUnixMs = stats.ObservedEndUnixMs;
                }

                // one tick's worth of work is not yet reflected in the span, so count it
                var effectiveSpan = stats.DurationMs + stats.MsptMedian;
                stats.Tps = effectiveSpan > 0 ? stats.Ticks * 1000.0 / effectiveSpan : 0;
            }
            else if (averageTick > 0)
            {
                stats.MsptMedian = averageTick;
                stats.MsptMax = Math.Max(stats.MsptMax, averageTick);
            }

            stats.CpuProcess = _context.CpuProcessPercent;
            stats.CpuSystem = 0;
            if (world is { } counts)
            {
                stats.Players = counts.Players;
                stats.Entities = counts.Entities;
                stats.TileEntities = counts.TileEntities;
                stats.Chunks = counts.Chunks;
            }
        }
    }

    public SparkExportOptions BuildExportOptions(SocketChannelInfo? channelInfo = null) => new(
        _options.IntervalMicros,
        _options.Selection,
        _options.Threads,
        (ThreadGroupingKind)(int)_options.Grouping,
        _tickFilter.Enabled,
        _options.OnlyTicksOverMs,
        _tickFilter.IncludedTicks,
        (int)Interlocked.Read(ref _tickCount),
        _options.AllocationMode,
        _options.Comment,
        EngineVersion,
        channelInfo);

    public SamplerData BuildSampler(SocketChannelInfo? channelInfo = null) =>
        SparkDataBuilders.BuildSampler(Model, Environment, BuildExportOptions(channelInfo));

    public HealthData BuildHealth(SocketChannelInfo? channelInfo = null) =>
        SparkDataBuilders.BuildHealth(Model, Environment, channelInfo);

    public HeapData BuildHeap(IReadOnlyList<(string Type, int Instances, long Bytes)> entries) =>
        SparkDataBuilders.BuildHeap(entries, Environment);

    public string SaveSampler(string? path = null)
    {
        var target = path ?? Path.Combine(_options.OutputDirectory, $"dotspark-{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.sparkprofile");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(target))!);
        File.WriteAllBytes(target, BuildSampler().ToByteArray());
        return target;
    }

    public string SaveHealth(string? path = null)
    {
        var target = path ?? Path.Combine(_options.OutputDirectory, $"dotspark-{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.sparkhealth");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(target))!);
        File.WriteAllBytes(target, BuildHealth().ToByteArray());
        return target;
    }

    public LiveSession? Live => _live;

    public async Task<LiveSession> StartLiveAsync(CancellationToken token = default)
    {
        if (_live is not null)
        {
            return _live;
        }

        var keys = TrustedKeyStore.Open(Path.Combine(_options.OutputDirectory, "dotspark-trust.json"));
        _live = await LiveSession.StartAsync(_options, keys, token).ConfigureAwait(false);
        var url = await _live.PublishSamplerAsync(BuildSampler(_live.BuildChannelInfo()), token).ConfigureAwait(false);
        if (_live.ViewerUrl.Length == 0)
        {
            _live.ViewerUrl = url;
        }

        return _live;
    }

    public async Task PublishLiveAsync(CancellationToken token = default)
    {
        if (_live is null)
        {
            return;
        }

        await _live.PublishSamplerAsync(BuildSampler(_live.BuildChannelInfo()), token).ConfigureAwait(false);
        await _live.PublishStatisticsAsync(SparkMetadataBuilders.BuildPlatformStatistics(Environment), SparkMetadataBuilders.BuildSystem(Environment), token).ConfigureAwait(false);
    }

    public void Dispose()
    {
        _sidecar = null;
        _eventPipe.Dispose();
        _counters?.Dispose();
        _gcPoller.Dispose();
        _context.Dispose();
        _live?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _adapter.Dispose();
    }
}
