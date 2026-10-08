using System.Runtime.InteropServices;
using DotSpark.Profiler.Abstractions;
using Microsoft.Diagnostics.NETCore.Client;

namespace DotSpark.Collection;

// Loads the NativeAOT profiler sidecar through DiagnosticsClient.AttachProfiler, so the target
// needs no CORECLR_PROFILER* launch environment. The log destination travels in the attach
// payload (UTF-8 text), because an attached profiler cannot read the target's environment.
public static class SidecarAttach
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(15);

    public static string? Locate(string? explicitPath = null) =>
        Locate(explicitPath, AppContext.BaseDirectory, AssemblyDirectory());

    internal static string? Locate(string? explicitPath, string? baseDirectory, string? assemblyDirectory)
    {
        if (!string.IsNullOrEmpty(explicitPath))
            return File.Exists(explicitPath) ? explicitPath : null;

        var name = ProfilerIdentity.LibraryFileName;
        foreach (var directory in new[] { baseDirectory, assemblyDirectory })
        {
            if (string.IsNullOrEmpty(directory))
                continue;
            var flat = Path.GetFullPath(Path.Combine(directory, name));
            if (File.Exists(flat))
                return flat;
            if (NativeAsset(directory, name) is { } packaged)
                return packaged;
        }

        return null;
    }

    private static string? NativeAsset(string directory, string name)
    {
        var runtimes = Path.Combine(directory, "runtimes");
        if (!Directory.Exists(runtimes))
            return null;

        var exact = Path.GetFullPath(Path.Combine(runtimes, RuntimeInformation.RuntimeIdentifier, "native", name));
        if (File.Exists(exact))
            return exact;

        string[] candidates;
        try
        {
            candidates = Directory
                .GetDirectories(runtimes)
                .Select(folder => Path.Combine(folder, "native", name))
                .Where(File.Exists)
                .Select(Path.GetFullPath)
                .ToArray();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        return candidates.Length == 1 ? candidates[0] : null;
    }

    public static void Attach(int pid, string libraryPath, string logPath, TimeSpan? timeout = null)
    {
        if (!File.Exists(libraryPath))
            throw new FileNotFoundException($"sidecar library not found: {libraryPath}");

        try
        {
            new DiagnosticsClient(pid).AttachProfiler(
                timeout ?? DefaultTimeout,
                ProfilerIdentity.Guid,
                libraryPath,
                System.Text.Encoding.UTF8.GetBytes(logPath));
        }
        catch (ServerNotAvailableException ex)
        {
            throw new InvalidOperationException($"target {pid} has no reachable diagnostics port: {ex.Message}", ex);
        }
        catch (ProfilerAlreadyActiveException ex)
        {
            throw new InvalidOperationException("the profiler refused attach (InitializeForAttach failed)", ex);
        }
        catch (TimeoutException ex)
        {
            throw new TimeoutException($"attach to {pid} timed out", ex);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"attach to {pid} failed: {ex.Message}", ex);
        }
    }

    public static bool IsLoaded(int pid)
    {
        if (!OperatingSystem.IsLinux())
            return false;

        try
        {
            var maps = $"/proc/{pid}/maps";
            if (!File.Exists(maps))
                return false;
            var name = Path.GetFileNameWithoutExtension(ProfilerIdentity.LibraryFileName);
            foreach (var line in File.ReadLines(maps))
            {
                if (line.Contains(name, StringComparison.Ordinal))
                    return true;
            }
        }
        catch (IOException)
        {
        }

        return false;
    }

    private static string? AssemblyDirectory()
    {
        var location = typeof(SidecarAttach).Assembly.Location;
        return string.IsNullOrEmpty(location) ? null : Path.GetDirectoryName(location);
    }
}
