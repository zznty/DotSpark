namespace DotSpark.Collection;

// Zero means "this probe could not answer", never a guess.
public readonly record struct MemoryFacts(
    long PhysicalUsedBytes,
    long PhysicalTotalBytes,
    long SwapUsedBytes,
    long SwapTotalBytes);

// Cumulative counters in ms; callers diff two samples over a known wall span.
public readonly record struct CpuSample(long IdleMs, long TotalMs, long ProcessMs);
