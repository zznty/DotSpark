namespace DotSpark.Collection;

/// <summary>Host memory facts as the viewer's widgets expect them: zero means "this probe could not answer",
/// never a guess.</summary>
public readonly record struct MemoryFacts(
    long PhysicalUsedBytes,
    long PhysicalTotalBytes,
    long SwapUsedBytes,
    long SwapTotalBytes);

/// <summary>Cumulative CPU counters in milliseconds; callers diff two samples over a known wall span. Both are
/// machine-normalised (a process saturating one core of sixteen reports 1/16), as spark's widgets display.</summary>
public readonly record struct CpuSample(long IdleMs, long TotalMs, long ProcessMs);
