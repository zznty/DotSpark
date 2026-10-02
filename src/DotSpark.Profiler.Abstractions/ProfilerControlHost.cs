using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace DotSpark.Profiler.Abstractions;

/// <summary>
/// Loads a <c>DotSparkProfiler</c> sidecar module and exposes its <see cref="IDotSparkProfilerControl"/>.
/// </summary>
/// <remarks>
/// The module handle, the single exported entry point, the <see cref="ComWrappers"/> instance and the
/// returned RCW are pinned in statics for the process lifetime: the control object is refcounted
/// through its CCW, and releasing the RCW would tear it down while the profilee is still live.
/// Loading a path the CLR already mapped as the profiler resolves to the same handle, so this is also
/// how a process reads its own sidecar's counters.
/// </remarks>
public static class ProfilerControlHost
{
    public const string EntryPointName = "DotSparkProfiler_GetControl";

    private static readonly object s_gate = new();
    private static nint s_moduleHandle;
    private static nint s_entryPoint;
    private static ComWrappers? s_wrappers;
    private static IDotSparkProfilerControl? s_control;
    private static string? s_modulePath;

    /// <summary>The connected control, or <see langword="null"/> before a successful <see cref="TryConnect"/>.</summary>
    public static IDotSparkProfilerControl? Current => s_control;

    public static bool TryConnect(string modulePath, out IDotSparkProfilerControl? control, out string error)
    {
        lock (s_gate)
        {
            if (s_modulePath is not null && !SamePath(s_modulePath, modulePath))
            {
                // One sidecar per process: the entry point resolves to a process-wide singleton, so a
                // second module would silently hand back the first one's state.
                control = null;
                error = $"already connected to '{s_modulePath}'";
                return false;
            }

            try
            {
                if (s_moduleHandle == 0)
                {
                    s_moduleHandle = NativeLibrary.Load(modulePath);
                    s_modulePath = modulePath;
                }

                if (s_entryPoint == 0 && !NativeLibrary.TryGetExport(s_moduleHandle, EntryPointName, out s_entryPoint))
                {
                    control = null;
                    error = $"export '{EntryPointName}' not found in '{modulePath}'";
                    return false;
                }
            }
            catch (Exception ex)
            {
                control = null;
                error = $"failed to load '{modulePath}': {ex.Message}";
                return false;
            }

            nint instance;
            try
            {
                unsafe
                {
                    instance = ((delegate* unmanaged<nint>)s_entryPoint)();
                }
            }
            catch (Exception ex)
            {
                control = null;
                error = $"{EntryPointName} threw: {ex.Message}";
                return false;
            }

            if (instance == 0)
            {
                control = null;
                error = $"{EntryPointName} returned a null interface pointer";
                return false;
            }

            try
            {
                s_wrappers ??= new StrategyBasedComWrappers();
                object rcw = s_wrappers.GetOrCreateObjectForComInstance(instance, CreateObjectFlags.None);
                var typed = (IDotSparkProfilerControl)rcw;
                s_control = typed;
                control = typed;
                error = string.Empty;
                return true;
            }
            catch (Exception ex)
            {
                control = null;
                error = $"interface pointer 0x{instance:x} is not an IDotSparkProfilerControl: {ex.Message}";
                return false;
            }
        }
    }

    private static bool SamePath(string left, string right)
    {
        try
        {
            return string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.Ordinal);
        }
        catch (Exception)
        {
            return string.Equals(left, right, StringComparison.Ordinal);
        }
    }
}
