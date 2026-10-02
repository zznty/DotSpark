using System.Runtime.InteropServices;

namespace DotSpark.Profiler.Abstractions;

/// <summary>Kind discriminator of a <see cref="ProfilerEvent"/> slot.</summary>
public enum ProfilerEventKind
{
    None = 0,
    GcStarted = 1,
    GcFinished = 2,
    JitCompilationFinished = 3,
    JitCachedFunctionSearchFinished = 4,
    ModuleLoaded = 5,
    ModuleUnloaded = 6,
    AssemblyLoaded = 7,

    /// <summary>Emitted once when the profiler was loaded through AttachProfiler and is serving.</summary>
    AttachCompleted = 8,

    /// <summary>Runtime suspension begins; <see cref="ProfilerEvent.Value"/> carries the <c>COR_PRF_SUSPEND_REASON</c>.</summary>
    SuspendStarted = 9,

    SuspendFinished = 10,

    ResumeStarted = 11,

    /// <summary>All managed threads are running again; <see cref="ProfilerEvent.Value"/> is the pause duration in ms (0 when no start was observed).</summary>
    ResumeFinished = 12,

    SuspendAborted = 13,
}

/// <summary>ABI view of the sidecar's event ring: <see cref="Pointer"/> addresses a pinned array of
/// <see cref="ProfilerEvent"/> of <see cref="Length"/> entries, and <see cref="Offset"/> is the index of the oldest
/// live entry (chronological from there, wrapping to 0). The storage is owned by the sidecar for the process
/// lifetime — readers MUST NOT free or mutate it, and MAY observe a slot being overwritten concurrently.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct NativeBuffer
{
    public nint Pointer;
    public int Length;
    public int Stride;
    public int Offset;
    public int Reserved;
}

/// <summary>Fixed-size ring slot; the layout is ABI, so fields are never reordered or renumbered.
/// <see cref="Flags"/>: GC start — bitmask of collected generations (bit i = generation i); JIT — reserved 0.
/// <see cref="Value"/>: GC start — <c>COR_PRF_GC_REASON</c>; GC finish and resume finish — duration in ms; JIT —
/// native code size; module/assembly — HRESULT; suspend start — <c>COR_PRF_SUSPEND_REASON</c>.
/// <see cref="Address"/>: JIT — native code start address; module — load address; otherwise 0.
/// <see cref="Secondary"/>: function/module/assembly id depending on <see cref="Kind"/>.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 8)]
public struct ProfilerEvent
{
    public long TimestampUnixMs;
    public long Sequence;
    public int Kind;
    public int Flags;
    public long Value;
    public long Address;
    public long Secondary;
}
