using System.Runtime.InteropServices;
using System.Text;
using DotSpark.Profiler.Abstractions;
using Silhouette;

namespace DotSpark.Profiler;

/// <summary>Collected profiler state: a fixed-size ring of events plus monotonic counters, with a deferred text log.</summary>
/// <remarks><c>Record*</c> runs on GC/suspension callbacks and touches pre-allocated storage and
/// <see cref="Interlocked"/> only — no allocation, no lock, no blocking I/O; the allocating metadata lookups happen
/// in JIT/module callbacks instead. A background thread appends new slots every <see cref="FlushIntervalMs"/> ms to
/// a stream opened <c>WriteThrough</c> with <see cref="FileShare.ReadWrite"/>, so a reader can tail it while the
/// profilee runs; the flusher skips torn ring slots by sequence number.</remarks>
internal sealed class ProfilerState
{
    internal static readonly ProfilerState Instance = new();

    private const int RingCapacity = 4096;
    private const int RingMask = RingCapacity - 1;
    private const int ModuleCacheSlots = 16;
    private const int FlushIntervalMs = 250;
    private const int LineBufferChars = 512;

    private static readonly string[] KindNames =
    [
        "none", "gc-started", "gc-finished", "jit", "jit-cached", "module-loaded", "module-unloaded", "assembly-loaded", "attach-complete",
        "suspend-started", "suspend-finished", "resume-started", "resume-finished", "suspend-aborted",
    ];

    private readonly ProfilerEvent[] _ring = new ProfilerEvent[RingCapacity];
    private readonly string?[] _details = new string?[RingCapacity];
    private readonly ModuleCacheEntry[] _moduleCache = new ModuleCacheEntry[ModuleCacheSlots];
    private readonly GCHandle _ringPin;
    private readonly char[] _lineBuffer = new char[LineBufferChars];
    private readonly byte[] _byteBuffer = new byte[LineBufferChars * 4];

    private long _head;
    private long _flushed;
    private long _gcCount;
    private long _jitCount;
    private long _suspendCount;
    private long _gcStartTicks;
    private long _suspendStartTicks;
    private long _epochMs;
    private volatile bool _shutdown;
    private Thread? _flusher;
    private FileStream? _log;
    private string _logPath = "";
    private string _requestedLogPath = "";

    /// <summary>Attach mode: the log path comes from the attach payload rather than the environment.</summary>
    internal bool Attached { get; private set; }

    /// <summary>Overrides the log destination; must run before <see cref="Start"/>.</summary>
    internal void ConfigureForAttach(string logPath)
    {
        _requestedLogPath = logPath;
        Attached = true;
    }

    private ProfilerState()
    {
        // Anchored here, not in Start(): the event mask is set before Start runs, so a callback on another thread can record first and must still see a wall clock.
        _epochMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - Environment.TickCount64;
        _ringPin = GCHandle.Alloc(_ring, GCHandleType.Pinned);
    }

    /// <summary>Profiler info interface, captured during <c>Initialize</c>; never cleared.</summary>
    internal ICorProfilerInfo? Info { get; set; }

    internal string LogPath => _logPath;

    internal long EventCount => Volatile.Read(ref _head);

    internal long GcCount => Volatile.Read(ref _gcCount);

    internal long JitMethodCount => Volatile.Read(ref _jitCount);

    internal long SuspendCount => Volatile.Read(ref _suspendCount);

    internal NativeBuffer EventBuffer()
    {
        long head = Volatile.Read(ref _head);
        int length = (int)Math.Min(head, RingCapacity);
        return new NativeBuffer
        {
            Pointer = _ringPin.AddrOfPinnedObject(),
            Length = length,
            Stride = Marshal.SizeOf<ProfilerEvent>(),
            Offset = (int)((head - length) & RingMask),
        };
    }

    internal void Start()
    {
        OpenLog();
        _flusher = new Thread(FlushLoop) { IsBackground = true, Name = "DotSparkProfiler.Log" };
        _flusher.Start();
    }

    internal void Stop()
    {
        _shutdown = true;
        Thread? flusher = _flusher;
        if (flusher is not null && flusher != Thread.CurrentThread)
        {
            flusher.Join(2000);
        }

        Flush();
        _log?.Dispose();
        _log = null;
    }

    private long NowMs() => Environment.TickCount64 + _epochMs;

