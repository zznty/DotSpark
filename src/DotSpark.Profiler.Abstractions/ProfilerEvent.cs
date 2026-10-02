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
}

/// <summary>
/// ABI view of the sidecar's event ring. <see cref="Pointer"/> addresses a pinned array of
/// <see cref="ProfilerEvent"/> of <see cref="Length"/> entries; <see cref="Offset"/> is the index of
/// the oldest live entry (entries are chronological from that index, wrapping to 0). The storage is
/// owned by the sidecar for the process lifetime: readers MUST NOT free or mutate it, and MAY observe
/// a slot being overwritten concurrently.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct NativeBuffer
{
    public nint Pointer;
    public int Length;
    public int Stride;
    public int Offset;
    public int Reserved;
}

/// <summary>
/// Fixed-size ring slot. Layout is ABI: fields are never reordered or renumbered.
/// <list type="bullet">
/// <item><see cref="Flags"/>: GC start - bitmask of collected generations (bit i = generation i); JIT - reserved 0.</item>
/// <item><see cref="Value"/>: GC start - <c>COR_PRF_GC_REASON</c>; GC finish - duration in milliseconds; JIT - native code size; module/assembly - HRESULT.</item>
/// <item><see cref="Address"/>: JIT - native code start address; module - module load address; otherwise 0.</item>
/// <item><see cref="Secondary"/>: function/module/assembly id depending on <see cref="Kind"/>.</item>
/// </list>
/// </summary>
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
