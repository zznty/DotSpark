using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using DotSpark.Profiler.Abstractions;

namespace DotSpark.Profiler;

internal static class ProfilerExports
{
    public const string GetControlEntryPoint = "DotSparkProfiler_GetControl";

    private static readonly ProfilerControl Control = new();

    [UnmanagedCallersOnly(EntryPoint = GetControlEntryPoint)]
    public static unsafe void* GetControl()
    {
        return ComInterfaceMarshaller<IDotSparkProfilerControl>.ConvertToUnmanaged(new ProfilerControl());
    }
}