    private void Record(ProfilerEventKind kind, int flags, long value, long address, long secondary, string? detail)
    {
        long sequence = Interlocked.Increment(ref _head);
        int slot = (int)(sequence - 1) & RingMask;
        _ring[slot] = new ProfilerEvent
        {
            TimestampUnixMs = NowMs(),
            Sequence = sequence,
            Kind = (int)kind,
            Flags = flags,
            Value = value,
            Address = address,
            Secondary = secondary,
        };
        _details[slot] = detail;
    }

    // --- GC: callbacks must not allocate, so the detail stays null and the flusher renders the numeric fields.

    internal void RecordGcStarted(int generationBits, int reason)
    {
        Volatile.Write(ref _gcStartTicks, Environment.TickCount64);
        Interlocked.Increment(ref _gcCount);
        Record(ProfilerEventKind.GcStarted, generationBits, reason, 0, 0, null);
    }

    internal void RecordAttachComplete() => Record(ProfilerEventKind.AttachCompleted, 0, 0, 0, 0, _logPath);

    internal void RecordGcFinished()
    {
        long duration = Environment.TickCount64 - Volatile.Read(ref _gcStartTicks);
        Record(ProfilerEventKind.GcFinished, 0, duration, 0, 0, null);
    }

    // --- runtime suspensions: the same allocation-free rule as GC (they run with the runtime stopped), so the
    // reason stays numeric. The start tick is overwritten per attempt — the band reflects the last one.

    internal void RecordSuspendStarted(int reason)
    {
        Volatile.Write(ref _suspendStartTicks, Environment.TickCount64);
        Interlocked.Increment(ref _suspendCount);
        Record(ProfilerEventKind.SuspendStarted, 0, reason, 0, 0, null);
    }

    internal void RecordSuspendFinished() => Record(ProfilerEventKind.SuspendFinished, 0, 0, 0, 0, null);

    internal void RecordResumeStarted() => Record(ProfilerEventKind.ResumeStarted, 0, 0, 0, 0, null);

    /// <summary>End of a pause: <c>Value</c> is the suspend-started → resume-finished duration in ms.</summary>
    internal void RecordResumeFinished()
    {
        long start = Volatile.Read(ref _suspendStartTicks);
        Volatile.Write(ref _suspendStartTicks, 0);
        long duration = start == 0 ? 0 : Environment.TickCount64 - start;
        Record(ProfilerEventKind.ResumeFinished, 0, duration, 0, 0, null);
    }

    internal void RecordSuspendAborted()
    {
        Volatile.Write(ref _suspendStartTicks, 0);
        Record(ProfilerEventKind.SuspendAborted, 0, 0, 0, 0, null);
    }


    internal void RecordJit(FunctionId functionId, long address, long size, string? detail)
    {
        Interlocked.Increment(ref _jitCount);
        Record(ProfilerEventKind.JitCompilationFinished, 0, size, address, functionId.Value, detail);
    }

    internal void RecordCachedFunctionSearch(FunctionId functionId, COR_PRF_JIT_CACHE result)
    {
        Record(ProfilerEventKind.JitCachedFunctionSearchFinished, 0, (long)result, 0, functionId.Value,
            result == COR_PRF_JIT_CACHE.COR_PRF_CACHED_FUNCTION_FOUND ? "found" : "not-found");
    }

    internal void RecordModuleLoad(ModuleId moduleId, HResult status)
    {
        ModuleCacheEntry entry = CacheModule(moduleId);
        Record(ProfilerEventKind.ModuleLoaded, 0, status.Code, entry.Address, moduleId.Value, entry.Name);
    }

    internal void RecordModuleUnload(ModuleId moduleId, HResult status)
    {
        ModuleCacheEntry entry = Lookup(moduleId);
        Record(ProfilerEventKind.ModuleUnloaded, 0, status.Code, entry.Address, moduleId.Value, entry.Name);
    }

    internal void RecordAssemblyLoad(AssemblyId assemblyId, HResult status)
    {
        Record(ProfilerEventKind.AssemblyLoaded, 0, status.Code, 0, assemblyId.Value, null);
    }

