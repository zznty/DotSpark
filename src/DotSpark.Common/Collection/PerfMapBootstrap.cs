using Microsoft.Diagnostics.NETCore.Client;

namespace DotSpark.Collection;

/// <summary>
/// Perf map bootstrap. Since .NET 8 a tool can ask the runtime for perf map data on demand over the
/// diagnostics IPC (<c>Microsoft-DotNETCore-PerfMap</c>), which avoids requiring
/// <c>DOTNET_PerfMapEnabled</c> on the target. <c>PerfMapType.All</c> is deliberate: the runtime does
/// not log R2R/precompiled methods to the perfmap file, only to the jitdump, so asking for the perfmap
/// alone loses every framework frame.
/// </summary>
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
