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

// ThreadSample events carry only the sample kind; stacks are EventPipe stack blocks reachable
// only through the TraceLog cache (ev.CallStack()), and the walk is leaf-first.
public sealed class EventPipeCollector(CollectionContext context) : IDisposable
{
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(5);

    private readonly ThreadGrouper _grouper = new((ThreadGroupingKind)(int)context.Options.Grouping);
    private readonly Dictionary<int, long> _lastSampleMs = [];
    private readonly object _gate = new();

    private DiagnosticsClient? _client;
    private EventPipeSession? _session;
    private Task? _reader;
    private DateTimeOffset _startTime;
    private DateTimeOffset _suspendEeStart;

    public bool IsRunning => _session is not null;

    public string LastError { get; private set; } = string.Empty;

    public void Start()
    {
        if (_session is not null)
            return;

        _startTime = DateTimeOffset.UtcNow;
        _client = new DiagnosticsClient(context.Pid);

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

        // RequestStackwalk must be explicit: the legacy overload passes false and yields stack-less samples.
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
            return;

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
            // MethodLoadVerbose needs EventLevel.Verbose; zero events at Informational.
            log.Clr.MethodLoadVerbose += OnMethodLoad;
            log.Clr.MethodDCStartVerboseV2 += OnMethodLoad;
            log.Dynamic.All += OnDynamic;

            log.Process();
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
        }
    }

    private void OnThreadSample(ClrThreadSampleTraceData data)
    {
        var tid = data.Thread()?.ThreadID ?? data.ThreadID;
        var unixMs = _startTime.ToUnixTimeMilliseconds() + (long)data.TimeStampRelativeMSec;

        if (data.CallStack() is not { } stack)
        {
            Interlocked.Increment(ref context.DroppedSamples);
            return;
        }

        var frames = new List<Frame>(32);
        for (var cursor = stack; cursor is not null && frames.Count < 512; cursor = cursor.Caller)
        {
            var address = cursor.CodeAddress;
            if (address is null)
                continue;
            if (FrameFor(address) is { } known)
                frames.Add(known);
        }

        if (frames.Count == 0)
        {
            Interlocked.Increment(ref context.DroppedSamples);
            return;
        }

        Emit(tid, unixMs, frames);
    }

    // TraceLog already resolved rundown/JIT ranges into names; the resolver chain covers what it
    // leaves as a bare address (native frames, dynamic code).
    private Frame? FrameFor(TraceCodeAddress address)
    {
        var full = address.FullMethodName;
        if (!string.IsNullOrEmpty(full) && full[0] != '0')
        {
            var module = address.ModuleName ?? string.Empty;
            var body = full;
            var bang = full.LastIndexOf('!');
            if (bang > 0 && full.IndexOf('!') == bang)
                body = full[(bang + 1)..];

            var paren = body.IndexOf('(');
            var bare = paren > 0 ? body[..paren] : body;
            var dot = bare.LastIndexOf('.');
            return new Frame(
                module,
                dot > 0 ? bare[..dot] : string.Empty,
                dot > 0 ? bare[(dot + 1)..] : bare,
                paren > 0 ? body[paren..] : null,
                -1,
                address.Method is not null ? FrameCategory.Managed : FrameCategory.Native);
        }

        var query = new SymbolQuery((nuint)address.Address, 0, address.ModuleFilePath, context.Pid);
        var resolved = context.Resolvers.Resolve(in query);
        if (resolved.Kind == SymbolKind.Unknown && resolved.MethodName.StartsWith("0x", StringComparison.Ordinal))
            return null;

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
        if (!context.TickFilter.Accept(DateTimeOffset.FromUnixTimeMilliseconds(unixMs)))
        {
            Interlocked.Increment(ref context.DroppedSamples);
            return;
        }

        lock (_gate)
        {
            long weight;
            if (_lastSampleMs.TryGetValue(tid, out var previous))
                weight = Math.Clamp(unixMs - previous, 1, 100_000);
            else
                weight = Math.Max(1, context.Options.IntervalMicros / 1000);

            _lastSampleMs[tid] = unixMs;

            var group = _grouper.Group(context.ThreadNames.Get(tid));
            context.Model.AddSample(group, CollectionsMarshal.AsSpan(frames), unixMs, weight);
            Interlocked.Increment(ref context.SampleCount);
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

    private void OnGcStart(GCStartTraceData data) =>
        context.GcStart(data.Depth, data.Reason.ToString(), data.TimeStampRelativeMSec);

    private void OnGcStop(GCEndTraceData data) => context.GcStop(data.TimeStampRelativeMSec);

    private void OnGcSuspendEeStart(GCSuspendEETraceData data) => _suspendEeStart = At(data);

    private void OnGcRestartEeStop(GCNoUserDataTraceData data)
    {
        if (_suspendEeStart == default)
            return;

        context.Timeline.AddBand(_suspendEeStart, At(data), "gc_pause", Game.PhaseKind.ProfilerEvent);
        _suspendEeStart = default;
    }

    private DateTimeOffset At(TraceEvent data) => _startTime + TimeSpan.FromMilliseconds(data.TimeStampRelativeMSec);

    private void OnGcHeapStats(GCHeapStatsTraceData data)
    {
        context.HeapSizeBytes = data.TotalHeapSize;
        context.PromotedBytes = data.TotalPromoted;
        context.PinnedObjects = data.PinnedObjectCount;
        context.GcHandles = data.GCHandleCount;
        context.GenerationSizes[0] = data.GenerationSize0;
        context.GenerationSizes[1] = data.GenerationSize1;
        context.GenerationSizes[2] = data.GenerationSize2;
        context.GenerationSizes[3] = data.GenerationSize3;
        context.GenerationSizes[4] = data.GenerationSize4;
    }

    private void OnMethodLoad(MethodLoadUnloadVerboseTraceData data)
    {
        var start = data.MethodStartAddress;
        var size = (uint)Math.Max(0, data.MethodSize);
        if (start == 0 || size == 0)
            return;

        context.ManagedMethods.Add(start, start + size, data.ModuleID.ToString(),
            data.MethodNamespace.Length != 0 ? data.MethodNamespace : "<global>",
            data.MethodName, data.MethodSignature, -1);
    }

    private void OnDynamic(TraceEvent data)
    {
        if (data.PayloadByName("Name") is not string name)
            return;

        var mean = data.PayloadByName("Mean") as double? ?? 0;
        switch (name)
        {
            case "gc-heap-size":
                context.HeapSizeBytes = (long)(mean * 1_000_000);
                break;
            case "gen-0-size":
                context.GenerationSizes[0] = (long)mean;
                break;
            case "gen-1-size":
                context.GenerationSizes[1] = (long)mean;
                break;
            case "gen-2-size":
                context.GenerationSizes[2] = (long)mean;
                break;
            case "loh-size":
                context.GenerationSizes[3] = (long)mean;
                break;
            case "poh-size":
                context.GenerationSizes[4] = (long)mean;
                break;
            case "alloc-rate":
                context.AllocationBytes += (long)mean;
                break;
            case "cpu-usage":
                if (!context.IsSelf)
                {
                    var at = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    context.CpuProcessPercent = mean / 100.0;
                    if (context.Series.ShouldRecord(at))
                        context.Series.Record(at, mean / 100.0);
                }
                break;
            case "time-in-gc":
                context.LastTimeInGcPercent = mean;
                break;
            case "total-pause-time-by-gc":
                context.TotalPauseMs = (long)mean;
                break;
            case "gen-0-gc-count":
            case "gen-1-gc-count":
            case "gen-2-gc-count":
                context.GcCounts[name[4] - '0'] = (long)mean;
                break;
        }
    }

    public void Dispose() => Stop();
}