    /// <summary>Resolves <c>module!method</c>. Called from JIT callbacks only.</summary>
    internal string? DescribeFunction(in FunctionInfo function)
    {
        try
        {
            ModuleCacheEntry entry = Lookup(function.ModuleId);
            if (entry.ModuleId != function.ModuleId)
            {
                entry = CacheModule(function.ModuleId);
            }

            string? method = ResolveMethodName(function);
            if (entry.Name is null)
            {
                return method;
            }

            return method is null ? entry.Name : string.Concat(entry.Name, "!", method);
        }
        catch
        {
            // Metadata lookup must never fault the profilee; the event is recorded without a name.
            return null;
        }
    }

    /// <summary>The profiling API hands out AddRef'd metadata interfaces the caller owns, so the import is released before returning rather than cached across callbacks.</summary>
    private string? ResolveMethodName(in FunctionInfo function)
    {
        if (Info is not { } info)
        {
            return null;
        }

        HResult<IMetaDataImport2> metadata = info.GetModuleMetaDataImport2(function.ModuleId, CorOpenFlags.ofRead);
        if (!metadata.Error.IsOK)
        {
            return null;
        }

        IMetaDataImport2 import = metadata.Result;
        try
        {
            HResult<MethodPropsWithName> props = import.GetMethodProps(new MdMethodDef(function.Token));
            return props.Error.IsOK ? props.Result.Name : null;
        }
        finally
        {
            import.Release();
        }
    }

    private ModuleCacheEntry Lookup(ModuleId moduleId)
    {
        ModuleCacheEntry entry = _moduleCache[Slot(moduleId)];
        return entry.ModuleId == moduleId ? entry : default;
    }

    /// <summary>Fills the module cache slot for <paramref name="moduleId"/>. Callback thread only.</summary>
    private ModuleCacheEntry CacheModule(ModuleId moduleId)
    {
        var entry = new ModuleCacheEntry { ModuleId = moduleId };
        try
        {
            if (Info is { } info)
            {
                HResult<ModuleInfoWithName> module = info.GetModuleInfo(moduleId);
                if (module.Error.IsOK)
                {
                    entry.Name = module.Result.ModuleName;
                    entry.Address = module.Result.BaseLoadAddress;
                }
            }
        }
        catch
        {
            // Module metadata must never fault the profilee; the slot stays name-less.
            entry.Name = null;
            entry.Address = 0;
        }

        _moduleCache[Slot(moduleId)] = entry;
        return entry;
    }

    private static int Slot(ModuleId moduleId) => (int)((long)moduleId.Value >> 4) & (ModuleCacheSlots - 1);


    private void OpenLog()
    {
        string path = _requestedLogPath is { Length: > 0 } requested
            ? requested
            : Environment.GetEnvironmentVariable("DOTSPARK_PROFILER_LOG") is { Length: > 0 } configured
                ? configured
                : $"/tmp/dotspark-profiler-{Environment.ProcessId}.log";

        try
        {
            if (Path.GetDirectoryName(path) is { Length: > 0 } directory)
            {
                Directory.CreateDirectory(directory);
            }

            _log = new FileStream(path, new FileStreamOptions
            {
                Mode = FileMode.Create,
                Access = FileAccess.Write,
                Share = FileShare.ReadWrite,
                Options = FileOptions.WriteThrough,
            });
            _logPath = path;
        }
        catch
        {
            // Unwritable target: keep collecting in memory, report an empty path, and no retry — a bad path must not become a retry storm.
            _log = null;
            _logPath = "";
        }
    }

    private void FlushLoop()
    {
        while (!_shutdown)
        {
            Thread.Sleep(FlushIntervalMs);
            Flush();
        }

        Flush();
    }

    private void Flush()
    {
        FileStream? log = _log;
        if (log is null)
        {
            return;
        }

        long head = Volatile.Read(ref _head);
        long from = Volatile.Read(ref _flushed);
        if (head - from > RingCapacity)
        {
            from = head - RingCapacity;
        }

        try
        {
            for (long sequence = from; sequence < head; sequence++)
            {
                int slot = (int)sequence & RingMask;
                ProfilerEvent e = _ring[slot];
                if (e.Sequence != sequence + 1)
                {
                    continue;
                }

                string? detail = _details[slot];
                if (Volatile.Read(ref _ring[slot].Sequence) != e.Sequence)
                {
                    continue;
                }

                Span<char> line = _lineBuffer;
                int length = 0;
                e.TimestampUnixMs.TryFormat(line, out length);
                Append(line, ref length, '\t');
                Append(line, ref length, (uint)e.Kind < KindNames.Length ? KindNames[e.Kind] : KindNames[0]);
                Append(line, ref length, '\t');
                length += RenderDetail(line[length..], e, detail);
                Append(line, ref length, '\n');

                int bytes = Encoding.UTF8.GetBytes(line[..length], _byteBuffer);
                log.Write(_byteBuffer, 0, bytes);
            }

            if (head != from)
            {
                log.Flush();
            }
        }
        catch
        {
            // Never let logging fault the profilee: a full disk or a disposed stream ends the text log, the ring keeps working.
            _log = null;
        }

        Volatile.Write(ref _flushed, head);
    }

