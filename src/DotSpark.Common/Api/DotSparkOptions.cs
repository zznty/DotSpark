namespace DotSpark;

public sealed class DotSparkOptions
{
    public string OutputDirectory { get; set; } = Directory.GetCurrentDirectory();

    public string ServerName { get; set; } = Environment.MachineName;

    public string Comment { get; set; } = string.Empty;

    public string CreatorName { get; set; } = Environment.UserName;

    public bool CreatorIsPlayer { get; set; }

    /// <summary>Target pid. Zero means "this process".</summary>
    public int Pid { get; set; }

    /// <summary>Sampling/aggregation interval in microseconds (execution mode).</summary>
    public int IntervalMicros { get; set; } = 4_000;

    public TimeSpan? Timeout { get; set; }

    public long OnlyTicksOverMs { get; set; } = -1;

    public ThreadGrouping Grouping { get; set; } = ThreadGrouping.ByPool;

    public ThreadSelection Selection { get; set; } = ThreadSelection.Default;

    public string[] Threads { get; set; } = [];

    public bool AllocationMode { get; set; }

    public string BytebinUrl { get; set; } = "https://spark-usercontent.lucko.me/";

    public string BytesocksHost { get; set; } = "spark-usersockets.lucko.me";

    public string ViewerUrl { get; set; } = "https://spark.lucko.me/";


    /// <summary>Load the NativeAOT profiler sidecar when locatable. Best effort: a failure is recorded as <c>dotspark.sidecar.error</c>, never fatal.</summary>
    public bool EnableProfilerSidecar { get; set; } = true;

    /// <summary>Explicit sidecar library path; empty means the bundled copy is used.</summary>
    public string SidecarLibraryPath { get; set; } = string.Empty;

    /// <summary>Where the attached sidecar writes its event log; empty means inside the output directory.</summary>
    public string SidecarLogPath { get; set; } = string.Empty;

    public int SidecarAttachTimeoutSeconds { get; set; } = 15;

    /// <summary>Ring-buffer size in 60 s windows (60 = one hour, spark's background profiler retention).</summary>
    public int BackgroundWindows { get; set; } = Sampling.SampleModel.DefaultHistoryWindows;

    /// <summary>How often the retained history is pruned when nothing else drives it (a game tick would, a plain service would not).</summary>
    public int PruneIntervalSeconds { get; set; } = 60;

    /// <summary>Keep collecting until stopped instead of exporting at a deadline; snapshots may be taken any time.</summary>
    public bool Background { get; set; }

    /// <summary>Per-tick timeline capacity in ticks (18000 = five minutes at 20 TPS).</summary>
    public int TimelineTicks { get; set; } = 18_000;

    /// <summary>Residual tolerance for the tick timeline validator, in milliseconds.</summary>
    public double TimelineToleranceMs { get; set; } = 0.5;

    public bool EnablePerfMap { get; set; } = true;

    public bool EnableRuntimeCounters { get; set; } = true;
}

public enum ThreadGrouping
{
    ByName = 0,
    ByPool = 1,
    AsOne = 2
}

public enum ThreadSelection
{
    Default = 0,
    All = 1,
    Specific = 2,
    Regex = 3
}
