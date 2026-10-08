using Microsoft.Diagnostics.NETCore.Client;

namespace DotSpark.Collection;

// Asks the runtime for perf map data on demand over the diagnostics IPC, so the target needs
// no DOTNET_PerfMapEnabled. PerfMapType.All is deliberate: R2R methods only reach the jitdump.
public static class PerfMapBootstrap
{
    public static string PathFor(int pid) => $"/tmp/perf-{pid}.map";

    public static string JitDumpPathFor(int pid) => $"/tmp/jit-{pid}.dump";

    public static string? TryEnable(int pid)
    {
        try
        {
            new DiagnosticsClient(pid).EnablePerfMap(PerfMapType.All);
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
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
