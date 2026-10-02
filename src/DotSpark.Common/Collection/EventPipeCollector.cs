using DotSpark.Sampling;
using DotSpark.Symbolication;
using System.Diagnostics.Tracing;
using System.Runtime.InteropServices;
using Microsoft.Diagnostics.NETCore.Client;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Etlx;
using Microsoft.Diagnostics.Tracing.EventPipe;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Parsers.Clr;

namespace DotSpark.Collection;

/// <summary>EventPipe session over the diagnostics IPC: the CLR sample profiler, the runtime provider (GC/JIT/loader
/// metadata) and the System.Runtime counters.</summary>
/// <remarks>Sample profiler events (`ThreadSample`) carry only the sample kind: .NET 10 delivers no `ThreadStackWalk`
/// events at all, so frames come from the EventPipe stack blocks attached to the sample, reachable only through the
/// TraceLog stack cache (`ev.CallStack()`), and the walk is leaf-first. A sample's weight is the measured delta since
/// that thread's previous sample, with the configured interval used for the first.</remarks>
public sealed class EventPipeCollector : IDisposable
{
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(5);

    private readonly CollectionContext _context;
    private readonly ThreadGrouper _grouper;
    private readonly Dictionary<int, long> _lastSampleMs = [];
    private readonly object _gate = new();

    private DiagnosticsClient? _client;
    private EventPipeSession? _session;
    private Task? _reader;
    private long _startUnixMs;
    private long _suspendEeStartUnixMs;
    private int _lastSampledThread;
    private long _lastSampleUnixMs;

    public EventPipeCollector(CollectionContext context)
    {
        _context = context;
        _grouper = new ThreadGrouper((ThreadGroupingKind)(int)context.Options.Grouping);
    }

    public bool IsRunning => _session is not null;

    public void Start()
    {
        if (_session is not null)
        {
            return;
        }

        _startUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        _client = new DiagnosticsClient(_context.Pid);

        var providers = new[]
        {
            new EventPipeProvider("Microsoft-DotNETCore-SampleProfiler", EventLevel.Informational),
            new EventPipeProvider(
                "Microsoft-Windows-DotNETRuntime",
                EventLevel.Verbose,
                (long)(ClrTraceEventParser.Keywords.GC
                    | ClrTraceEventParser.Keywords.GCHeapAndTypeNames
                    | ClrTraceEventParser.Keywords.Loader
                    | ClrTraceEventParser.Keywords.Jit
                    | ClrTraceEventParser.Keywords.JittedMethodILToNativeMap
                    | ClrTraceEventParser.Keywords.Type
                    | ClrTraceEventParser.Keywords.Exception)),
            new EventPipeProvider(
                "System.Runtime",
                EventLevel.Informational,
                0,
                new Dictionary<string, string> { ["EventCounterIntervalSec"] = "10" })
        };

        // RequestStackwalk must be explicit: the legacy overload passes false and yields stack-less ThreadSample events.
        _session = _client.StartEventPipeSession(new EventPipeSessionConfiguration(
            providers,
            circularBufferSizeMB: 256,
            requestRundown: true,
            requestStackwalk: true));
        _reader = Task.Run(() => ReadLoop(_session));
    }

    public void Stop()
    {
        var session = _session;
        if (session is null)
        {
            return;
        }

        try
        {
            session.Stop();
        }
        catch (Exception)
        {
        }

        try
        {
            _reader?.Wait(ReadTimeout);
        }
        catch (Exception)
        {
        }

        _session = null;
        _client = null;
    }

    private void ReadLoop(EventPipeSession session)
    {
        try
        {
            using var log = TraceLog.CreateFromEventPipeSession(session);
            var sampleProfiler = new SampleProfilerTraceEventParser(log);

            sampleProfiler.ThreadSample += OnThreadSample;

            log.Clr.GCStart += OnGcStart;
            log.Clr.GCStop += OnGcStop;
            log.Clr.GCSuspendEEStart += OnGcSuspendEeStart;
            log.Clr.GCRestartEEStop += OnGcRestartEeStop;
            log.Clr.GCHeapStats += OnGcHeapStats;
            log.Clr.MethodLoadVerbose += OnMethodLoad;
            log.Clr.MethodDCStartVerboseV2 += OnMethodLoad;
            log.Clr.GCAllocationTick += OnAllocationTick;
            log.Dynamic.All += OnDynamic;

            log.Process();
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
        }
    }

