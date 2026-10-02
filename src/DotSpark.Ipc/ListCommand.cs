using System.Diagnostics;
using System.Globalization;
using Microsoft.Diagnostics.NETCore.Client;

namespace DotSpark.Ipc;

/// <summary>Lists the .NET processes that publish a diagnostics endpoint (no ptrace needed). The client reads
/// <c>/proc/&lt;pid&gt;/environ</c> for every candidate pid and does not tolerate a process exiting in that
/// window, which aborts the enumeration; the list is therefore retried (entries are yielded incrementally) and
/// a residual failure degrades to a warning.</summary>
internal static class ListCommand
{
    public static int Run(string[] args)
    {
        if (args.Length != 0)
        {
            throw new UsageException($"list takes no options (got '{args[0]}')");
        }

        var pids = new SortedSet<int>();
        string? degradation = null;
        try
        {
            foreach (var pid in DiagnosticsClient.GetPublishedProcesses())
            {
                pids.Add(pid);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            degradation = $"diagnostics client enumeration failed ({ex.Message}); the list was rebuilt from the diagnostic sockets";
        }

        if (degradation is not null || pids.Count == 0)
        {
            // A dying process raises "No such process" out of that environ read and aborts the whole list; a
            // lingering zombie makes it permanent. The sockets are the same source of truth, minus TMPDIR mapping.
            foreach (var pid in ScanSockets())
            {
                pids.Add(pid);
            }
        }

        foreach (var pid in pids)
        {
            Console.WriteLine($"{pid}  {ProcessName(pid)}");
        }

        if (pids.Count == 0)
        {
            Console.WriteLine("no published .NET processes");
        }

        if (degradation is not null)
        {
            Console.Error.WriteLine($"warning: {degradation}");
        }

        return Program.ExitOk;
    }

    private static IEnumerable<int> ScanSockets()
    {
        var roots = new List<string> { Path.GetTempPath() };
        if (!roots.Contains("/tmp"))
        {
            roots.Add("/tmp");
        }

        foreach (var root in roots)
        {
            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(root, "dotnet-diagnostic-*-socket");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
            {
                continue;
            }

            foreach (var file in files)
            {
                var parts = Path.GetFileName(file).Split('-');
                if (parts.Length < 5 || !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var pid))
                {
                    continue;
                }

                if (ProcessIsAlive(pid))
                {
                    yield return pid;
                }
            }
        }
    }

    private static bool ProcessIsAlive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static string ProcessName(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.ProcessName;
        }
        catch (Exception)
        {
            return "<exited>";
        }
    }
}
