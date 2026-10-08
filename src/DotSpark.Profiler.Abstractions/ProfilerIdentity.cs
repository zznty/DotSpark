namespace DotSpark.Profiler.Abstractions;

// Profiler identity: the CLR profiler GUID the runtime matches against CORECLR_PROFILER / AttachProfiler, and the native library name.
public static class ProfilerIdentity
{
    public const string GuidString = "cf01371d-f5b9-4800-8e8c-c2a42425ec4c";

    public static readonly Guid Guid = new(GuidString);

    public const string WindowsLibrary = "DotSparkProfiler.dll";

    public const string UnixLibrary = "DotSparkProfiler.so";

    public const string MacLibrary = "DotSparkProfiler.dylib";

    public static string LibraryFileName =>
        OperatingSystem.IsWindows() ? WindowsLibrary : OperatingSystem.IsMacOS() ? MacLibrary : UnixLibrary;
}
