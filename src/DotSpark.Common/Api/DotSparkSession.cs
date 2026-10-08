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

public sealed class DotSparkSession : IDisposable
{
    private const string EngineVersion = "dotspark/1.0 (EventPipe sample profiler + CLR events)";

    private static readonly TimeSpan CpuSampleInterval = TimeSpan.FromSeconds(1);

    private readonly IGameAdapter _adapter;
    private readonly DotSparkOptions _options;
    private readonly CollectionContext _context;
    private readonly EventPipeCollector _eventPipe;
    private readonly RuntimeCounterListener? _counters;
    private readonly GcPoller _gcPoller;
    private readonly TickFilter _tickFilter;
    private readonly ThreadGrouper _grouper;
    private readonly DateTimeOffset _startTime = DateTimeOffset.UtcNow;
    private readonly PerfMapResolver _perfMap;
    private readonly CpuSampleHistory _cpuHistory = new();
    private Timer? _pruneTimer;
    private Timer? _cpuTimer;
    private bool _perfMapEnabled;
    private long _tickCount;
    private TimeSpan _lastTick;
    private TimeSpan _snapshotAge;
    private CpuSample _lastCpuSample;
    private DateTimeOffset _lastCpuSampleTime;
    private LiveSession? _live;
    private IDotSparkProfilerControl? _sidecar;
    private string _sidecarError = string.Empty;
    private string _sidecarLogPath = string.Empty;
    private string _sidecarMode = "off";
    private SidecarLogTailer? _sidecarLog;
    private IPhaseTimelineSource? _phaseSource;
    private List<(string Key, string Value)> _sidecarKeys = [];

    public DotSparkSession(IGameAdapter adapter, DotSparkOptions options)
    {
        _adapter = adapter;
        _options = options;
        _grouper = new ThreadGrouper((ThreadGroupingKind)(int)options.Grouping);
        _tickFilter = new TickFilter(TimeSpan.FromMilliseconds(options.OnlyTicksOverMs));
        Model = new SampleModel(Random.Shared.Next(-30_000, 30_000), options.BackgroundWindows);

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
            _counters = new RuntimeCounterListener(_context);
    }

    public SparkEnvironment Environment { get; }

    public SampleModel Model { get; }

    public CollectionContext Context => _context;

    public DateTimeOffset StartTime => _startTime;

    public long TickCount => Interlocked.Read(ref _tickCount);

    public string EngineVersionString => EngineVersion;

    public static string DefaultExtension => "sparkprofile";

    public (int Windows, int Nodes, long Samples) Ring => (Model.RetainedWindowCount, Model.NodeCount, _context.SampleCount);

    public bool Background => _options.Background;

    public IDotSparkProfilerControl? Sidecar => _sidecar;

    public LiveSession? Live => _live;

    public void Start()
    {
        if (_options.EnablePerfMap && OperatingSystem.IsLinux())
        {
            _perfMapEnabled = PerfMapBootstrap.TryEnable(_context.Pid) is null;
            if (_perfMapEnabled)
                _perfMap.Refresh();
        }

        StartSidecar();

        _adapter.TickCompleted += OnTick;

        if (_adapter.PhaseTimeline is { Phases.Count: > 0 } phases)
        {
            _phaseSource = phases;
            _context.Timeline.RegisterPhases(phases.Phases);
            phases.TickPhases += OnTickPhases;
        }

        _eventPipe.Start();
        var startMs = _startTime.ToUnixTimeMilliseconds();
        Model.SetBounds(startMs, startMs);

        // Without a game tick loop nothing rotates the windows and history would grow unbounded.
        var pruneInterval = TimeSpan.FromSeconds(Math.Max(1, _options.PruneIntervalSeconds));
        _pruneTimer = new Timer(_ => Model.PruneAt(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), null, pruneInterval, pruneInterval);
        _cpuTimer = new Timer(_ => SampleCpu(), null, CpuSampleInterval, CpuSampleInterval);
    }

