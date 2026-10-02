using System.Runtime.InteropServices;
using DotSpark.Profiler.Abstractions;
using Microsoft.Diagnostics.NETCore.Client;

namespace DotSpark.Collection;

/// <summary>Loads the NativeAOT profiler sidecar into a running process through <c>DiagnosticsClient.AttachProfiler</c>,
/// so the target needs no <c>CORECLR_PROFILER*</c> launch environment.</summary>
/// <remarks>The sidecar is bundled next to <c>DotSpark.Common</c> under <c>runtimes/&lt;rid&gt;/native/</c>; the log
/// destination travels in the attach payload (UTF-8 text), because an attached profiler cannot read the target's environment.</remarks>
public static class SidecarAttach
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(15);

    /// <summary>Finds the bundled sidecar: explicit path, application directory, then the directory our own
    /// assembly was loaded from (a plugin host or <c>dotnet exec</c> need not run from where our files are), each
    /// flattened first and then under the package's <c>runtimes/&lt;rid&gt;/native</c>; the rid is the runtime's
    /// own, never a mapping guess — flavour rids such as <c>linux-musl-x64</c> included.</summary>
    public static string? Locate(string? explicitPath = null) =>
        Locate(explicitPath, AppContext.BaseDirectory, AssemblyDirectory());

    internal static string? Locate(string? explicitPath, string? baseDirectory, string? assemblyDirectory)
    {
        if (!string.IsNullOrEmpty(explicitPath))
        {
            return File.Exists(explicitPath) ? explicitPath : null;
        }

        var name = ProfilerIdentity.LibraryFileName;
        foreach (var directory in new[] { baseDirectory, assemblyDirectory })
        {
            if (string.IsNullOrEmpty(directory))
            {
                continue;
            }

            var flat = Path.GetFullPath(Path.Combine(directory, name));
            if (File.Exists(flat))
            {
                return flat;
            }

            var packaged = NativeAsset(directory, name);
            if (packaged is not null)
            {
                return packaged;
            }
        }

        return null;
    }

    /// <summary>The <c>runtimes/&lt;rid&gt;/native</c> asset: the runtime's own rid wins, but a package carrying
    /// exactly one rid folder is accepted across a portable/flavoured mismatch; two or more foreign folders are
    /// ambiguous, and then null — the caller reports the miss rather than load a library for the wrong libc.</summary>
    private static string? NativeAsset(string directory, string name)
    {
        var runtimes = Path.Combine(directory, "runtimes");
        if (!Directory.Exists(runtimes))
        {
            return null;
        }

        var exact = Path.GetFullPath(Path.Combine(runtimes, RuntimeInformation.RuntimeIdentifier, "native", name));
        if (File.Exists(exact))
        {
            return exact;
        }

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
            // An unreadable layout is a miss, never fatal: the attach path reports it as a soft failure.
            return null;
        }

        return candidates.Length == 1 ? candidates[0] : null;
    }

    /// <summary>Attaches the sidecar to <paramref name="pid"/>, logging to <paramref name="logPath"/>; false with a human-readable reason on any failure.</summary>
    public static bool TryAttach(int pid, string libraryPath, string logPath, out string error, TimeSpan? timeout = null)
    {
        error = string.Empty;
        if (!File.Exists(libraryPath))
        {
            error = $"sidecar library not found: {libraryPath}";
            return false;
        }

        try
        {
            var client = new DiagnosticsClient(pid);
            client.AttachProfiler(
                timeout ?? DefaultTimeout,
                ProfilerIdentity.Guid,
                libraryPath,
                System.Text.Encoding.UTF8.GetBytes(logPath));
            return true;
        }
        catch (ServerNotAvailableException ex)
        {
            error = $"target {pid} has no reachable diagnostics port: {ex.Message}";
            return false;
        }
        catch (Exception ex)
        {
            error = Describe(pid, ex);
            return false;
        }
    }

    /// <summary>True when the sidecar is mapped into the target (Linux <c>/proc</c> check).</summary>
    public static bool IsLoaded(int pid)
    {
        if (!OperatingSystem.IsLinux())
        {
            return false;
        }

        try
        {
            var maps = $"/proc/{pid}/maps";
            if (!File.Exists(maps))
            {
                return false;
            }

            var name = Path.GetFileNameWithoutExtension(ProfilerIdentity.LibraryFileName);
            foreach (var line in File.ReadLines(maps))
            {
                if (line.Contains(name, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }
        catch (IOException)
        {
        }

        return false;
    }

    /// <summary>Directory this assembly was loaded from; null for a single-file bundle, where the sidecar has to sit next to the host instead.</summary>
    private static string? AssemblyDirectory()
    {
        var location = typeof(SidecarAttach).Assembly.Location;
        return string.IsNullOrEmpty(location) ? null : Path.GetDirectoryName(location);
    }

    private static string Describe(int pid, Exception ex)
    {
        var message = ex.Message;
        if (message.Contains("CORPROF_E_PROFILER_NOT_ATTACHABLE", StringComparison.OrdinalIgnoreCase))
        {
            return "the profiler refused attach (InitializeForAttach failed)";
        }

        if (ex is TimeoutException)
        {
            return $"attach to {pid} timed out";
        }

        return $"attach to {pid} failed: {message}";
    }
}
