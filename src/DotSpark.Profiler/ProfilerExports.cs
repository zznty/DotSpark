using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace DotSpark.Profiler;

/// <summary>
/// The module's only non-profiler export. Returns a CCW for the singleton control; the CCW and the
/// managed control it wraps are rooted in statics so neither is collected for the process lifetime.
/// </summary>
internal static class ProfilerExports
{
    public const string GetControlEntryPoint = "DotSparkProfiler_GetControl";

    private static readonly ProfilerControl s_control = new();
    private static readonly StrategyBasedComWrappers s_wrappers = new();
    private static nint s_ccw;

    [UnmanagedCallersOnly(EntryPoint = GetControlEntryPoint)]
    public static nint GetControl()
    {
        nint existing = Volatile.Read(ref s_ccw);
        if (existing != 0)
        {
            return existing;
        }

        nint ccw = s_wrappers.GetOrCreateComInterfaceForObject(s_control, CreateComInterfaceFlags.None);
        Volatile.Write(ref s_ccw, ccw);
        return ccw;
    }
}
