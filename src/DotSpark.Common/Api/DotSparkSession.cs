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

/// <summary>Owns one profiling run: wires the collectors, feeds the sample model from the adapter's tick stream,
/// and produces spark artifacts. Everything collected is kept — there is no reduced mode.</summary>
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
    private Timer? _pruneTimer;
    private readonly PerfMapResolver _perfMap;
    private bool _perfMapEnabled;
    private long _tickCount;
    private double _lastTickMs;
    private LiveSession? _live;
    private IDotSparkProfilerControl? _sidecar;
    private string _sidecarError = string.Empty;
    private string _sidecarLogPath = string.Empty;
    private string _sidecarMode = "off";
    private SidecarLogTailer? _sidecarLog;
    private IPhaseTimelineSource? _phaseSource;

    public DotSparkSession(IGameAdapter adapter, DotSparkOptions options)
    {
        _adapter = adapter;
        _options = options;
        _grouper = new ThreadGrouper((ThreadGroupingKind)(int)options.Grouping);
        _tickFilter = new TickFilter(options.OnlyTicksOverMs);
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

        StartSidecar();

        _adapter.TickCompleted += OnTick;

        if (_adapter.PhaseTimeline is { Phases.Count: > 0 } phases)
        {
            _phaseSource = phases;
            _context.Timeline.RegisterPhases(phases.Phases);
            phases.TickPhases += OnTickPhases;
        }

        _eventPipe.Start();
        Model.SetBounds(_startUnixMs, _startUnixMs);

        // ring-buffer hygiene: without a game tick loop nothing rotates the windows and history would grow unbounded
        var pruneInterval = TimeSpan.FromSeconds(Math.Max(1, _options.PruneIntervalSeconds));
        _pruneTimer = new Timer(_ => Model.PruneAt(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), null, pruneInterval, pruneInterval);
        _cpuTimer = new Timer(_ => SampleCpu(), null, CpuSampleInterval, CpuSampleInterval);
    }

    /// <summary>Rolling-profiler view: retained windows and live node count.</summary>
    public (int Windows, int Nodes, long Samples) Ring => (Model.RetainedWindowCount, Model.NodeCount, _context.SampleCount);

    public bool Background => _options.Background;

    /// <summary>Exports the retained history without interrupting collection (spark's background profiler keeps
    /// running after a profile is taken). Returns the written path.</summary>
    public string TakeSnapshot(string? path = null)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        // an export must never exceed the cap: the prune timer may not have run since a window boundary passed
        Model.PruneAt(now);
        Model.SetBounds(Model.StartUnixMs == 0 ? _startUnixMs : Model.StartUnixMs, now);
        _snapshotMarker = now - _startUnixMs;
        _gcPoller.Poll();
        _sidecarLog?.Poll();
        FinalizeWindowStatistics();
        UpdateEnvironment(now);

        var target = path ?? Path.Combine(
            _options.OutputDirectory,
            $"dotspark-snapshot-{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.sparkprofile");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(target))!);
        File.WriteAllBytes(target, BuildSampler().ToByteArray());
        return target;
    }

    private long _snapshotMarker;

    // host facts: memory is instantaneous, CPU needs two cumulative readings, so each sample is the delta from
    // the previous one, weighted by the span it covered
    private static readonly TimeSpan CpuSampleInterval = TimeSpan.FromSeconds(1);

    private CpuSample _lastCpuSample;
    private long _lastCpuSampleUnixMs;
    private readonly CpuSampleHistory _cpuHistory = new();
    private Timer? _cpuTimer;

    public SparkEnvironment Stop()
    {
        _pruneTimer?.Dispose();
        _pruneTimer = null;
        _cpuTimer?.Dispose();
        _cpuTimer = null;
        if (_phaseSource is not null)
        {
            _phaseSource.TickPhases -= OnTickPhases;
        }

        _adapter.TickCompleted -= OnTick;
        _eventPipe.Stop();
        _counters?.Dispose();
        _gcPoller.Poll();

        var endUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Model.PruneAt(endUnixMs);
        Model.SetBounds(_startUnixMs, endUnixMs);
        FinalizeWindowStatistics();
        UpdateEnvironment(endUnixMs);

        _sidecarLog?.Poll();
        _sidecarLog?.Dispose();
        _sidecarLog = null;

        if (_perfMapEnabled)
        {
            PerfMapBootstrap.Disable(_context.Pid);
        }

        return Environment;
    }

    private void UpdateEnvironment(long endUnixMs)
    {
        Environment.UptimeSeconds = Math.Max(1, (System.Environment.TickCount64 - _startTicks) / 1000);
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

        // span-weighted 1m/15m means; the counter listener's value is the fallback when the profiler has not sampled yet
        var process1m = _cpuHistory.MeanOver(endUnixMs - 60_000, endUnixMs, system: false);
        Environment.CpuProcessLast1m = process1m >= 0 ? process1m : _context.CpuProcessPercent;
        Environment.CpuProcessLast15m = _cpuHistory.MeanOver(endUnixMs - 900_000, endUnixMs, system: false);
        Environment.CpuSystemLast1m = _cpuHistory.MeanOver(endUnixMs - 60_000, endUnixMs, system: true);
        Environment.CpuSystemLast15m = _cpuHistory.MeanOver(endUnixMs - 900_000, endUnixMs, system: true);

        // rolling 1m/5m/15m values the viewer's TPS/MSPT widgets read, from the windows' pooled tick durations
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

        // sidecar state must be folded in before the metadata dictionary is materialised
        CaptureSidecar();
        Environment.ExtraMetadata = BuildExtraMetadata(endUnixMs);
    }

    public IDotSparkProfilerControl? Sidecar => _sidecar;

    /// <summary>Sidecar bring-up: reuse an already-loaded profiler, else attach the bundled NativeAOT library through
    /// the CLR attach API. Both paths are best effort; the outcome lands in <c>dotspark.sidecar.*</c>.</summary>
    private void StartSidecar()
    {
        if (!_options.EnableProfilerSidecar)
        {
            return;
        }

        var library = SidecarAttach.Locate(_options.SidecarLibraryPath);
        if (library is null)
        {
            _sidecarError = "sidecar library not found; publish src/DotSpark.Profiler or set SidecarLibraryPath/DOTSPARK_PROFILER";
            return;
        }

        // A successful load only proves the module is present; "active" means the profiler is initialized in this process.
        if (TryControl(library, out var control) && control is not null)
        {
            _sidecar = control;
            _sidecarLogPath = control.GetLogPath();
            _sidecarMode = "inproc";
            StartSidecarTailer();
            return;
        }

        // the path travels to another process, so it must be absolute (a relative path would resolve against the target's cwd)
        // A process carries the profiler once: attaching to a target that already loaded it is rejected, and
        // re-attaching to ourselves is pointless (the probe above already proves it is not active here).
        if (_context.Pid != System.Environment.ProcessId && SidecarAttach.IsLoaded(_context.Pid))
        {
            _sidecarError = $"sidecar already loaded in target {_context.Pid}; a profiler attaches once per process (set SidecarLogPath to reuse its log)";
            _sidecarMode = "already-loaded";
            return;
        }

        var logPath = Path.GetFullPath(_options.SidecarLogPath is { Length: > 0 } configured
            ? configured
            : Path.Combine(_options.OutputDirectory, $"dotspark-sidecar-{_context.Pid}.log"));

        if (!SidecarAttach.TryAttach(
                _context.Pid,
                library,
                logPath,
                out var error,
                TimeSpan.FromSeconds(Math.Max(1, _options.SidecarAttachTimeoutSeconds))))
        {
            _sidecarError = error;
            return;
        }

        _sidecarLogPath = logPath;
        _sidecarMode = "attached";
        StartSidecarTailer();

        if (_context.Pid == System.Environment.ProcessId && TryControl(library, out var attached) && attached is not null)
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

    private static bool TryControl(string library, out IDotSparkProfilerControl? control)
    {
        control = null;
        if (!ProfilerControlHost.TryConnect(library, out var candidate, out _) || candidate is null)
        {
            return false;
        }

        try
        {
            if (candidate.GetLogPath().Length == 0 && candidate.GetEventCount() == 0)
            {
                return false;
            }
        }
        catch (Exception)
        {
            return false;
        }

        control = candidate;
        return true;
    }

    /// <summary>Folds sidecar counters into the metadata and backfills GC reasons the event stream could not provide.</summary>
    private void CaptureSidecar()
    {
        if (_sidecar is null && _sidecarMode is not ("attached" or "already-loaded"))
        {
            _sidecarKeys = _sidecarError.Length != 0
                ? [("dotspark.sidecar.mode", "failed"), ("dotspark.sidecar.error", _sidecarError)]
                : [];
            return;
        }

        // an attached sidecar is observable only through its log; on a reused attachment the caller supplies the path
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
                    {
                        continue;
                    }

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
            ["dotspark.retainedWindows"] = Model.RetainedWindowCount.ToString(),
            ["dotspark.ringWindows"] = Model.HistoryWindows.ToString(),
            ["dotspark.nodes"] = Model.NodeCount.ToString(),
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

        if (_snapshotMarker > 0)
        {
            extra["dotspark.snapshotAgeMs"] = _snapshotMarker.ToString();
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

        if (_context.Timeline.HasData)
        {
            extra["dotspark.timeline.ticks"] = _context.Timeline.TickCount.ToString();
            extra["dotspark.timeline.worstResidualMs"] = _context.Timeline.WorstResidualMs.ToString("F3");
            extra["dotspark.timeline.violations"] = _context.Timeline.ViolationCount.ToString();
            extra["dotspark.timeline.toleranceMs"] = _context.Timeline.ToleranceMs.ToString("F3");
        }

        if (_phaseSource is not null)
        {
            foreach (var (method, outcome) in _phaseSource.InstrumentationProvenance)
            {
                extra[$"dotspark.instrument.{method}"] = outcome;
            }
        }

        if (_sidecarLog is not null)
        {
            extra["dotspark.sidecar.suspendBands"] = _sidecarLog.SuspendBands.ToString();
        }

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

            // tps is a wall-clock rate over the observed span, never derived from the tick body's duration
            var tickStart = tick.EndUnixMs - (long)Math.Max(0, tick.DurationMs);
            stats.ObservedStartUnixMs = stats.ObservedStartUnixMs == 0 ? tickStart : Math.Min(stats.ObservedStartUnixMs, tickStart);
            stats.ObservedEndUnixMs = Math.Max(stats.ObservedEndUnixMs, tick.EndUnixMs);
        }

        var newestWindow = Model.WindowOf(tick.EndUnixMs);
        Model.Prune(newestWindow);
    }

    /// <summary>Samples target and machine CPU. Both fractions are relative to the machine's total CPU time in the same
    /// span, as the viewer reads them (a process saturating one of sixteen cores reports 1/16); own timer, so a host without a tick loop still reports.</summary>
    private void SampleCpu()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var sample = HostProbe.ReadCpu(_context.Pid);
        if (_lastCpuSampleUnixMs != 0)
        {
            var span = now - _lastCpuSampleUnixMs;
            var totalDelta = sample.TotalMs - _lastCpuSample.TotalMs;
            if (span > 0 && totalDelta > 0)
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
        _lastCpuSampleUnixMs = now;
    }

    private void FinalizeWindowStatistics()
    {
        // the exporters' windows must exist before per-window values are attached, even for a collection that never ticks
        foreach (var retained in Model.SnapshotWindows(out _))
        {
            Model.GetOrAddWindowStatistics(retained);
        }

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

            // window CPU comes from samples inside the window so metric series and widgets agree; no sample stays -1 (0 on the wire)
            var windowProcess = _cpuHistory.MeanOver(stats.StartUnixMs, stats.EndUnixMs, system: false);
            if (windowProcess >= 0)
            {
                stats.CpuProcess = windowProcess;
                stats.CpuSystem = _cpuHistory.MeanOver(stats.StartUnixMs, stats.EndUnixMs, system: true);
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
