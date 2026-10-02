using Microsoft.Diagnostics.NETCore.Client;

namespace DotSpark.Collection;

/// <summary>Asks the runtime for perf map data on demand over the diagnostics IPC, so the target needs no
/// <c>DOTNET_PerfMapEnabled</c>. <c>PerfMapType.All</c> is deliberate: R2R/precompiled methods only reach the
/// jitdump, so the perfmap alone loses every framework frame.</summary>
public static class PerfMapBootstrap
{
    public static string PathFor(int pid) => $"/tmp/perf-{pid}.map";

    public static string JitDumpPathFor(int pid) => $"/tmp/jit-{pid}.dump";

    public static bool TryEnable(int pid, out string error)
    {
        error = string.Empty;
        try
        {
            new DiagnosticsClient(pid).EnablePerfMap(PerfMapType.All);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public static void Disable(int pid)
    {
        try
        {
            new DiagnosticsClient(pid).DisablePerfMap();
        }
        catch (Exception)
        {
        }
    }
}
