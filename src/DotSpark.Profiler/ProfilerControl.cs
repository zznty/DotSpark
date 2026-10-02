using System.Runtime.InteropServices.Marshalling;
using DotSpark.Profiler.Abstractions;

namespace DotSpark.Profiler;

/// <summary>COM-visible view over <see cref="ProfilerState"/>, published through <see cref="ProfilerExports.DotSparkProfiler_GetControl"/>.</summary>
[GeneratedComClass]
internal sealed partial class ProfilerControl : IDotSparkProfilerControl
{
    public long GetEventCount() => ProfilerState.Instance.EventCount;

    public long GetGcCount() => ProfilerState.Instance.GcCount;

    public long GetJitMethodCount() => ProfilerState.Instance.JitMethodCount;

    public string GetLogPath() => ProfilerState.Instance.LogPath;

    public NativeBuffer GetEventBuffer() => ProfilerState.Instance.EventBuffer();

    public long GetSuspendCount() => ProfilerState.Instance.SuspendCount;
}
