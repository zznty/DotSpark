namespace DotSpark.Se;

public sealed class SeConfig
{
    public static SeConfig Default => new();

    public bool BackgroundProfiler { get; set; } = true;

    public int BackgroundProfilerWindows { get; set; } = 60;

    public int BackgroundProfilerPruneSeconds { get; set; } = 60;

    public int ForegroundProfilerIntervalMicros { get; set; } = 4_000;

    public bool SidecarEnabled { get; set; } = true;
}