    public string TakeSnapshot(string? path = null)
    {
        var now = DateTimeOffset.UtcNow;
        RefreshForExport(now, ExportStart);
        _snapshotAge = now - _startTime;

        var target = path ?? Path.Combine(
            _options.OutputDirectory,
            $"dotspark-snapshot-{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.sparkprofile");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(target))!);
        File.WriteAllBytes(target, BuildSampler().ToByteArray());
        return target;
    }

    public SparkEnvironment Stop()
    {
        _pruneTimer?.Dispose();
        _pruneTimer = null;
        _cpuTimer?.Dispose();
        _cpuTimer = null;
        if (_phaseSource is not null)
            _phaseSource.TickPhases -= OnTickPhases;

        _adapter.TickCompleted -= OnTick;
        _eventPipe.Stop();
        _counters?.Dispose();
        _gcPoller.Poll();

        var endTime = DateTimeOffset.UtcNow;
        RefreshForExport(endTime, _startTime);

        _sidecarLog?.Poll();
        _sidecarLog?.Dispose();
        _sidecarLog = null;

        if (_perfMapEnabled)
            PerfMapBootstrap.Disable(_context.Pid);

        return Environment;
    }

    // Everything an export reads must reflect the moment of export, not session start:
    // retained windows, per-window statistics, world/cpu/sidecar facts. Snapshots, stops
    // and live publishes all go through here; only the artifact writing differs.
    private DateTimeOffset ExportStart =>
        Model.StartUnixMs == 0 ? _startTime : DateTimeOffset.FromUnixTimeMilliseconds(Model.StartUnixMs);

    private void RefreshForExport(DateTimeOffset now, DateTimeOffset start)
    {
        var nowMs = now.ToUnixTimeMilliseconds();

        // An export must never exceed the cap: the prune timer may not have run since a window boundary passed.
        Model.PruneAt(nowMs);
        Model.SetBounds(start.ToUnixTimeMilliseconds(), nowMs);
        _gcPoller.Poll();
        _sidecarLog?.Poll();
        FinalizeWindowStatistics();
        UpdateEnvironment(now);
    }

    private void UpdateEnvironment(DateTimeOffset endTime)
    {
        Environment.UptimeSeconds = Math.Max(1, (long)(endTime - _startTime).TotalSeconds);
        Environment.HeapUsedBytes = Math.Max(_context.HeapSizeBytes, GC.GetTotalMemory(false));
        Environment.HeapCommittedBytes = _context.GcCommittedBytes;
        Environment.HeapMaxBytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        Environment.NonHeapUsedBytes = 0;
        Environment.GenerationSizes = _context.GenerationSizes;
        Environment.GcCounts = _context.GcCounts;
        var memory = HostProbe.ReadMemory();
        Environment.PhysicalUsedBytes = memory.PhysicalUsedBytes;
        Environment.PhysicalTotalBytes = memory.PhysicalTotalBytes;
        Environment.SwapUsedBytes = memory.SwapUsedBytes;
        Environment.SwapTotalBytes = memory.SwapTotalBytes;

        var process1m = _cpuHistory.MeanOver(endTime - TimeSpan.FromMinutes(1), endTime, system: false);
        Environment.CpuProcessLast1m = process1m >= 0 ? process1m : _context.CpuProcessPercent;
        Environment.CpuProcessLast15m = _cpuHistory.MeanOver(endTime - TimeSpan.FromMinutes(15), endTime, system: false);
        Environment.CpuSystemLast1m = _cpuHistory.MeanOver(endTime - TimeSpan.FromMinutes(1), endTime, system: true);
        Environment.CpuSystemLast15m = _cpuHistory.MeanOver(endTime - TimeSpan.FromMinutes(15), endTime, system: true);

        Environment.TpsLast1M = WindowRollups.Tps(Model, 1);
        Environment.TpsLast5M = WindowRollups.Tps(Model, 5);
        Environment.TpsLast15M = WindowRollups.Tps(Model, 15);
        Environment.MsptLast1M = WindowRollups.Mspt(Model, 1);
        Environment.MsptLast5M = WindowRollups.Mspt(Model, 5);
        Environment.GameTargetTps = _adapter.GameTargetTps;
        Environment.GameMaxIdealMspt = _adapter.GameMaxIdealMspt;
        Environment.AllocationBytes = _context.AllocationBytes;
        Environment.Series = _context.Series;
        Environment.ServerConfigurations = _adapter.ServerConfigurations;
        Environment.World = _adapter.PollWorldInfo() ?? Environment.World;
        Environment.PlayerCount = _adapter.PlayerCount;

        CaptureSidecar();
        Environment.ExtraMetadata = BuildExtraMetadata(endTime);
    }

    private void StartSidecar()
    {
        if (!_options.EnableProfilerSidecar)
            return;

        var library = SidecarAttach.Locate(_options.SidecarLibraryPath);
        if (library is null)
        {
            _sidecarError = "sidecar library not found";
            return;
        }

        // A successful load only proves the module is present; "active" needs the profiler initialized here.
        if (TryControl() is { } control)
        {
            _sidecar = control;
            _sidecarLogPath = control.GetLogPath();
            _sidecarMode = "inproc";
            StartSidecarTailer();
            return;
        }

        // A process carries the profiler once; re-attaching to ourselves is pointless (the probe above
        // already proves it is not active here). The path travels to another process, so it must be absolute.
        if (_context.Pid != System.Environment.ProcessId && SidecarAttach.IsLoaded(_context.Pid))
        {
            _sidecarError = $"sidecar already loaded in target {_context.Pid}; a profiler attaches once per process (set SidecarLogPath to reuse its log)";
            _sidecarMode = "already-loaded";
            return;
        }

        var logPath = Path.GetFullPath(_options.SidecarLogPath is { Length: > 0 } configured
            ? configured
            : Path.Combine(_options.OutputDirectory, $"dotspark-sidecar-{_context.Pid}.log"));

        try
        {
            SidecarAttach.Attach(
                _context.Pid,
                library,
                logPath,
                TimeSpan.FromSeconds(Math.Max(1, _options.SidecarAttachTimeoutSeconds)));
        }
        catch (Exception ex)
        {
            _sidecarError = ex.Message;
            return;
        }

        _sidecarLogPath = logPath;
        _sidecarMode = "attached";
        StartSidecarTailer();

        if (_context.Pid == System.Environment.ProcessId && TryControl() is { } attached)
        {
            _sidecar = attached;
            _sidecarLogPath = attached.GetLogPath() is { Length: > 0 } live ? live : logPath;
            _sidecarMode = "attached-inproc";
        }
    }

    private void StartSidecarTailer()
    {
        _sidecarLog?.Dispose();
        _sidecarLog = _sidecarLogPath.Length == 0 ? null : new SidecarLogTailer(_sidecarLogPath, _context.Timeline);
    }

    private void OnTickPhases(TickPhaseSample sample) => _context.Timeline.AddTick(sample);

    private static IDotSparkProfilerControl? TryControl()
    {
        IDotSparkProfilerControl candidate;
        try
        {
            candidate = ProfilerControlHost.Connect();
        }
        catch (Exception)
        {
            return null;
        }

        try
        {
            if (candidate.GetLogPath().Length == 0 && candidate.GetEventCount() == 0)
                return null;
        }
        catch (Exception)
        {
            return null;
        }

        return candidate;
    }

    private void CaptureSidecar()
    {
        if (_sidecar is null && _sidecarMode is not ("attached" or "already-loaded"))
        {
            _sidecarKeys = _sidecarError.Length != 0
                ? [("dotspark.sidecar.mode", "failed"), ("dotspark.sidecar.error", _sidecarError)]
                : [];
            return;
        }

        var logPath = _sidecar?.GetLogPath() is { Length: > 0 } inProcessLog
            ? inProcessLog
            : _sidecarLogPath.Length != 0
                ? _sidecarLogPath
                : Path.GetFullPath(_options.SidecarLogPath);
        var keys = new List<(string Key, string Value)>
        {
            ("dotspark.sidecar.mode", _sidecarMode),
            ("dotspark.sidecar.log", logPath)
        };

        if (_sidecar is not null)
        {
            keys.Add(("dotspark.sidecar.events", _sidecar.GetEventCount().ToString()));
            keys.Add(("dotspark.sidecar.gc", _sidecar.GetGcCount().ToString()));
            keys.Add(("dotspark.sidecar.jit", _sidecar.GetJitMethodCount().ToString()));
        }

        if (logPath.Length != 0 && File.Exists(logPath))
        {
            var reasons = new List<string>();
            try
            {
                foreach (var line in File.ReadLines(logPath))
                {
                    var parts = line.Split('\t');
                    if (parts.Length < 3 || !parts[1].Equals("gc-started", StringComparison.Ordinal))
                        continue;

                    var detail = parts[2].Trim();
                    var space = detail.IndexOf(' ');
                    reasons.Add(space > 0 ? detail[..space] : detail);
                }
            }
            catch (IOException)
            {
            }

            keys.Add(("dotspark.sidecar.gcLogLines", reasons.Count.ToString()));

            for (int i = 0, r = 0; i < _context.GcRecords.Count && r < reasons.Count; i++)
            {
                if (_context.GcRecords[i].Reason.Length != 0)
                    continue;

                _context.GcRecords[i] = _context.GcRecords[i] with { Reason = reasons[r++] };
            }
        }

        _sidecarKeys = keys;
    }

    private Dictionary<string, string> BuildExtraMetadata(DateTimeOffset endTime)
    {
        var extra = new Dictionary<string, string>(_adapter.ExtraMetadata)
        {
            ["dotspark.engine"] = EngineVersion,
            ["dotspark.retainedWindows"] = Model.RetainedWindowCount.ToString(),
            ["dotspark.ringWindows"] = Model.HistoryWindows.ToString(),
            ["dotspark.nodes"] = Model.NodeCount.ToString(),
            ["dotspark.samples"] = _context.SampleCount.ToString(),
            ["dotspark.droppedSamples"] = _context.DroppedSamples.ToString(),
            ["dotspark.gcCollections"] = _context.GcRecords.Count.ToString(),
            ["dotspark.totalPauseMs"] = _context.TotalPauseMs.ToString(),
            ["dotspark.perfmap"] = _perfMapEnabled ? "on-demand" : "off",
            ["dotspark.durationMs"] = ((long)(endTime - _startTime).TotalMilliseconds).ToString()
        };

        if (_eventPipe.LastError.Length != 0)
            extra["dotspark.error"] = _eventPipe.LastError;

        if (_snapshotAge > TimeSpan.Zero)
            extra["dotspark.snapshotAgeMs"] = ((long)_snapshotAge.TotalMilliseconds).ToString();

        if (_context.GcRecords.Count > 0)
        {
            var last = _context.GcRecords[^1];
            extra["dotspark.lastGc"] = $"{last.Generation}:{last.Reason}:{last.DurationMs:F1}ms";
        }

        foreach (var (key, value) in _sidecarKeys)
            extra[key] = value;

        extra["dotspark.managedMethods"] = _context.ManagedMethods.Count.ToString();

        if (_context.Timeline.HasData)
        {
            extra["dotspark.timeline.ticks"] = _context.Timeline.TickCount.ToString();
            extra["dotspark.timeline.worstResidualMs"] = _context.Timeline.WorstResidual.TotalMilliseconds.ToString("F3");
            extra["dotspark.timeline.violations"] = _context.Timeline.ViolationCount.ToString();
            extra["dotspark.timeline.toleranceMs"] = _context.Timeline.Tolerance.TotalMilliseconds.ToString("F3");
        }

        if (_phaseSource is not null)
        {
            foreach (var (method, outcome) in _phaseSource.InstrumentationProvenance)
                extra[$"dotspark.instrument.{method}"] = outcome;
        }

        if (_sidecarLog is not null)
            extra["dotspark.sidecar.suspendBands"] = _sidecarLog.SuspendBands.ToString();

        return extra;
    }

    private void OnTick(TickRecord tick)
    {
        Interlocked.Increment(ref _tickCount);
        _lastTick = tick.Duration;
        _tickFilter.OnTick(tick);

        if (!_tickFilter.Enabled || _tickFilter.Accept(tick.EndTime))
        {
            var window = Model.WindowOf(tick.EndTime.ToUnixTimeMilliseconds());
            var stats = Model.GetOrAddWindowStatistics(window);
            stats.Ticks++;
            stats.TickDurations.Add(tick.Duration.TotalMilliseconds);
            if (tick.Duration.TotalMilliseconds > stats.MsptMax)
                stats.MsptMax = tick.Duration.TotalMilliseconds;

            // Tps is a wall-clock rate over the observed span, never derived from the tick body's duration.
            var tickStart = (tick.EndTime - tick.Duration).ToUnixTimeMilliseconds();
            stats.ObservedStartUnixMs = stats.ObservedStartUnixMs == 0 ? tickStart : Math.Min(stats.ObservedStartUnixMs, tickStart);
            stats.ObservedEndUnixMs = Math.Max(stats.ObservedEndUnixMs, tick.EndTime.ToUnixTimeMilliseconds());
        }

        var newestWindow = Model.WindowOf(tick.EndTime.ToUnixTimeMilliseconds());
        Model.Prune(newestWindow);
    }

    private void SampleCpu()
    {
        var now = DateTimeOffset.UtcNow;
        var sample = HostProbe.ReadCpu(_context.Pid);
        if (_lastCpuSampleTime != default)
        {
            var span = now - _lastCpuSampleTime;
            var totalDelta = sample.TotalMs - _lastCpuSample.TotalMs;
            if (span > TimeSpan.Zero && totalDelta > 0)
            {
                var process = (sample.ProcessMs - _lastCpuSample.ProcessMs) / (double)totalDelta;
                var idleDelta = sample.IdleMs - _lastCpuSample.IdleMs;
                _cpuHistory.Add(
                    now,
                    span,
                    Math.Clamp(process, 0, 1),
                    Math.Clamp((totalDelta - idleDelta) / (double)totalDelta, 0, 1));
            }
        }

        _lastCpuSample = sample;
        _lastCpuSampleTime = now;
    }

    private void FinalizeWindowStatistics()
    {
        foreach (var retained in Model.SnapshotWindows(out _))
            Model.GetOrAddWindowStatistics(retained);

        var world = _adapter.PollWorldInfo() ?? Environment.World;
        var averageTick = _adapter.LastTickDuration > TimeSpan.Zero ? _adapter.LastTickDuration : _lastTick;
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

                var effectiveSpan = stats.DurationMs + stats.MsptMedian;
                stats.Tps = effectiveSpan > 0 ? stats.Ticks * 1000.0 / effectiveSpan : 0;
            }
            else if (averageTick > TimeSpan.Zero)
            {
                stats.MsptMedian = averageTick.TotalMilliseconds;
                stats.MsptMax = Math.Max(stats.MsptMax, averageTick.TotalMilliseconds);
            }

            // Window CPU comes from samples inside the window so metric series and widgets agree.
            var windowProcess = _cpuHistory.MeanOver(
                DateTimeOffset.FromUnixTimeMilliseconds(stats.StartUnixMs),
                DateTimeOffset.FromUnixTimeMilliseconds(stats.EndUnixMs), system: false);
            if (windowProcess >= 0)
            {
                stats.CpuProcess = windowProcess;
                stats.CpuSystem = _cpuHistory.MeanOver(
                    DateTimeOffset.FromUnixTimeMilliseconds(stats.StartUnixMs),
                    DateTimeOffset.FromUnixTimeMilliseconds(stats.EndUnixMs), system: true);
            }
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
        SparkDataBuilders.BuildSampler(Model, Environment, BuildExportOptions(channelInfo), _context.Timeline.Build());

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

    public async Task<LiveSession> StartLiveAsync(CancellationToken token = default)
    {
        if (_live is not null)
            return _live;

        var keys = TrustedKeyStore.Open(Path.Combine(_options.OutputDirectory, "dotspark-trust.json"));
        _live = await LiveSession.StartAsync(_options, keys, token).ConfigureAwait(false);
        RefreshForExport(DateTimeOffset.UtcNow, ExportStart);
        var url = await _live.PublishSamplerAsync(BuildSampler(_live.BuildChannelInfo()), token).ConfigureAwait(false);
        if (_live.ViewerUrl.Length == 0)
            _live.ViewerUrl = url;

        return _live;
    }

    public async Task PublishLiveAsync(CancellationToken token = default)
    {
        if (_live is null)
            return;

        var now = DateTimeOffset.UtcNow;
        RefreshForExport(now, ExportStart);
        var sampler = _live.IsSamplerUploadDue(now) ? BuildSampler(_live.BuildChannelInfo()) : null;
        var platformStatistics = SparkMetadataBuilders.BuildPlatformStatistics(Environment);
        var systemStatistics = SparkMetadataBuilders.BuildSystem(Environment);

        await _live.PublishAsync(sampler, platformStatistics, systemStatistics, token).ConfigureAwait(false);
    }

    public void Dispose()
    {
        _sidecarLog?.Dispose();
        _sidecarLog = null;
        _sidecar = null;
        _eventPipe.Dispose();
        _counters?.Dispose();
        _gcPoller.Dispose();
        _context.Dispose();
        _live?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _adapter.Dispose();
    }
}