    public string LastError { get; private set; } = string.Empty;

    private void OnThreadSample(ClrThreadSampleTraceData data)
    {
        var tid = data.Thread()?.ThreadID ?? data.ThreadID;
        var unixMs = _startUnixMs + (long)data.TimeStampRelativeMSec;
        _lastSampledThread = tid;
        _lastSampleUnixMs = unixMs;

        var stack = data.CallStack();
        if (stack is null)
        {
            Interlocked.Increment(ref _context.DroppedSamples);
            return;
        }

        var frames = new List<Frame>(32);
        for (var cursor = stack; cursor is not null && frames.Count < 512; cursor = cursor.Caller)
        {
            var address = cursor.CodeAddress;
            if (address is null)
            {
                continue;
            }

            var frame = FrameFor(address);
            if (frame is { } known)
            {
                frames.Add(known);
            }
        }

        if (frames.Count == 0)
        {
            Interlocked.Increment(ref _context.DroppedSamples);
            return;
        }

        Emit(tid, unixMs, frames);
    }

    /// <summary>TraceLog already resolved rundown/JIT ranges into names; the resolver chain covers what it
    /// leaves as a bare address (native frames, dynamic code).</summary>
    private Frame? FrameFor(TraceCodeAddress address)
    {
        var full = address.FullMethodName;
        if (!string.IsNullOrEmpty(full) && full[0] != '0')
        {
            var module = address.ModuleName ?? string.Empty;
            var body = full;
            var bang = full.LastIndexOf('!');
            if (bang > 0 && full.IndexOf('!') == bang)
            {
                body = full[(bang + 1)..];
            }

            var paren = body.IndexOf('(');
            var bare = paren > 0 ? body[..paren] : body;
            var dot = bare.LastIndexOf('.');
            var className = dot > 0 ? bare[..dot] : string.Empty;
            var methodName = dot > 0 ? bare[(dot + 1)..] : bare;
            var kind = address.Method is not null ? FrameCategory.Managed : FrameCategory.Native;
            return new Frame(module, className, methodName, paren > 0 ? body[paren..] : null, -1, kind);
        }

        var query = new SymbolQuery((nuint)address.Address, 0, address.ModuleFilePath, _context.Pid);
        var resolved = _context.Resolvers.Resolve(in query);
        if (resolved.Kind == SymbolKind.Unknown && resolved.MethodName.StartsWith("0x", StringComparison.Ordinal))
        {
            return null;
        }

        return new Frame(
            resolved.Module,
            resolved.ClassName,
            resolved.MethodName,
            resolved.MethodDesc,
            resolved.LineNumber,
            KindOf(resolved.Kind));
    }

    private void Emit(int tid, long unixMs, List<Frame> frames)
    {
        if (!_context.TickFilter.Accept(unixMs))
        {
            Interlocked.Increment(ref _context.DroppedSamples);
            return;
        }

        lock (_gate)
        {
            long weight;
            if (_lastSampleMs.TryGetValue(tid, out var previous))
            {
                weight = Math.Clamp(unixMs - previous, 1, 100_000);
            }
            else
            {
                weight = Math.Max(1, _context.Options.IntervalMicros / 1000);
            }

            _lastSampleMs[tid] = unixMs;

            var threadName = _context.ThreadNames.Get(tid);
            var group = _grouper.Group(threadName);
            _context.Model.AddSample(group, CollectionsMarshal.AsSpan(frames), unixMs, weight);
            Interlocked.Increment(ref _context.SampleCount);
        }
    }

