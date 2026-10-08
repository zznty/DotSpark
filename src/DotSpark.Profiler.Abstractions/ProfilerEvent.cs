using System.Runtime.InteropServices;

namespace DotSpark.Profiler.Abstractions;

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
    AttachCompleted = 8,
    SuspendStarted = 9,
    SuspendFinished = 10,
    ResumeStarted = 11,
    ResumeFinished = 12,
    SuspendAborted = 13,
}

// ABI view of the sidecar's event ring: Pointer addresses a pinned ProfilerEvent array of Length entries, Offset is the oldest live entry's index (chronological from there, wrapping to 0). Storage is owned by the sidecar for the process lifetime: readers must not free or mutate it, and may observe a slot being overwritten concurrently.
[StructLayout(LayoutKind.Sequential)]
public struct NativeBuffer
{
    public nint Pointer;
    public int Length;
    public int Stride;
    public int Offset;
    public int Reserved;
}

// Fixed-size ring slot; layout is ABI, fields are never reordered or renumbered. Flags: GC start, bitmask of collected generations (bit i = generation i); JIT, reserved 0. Value: GC start, COR_PRF_GC_REASON; GC finish and resume finish, duration in ms; JIT, native code size; module/assembly, HRESULT; suspend start, COR_PRF_SUSPEND_REASON. Address: JIT, native code start; module, load address; otherwise 0. Secondary: function/module/assembly id depending on Kind.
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