    private static int RenderDetail(Span<char> destination, in ProfilerEvent e, string? detail)
    {
        if (detail is not null)
        {
            int copied = Math.Min(detail.Length, destination.Length);
            detail.AsSpan(0, copied).CopyTo(destination);
            return copied;
        }

        int length = 0;
        switch ((ProfilerEventKind)e.Kind)
        {
            case ProfilerEventKind.GcStarted:
                Append(destination, ref length, e.Value == 1 ? "induced" : "other");
                Append(destination, ref length, " gen=");
                length += RenderGenerations(destination[length..], e.Flags);
                break;
            case ProfilerEventKind.GcFinished:
                Append(destination, ref length, "durationMs=");
                if (e.Value.TryFormat(destination[length..], out int digits))
                {
                    length += digits;
                }

                break;
            case ProfilerEventKind.SuspendStarted:
                Append(destination, ref length, SuspendReasonName(e.Value));
                break;
            case ProfilerEventKind.ResumeFinished:
                Append(destination, ref length, "durationMs=");
                if (e.Value.TryFormat(destination[length..], out int pauseDigits))
                {
                    length += pauseDigits;
                }

                break;
            case ProfilerEventKind.JitCompilationFinished:
                Append(destination, ref length, "addr=0x");
                if (e.Address.TryFormat(destination[length..], out int hex, "x"))
                {
                    length += hex;
                }

                Append(destination, ref length, " size=");
                if (e.Value.TryFormat(destination[length..], out int sizeDigits))
                {
                    length += sizeDigits;
                }

                break;
            case ProfilerEventKind.ModuleLoaded:
            case ProfilerEventKind.ModuleUnloaded:
            case ProfilerEventKind.AssemblyLoaded:
                Append(destination, ref length, e.Value < 0 ? "failed" : "ok");
                break;
        }

        return length;
    }

    /// <summary>Maps <c>COR_PRF_SUSPEND_REASON</c> to the tag the host splits GC from non-GC pauses on. The
    /// vocabulary is closed: an undocumented value reads as <c>other</c>, never a bogus tag the host would trust.</summary>
    private static string SuspendReasonName(long reason) => reason switch
    {
        1 => "gc",
        2 => "appdomain-shutdown",
        3 => "code-pitching",
        4 => "shutdown",
        6 => "debugger",
        7 => "gc-prep",
        8 => "rejit",
        9 => "profiler",
        _ => "other",
    };

    private static int RenderGenerations(Span<char> destination, int bits)
    {
        int length = 0;
        bool first = true;
        for (int generation = 0; generation < 5; generation++)
        {
            if ((bits & (1 << generation)) == 0)
            {
                continue;
            }

            if (!first)
            {
                Append(destination, ref length, ",");
            }

            first = false;
            Append(destination, ref length, generation switch
            {
                0 => "0",
                1 => "1",
                2 => "2",
                3 => "loh",
                _ => "poh",
            });
        }

        if (first)
        {
            Append(destination, ref length, "none");
        }

        return length;
    }

    private static void Append(Span<char> destination, ref int length, string text)
    {
        if (length >= destination.Length)
        {
            return;
        }

        int copied = Math.Min(text.Length, destination.Length - length);
        text.AsSpan(0, copied).CopyTo(destination[length..]);
        length += copied;
    }

    private static void Append(Span<char> destination, ref int length, char c)
    {
        if (length < destination.Length)
        {
            destination[length++] = c;
        }
    }

    private struct ModuleCacheEntry
    {
        internal ModuleId ModuleId;
        internal long Address;
        internal string? Name;
    }
}