    private static FrameCategory KindOf(SymbolKind kind) => kind switch
    {
        SymbolKind.Managed => FrameCategory.Managed,
        SymbolKind.Jit => FrameCategory.Jit,
        SymbolKind.Native => FrameCategory.Native,
        SymbolKind.Kernel => FrameCategory.Kernel,
        _ => FrameCategory.Other
    };

    private void OnGcStart(GCStartTraceData data)
    {
        _context.GcStart(data.Depth, data.Reason.ToString(), data.TimeStampRelativeMSec);
    }

    private void OnGcStop(GCEndTraceData data) => _context.GcStop(data.TimeStampRelativeMSec);

    /// <summary>The band is the mutator-stopped window (suspend-start → resume-complete), not total GC work: a background GC keeps the app running.</summary>
    private void OnGcSuspendEeStart(GCSuspendEETraceData data) => _suspendEeStartUnixMs = ToUnixMs(data);

    private void OnGcRestartEeStop(GCNoUserDataTraceData data)
    {
        if (_suspendEeStartUnixMs == 0)
        {
            return;
        }

        _context.Timeline.AddBand(_suspendEeStartUnixMs, ToUnixMs(data), "gc_pause", Game.PhaseKind.ProfilerEvent);
        _suspendEeStartUnixMs = 0;
    }

    private long ToUnixMs(TraceEvent data) => _startUnixMs + (long)data.TimeStampRelativeMSec;

    private void OnGcHeapStats(GCHeapStatsTraceData data)
    {
        _context.HeapSizeBytes = data.TotalHeapSize;
        _context.PromotedBytes = data.TotalPromoted;
        _context.PinnedObjects = data.PinnedObjectCount;
        _context.GcHandles = data.GCHandleCount;
        _context.GenerationSizes[0] = data.GenerationSize0;
        _context.GenerationSizes[1] = data.GenerationSize1;
        _context.GenerationSizes[2] = data.GenerationSize2;
        _context.GenerationSizes[3] = data.GenerationSize3;
        _context.GenerationSizes[4] = data.GenerationSize4;
    }

    private void OnMethodLoad(MethodLoadUnloadVerboseTraceData data)
    {
        var start = data.MethodStartAddress;
        var size = (uint)Math.Max(0, data.MethodSize);
        if (start == 0 || size == 0)
        {
            return;
        }

        var className = data.MethodNamespace.Length != 0 ? data.MethodNamespace : "<global>";
        _context.ManagedMethods.Add(start, start + size, data.ModuleID.ToString(), className, data.MethodName, data.MethodSignature, -1);
    }

    private void OnAllocationTick(GCAllocationTickTraceData data) { }

    private void OnDynamic(TraceEvent data)
    {
        var name = data.PayloadByName("Name") as string;
        if (name is null)
        {
            return;
        }

        var mean = data.PayloadByName("Mean") as double? ?? 0;
        switch (name)
        {
            case "gc-heap-size":
                _context.HeapSizeBytes = (long)(mean * 1_000_000);
                break;
            case "gen-0-size":
                _context.GenerationSizes[0] = (long)mean;
                break;
            case "gen-1-size":
                _context.GenerationSizes[1] = (long)mean;
                break;
            case "gen-2-size":
                _context.GenerationSizes[2] = (long)mean;
                break;
            case "loh-size":
                _context.GenerationSizes[3] = (long)mean;
                break;
            case "poh-size":
                _context.GenerationSizes[4] = (long)mean;
                break;
            case "alloc-rate":
                if (!_context.IsSelf)
                {
                    _context.Series.Record(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), mean);
                }

                _context.AllocationBytes += (long)mean;
                break;
            case "cpu-usage":
                if (!_context.IsSelf)
                {
                    _context.CpuProcessPercent = mean;
                }

                break;
            case "time-in-gc":
                _context.LastTimeInGcPercent = mean;
                break;
            case "total-pause-time-by-gc":
                _context.TotalPauseMs = (long)mean;
                break;
            case "gen-0-gc-count":
            case "gen-1-gc-count":
            case "gen-2-gc-count":
                _context.GcCounts[name[4] - '0'] = (long)mean;
                break;
        }
    }

    public void Dispose() => Stop();
}
