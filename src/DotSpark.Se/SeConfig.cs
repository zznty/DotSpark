namespace DotSpark.Se;

/// <summary>Plugin configuration, registered as <c>dotspark.json</c> in the launcher's config directory
/// (camelCase keys, see design/09 §6); values are read at session start, so hot reload takes effect next start.</summary>
public sealed class SeConfig
{
    /// <summary>A fresh instance per registration: a shared one would carry edits between reloads.</summary>
    public static SeConfig Default => new();

    /// <summary>Attach the ring-buffer background profiler at session load; when false, profiling only happens while a foreground profile runs.</summary>
    public bool BackgroundProfiler { get; set; } = true;

    /// <summary>Retained history in 60 s windows; 60 = one hour, matching spark's background retention.</summary>
    public int BackgroundProfilerWindows { get; set; } = 60;

    /// <summary>How often the retained history is pruned; the SE tick hook does not exist, so the session's own timer is the only rotation source.</summary>
    public int BackgroundProfilerPruneSeconds { get; set; } = 60;

    /// <summary>Sampling interval of a user-started profile, in microseconds.</summary>
    public int ForegroundProfilerIntervalMicros { get; set; } = 4_000;

    /// <summary>Attach the bundled NativeAOT profiler sidecar (JIT method names, GC reasons); a process carries it once, so later runs reuse the background session's attachment.</summary>
    public bool SidecarEnabled { get; set; } = true;
}
