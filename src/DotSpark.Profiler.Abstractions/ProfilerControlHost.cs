using System.Runtime.InteropServices;

namespace DotSpark.Profiler.Abstractions;

public static partial class ProfilerControlHost
{
    private const string EntryPointName = "DotSparkProfiler_GetControl";
    private static IDotSparkProfilerControl? _control;

    public static IDotSparkProfilerControl Connect()
    {
        return _control ??= GetControl();
    }

    [LibraryImport("DotSparkProfiler", EntryPoint = EntryPointName)]
    private static partial IDotSparkProfilerControl GetControl();
}
