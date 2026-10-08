namespace DotSpark;

public sealed class DotSparkOptions
{
    public string OutputDirectory { get; set; } = Directory.GetCurrentDirectory();

    public string ServerName { get; set; } = Environment.MachineName;

    public string Comment { get; set; } = string.Empty;

    public string CreatorName { get; set; } = Environment.UserName;

    public bool CreatorIsPlayer { get; set; }

    public int Pid { get; set; }

    public int IntervalMicros { get; set; } = 4_000;

    public TimeSpan? Timeout { get; set; }

    public long OnlyTicksOverMs { get; set; } = -1;

    public ThreadGrouping Grouping { get; set; } = ThreadGrouping.ByPool;

    public ThreadSelection Selection { get; set; } = ThreadSelection.Default;

    public string[] Threads { get; set; } = [];

    public bool AllocationMode { get; set; }

    public string BytebinUrl { get; set; } = "https://spark-usercontent.lucko.me/";

    public string BytesocksHost { get; set; } = "spark-usersockets.lucko.me";

    public string ViewerUrl { get; set; } = "https://dspark.zznty.net/";

    public bool EnableProfilerSidecar { get; set; } = true;

    public string SidecarLibraryPath { get; set; } = string.Empty;

    public string SidecarLogPath { get; set; } = string.Empty;

    public int SidecarAttachTimeoutSeconds { get; set; } = 15;

    public int BackgroundWindows { get; set; } = Sampling.SampleModel.DefaultHistoryWindows;

    public int PruneIntervalSeconds { get; set; } = 60;

    public bool Background { get; set; }

    public int TimelineTicks { get; set; } = 18_000;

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
