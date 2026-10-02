using DotSpark.Game;

namespace DotSpark.Ipc;

/// <summary>
/// Profiles an already-running process over the diagnostics IPC. Nothing is loaded into the target:
/// the CLR sample profiler, the GC/JIT/loader events and the runtime counters all arrive through the
/// EventPipe session that <see cref="DotSparkSession"/> opens, so the only requirement is that the
/// current user owns the target and that its runtime publishes a diagnostics endpoint.
/// </summary>
internal static class AttachCommand
{
    private const double DefaultDurationSeconds = 30;

    public static async Task<int> RunAsync(string[] args)
    {
        int? pid = null;
        var duration = TimeSpan.FromSeconds(DefaultDurationSeconds);
        var outDir = Environment.CurrentDirectory;
        var grouping = ThreadGrouping.ByPool;
        var onlyTicksOver = -1L;
        var live = false;

        var reader = new ArgReader(args);
        while (reader.TryNext(out var arg))
        {
            switch (arg)
            {
                case "--pid":
                    pid = ArgReader.Int(reader.Value(arg), arg);
                    break;
                case "--duration":
                    duration = TimeSpan.FromSeconds(ArgReader.Double(reader.Value(arg), arg));
                    break;
                case "--out":
                    outDir = reader.Value(arg);
                    break;
                case "--grouping":
                    grouping = reader.Value(arg) switch
                    {
                        "by-name" => ThreadGrouping.ByName,
                        "as-one" => ThreadGrouping.AsOne,
                        "by-pool" => ThreadGrouping.ByPool,
                        var other => throw new UsageException($"unknown grouping '{other}' (expected by-pool, by-name or as-one)")
                    };
                    break;
                case "--only-ticks-over":
                    onlyTicksOver = ArgReader.Long(reader.Value(arg), arg);
                    break;
                case "--live":
                    live = true;
                    break;
                default:
                    throw new UsageException($"unknown option: {arg}");
            }
        }

        if (pid is not int targetPid || targetPid <= 0)
        {
            throw new UsageException("attach requires --pid <pid>");
        }

        if (duration <= TimeSpan.Zero)
        {
            throw new UsageException("--duration must be positive");
        }

        Directory.CreateDirectory(outDir);
        var options = new DotSparkOptions
        {
            Pid = targetPid,
            OutputDirectory = outDir,
            Grouping = grouping,
            OnlyTicksOverMs = onlyTicksOver
        };

        using var session = new DotSparkSession(NullGameAdapter.Instance, options);
        try
        {
            session.Start();
        }
        catch (Exception ex)
        {
            return AttachFailure($"could not attach to pid {targetPid}", ex);
        }

        if (onlyTicksOver > 0)
        {
            Console.Error.WriteLine(
                "warning: out-of-process attach has no tick source, so --only-ticks-over discards every sample; " +
                "run `dotspark collect` inside the target for tick-filtered profiling");
        }

        Console.WriteLine($"attaching to pid {targetPid} (EventPipe, no injection)...");

        if (live)
        {
            try
            {
                var liveSession = await session.StartLiveAsync().ConfigureAwait(false);
                Console.WriteLine($"live viewer: {liveSession.ViewerUrl}");
                if (liveSession.PendingClients.Count > 0)
                {
                    Console.WriteLine($"pending viewer clients (run `dotspark trust <id>`): {string.Join(", ", liveSession.PendingClients)}");
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"live session unavailable: {ex.Message}");
                live = false;
            }
        }

        var deadline = DateTime.UtcNow + duration;
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(1000).ConfigureAwait(false);
            if (live && DateTime.UtcNow < deadline)
            {
                try
                {
                    await session.PublishLiveAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"live publish failed: {ex.Message}");
                }
            }
        }

        session.Stop();

        var stamp = ArgReader.Timestamp();
        string profilePath;
        string healthPath;
        try
        {
            profilePath = session.SaveSampler(Path.Combine(outDir, $"dotspark-{targetPid}-{stamp}.sparkprofile"));
            healthPath = session.SaveHealth(Path.Combine(outDir, $"dotspark-{targetPid}-{stamp}.sparkhealth"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"could not write the artifacts into '{outDir}': {ex.Message}");
            return Program.ExitAttachFailed;
        }

        var samples = session.Context.SampleCount;
        Console.WriteLine($"samples      : {samples} (dropped {session.Context.DroppedSamples})");
        Console.WriteLine($"gc records   : {session.Context.GcRecords.Count} (pause {session.Context.TotalPauseMs} ms)");
        Console.WriteLine($"managed mthds: {session.Context.ManagedMethods.Count}");
        Console.WriteLine($"profile      : {profilePath} ({new FileInfo(profilePath).Length / 1024} KiB)");
        Console.WriteLine($"health       : {healthPath} ({new FileInfo(healthPath).Length / 1024} KiB)");

        if (samples == 0)
        {
            Console.Error.WriteLine(
                "no samples were collected: the sample profiler only emits stacks while the target is executing managed code. " +
                "Make the target CPU-busy during the capture and retry.");
            return Program.ExitNoSamples;
        }

        return Program.ExitOk;
    }

    /// <summary>
    /// Prints the attach error without a stack trace (the diagnostics client nests the real cause) and
    /// returns the attach-failed exit code. Linux live attach additionally names the ptrace knob that
    /// gates reading another process' memory.
    /// </summary>
    internal static int AttachFailure(string what, Exception ex)
    {
        Console.Error.WriteLine($"{what}: {Flatten(ex)}");
        if (OperatingSystem.IsLinux() && IsPermissionFailure(ex))
        {
            Console.Error.WriteLine(
                "hint: reading another process' memory needs ptrace permission; check /proc/sys/kernel/yama/ptrace_scope " +
                "(1 restricts it to descendants) or run once as root, or use --dump with a dump collected via `dotnet-dump collect`.");
        }

        return Program.ExitAttachFailed;
    }

    internal static string Flatten(Exception ex)
    {
        var message = $"{ex.GetType().Name}: {ex.Message}";
        for (var inner = ex.InnerException; inner is not null; inner = inner.InnerException)
        {
            if (!string.IsNullOrWhiteSpace(inner.Message) && !message.Contains(inner.Message, StringComparison.Ordinal))
            {
                message += $" -> {inner.GetType().Name}: {inner.Message}";
            }
        }

        return message;
    }

    internal static bool IsPermissionFailure(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is UnauthorizedAccessException)
            {
                return true;
            }

            var message = current.Message;
            if (message.Contains("ptrace", StringComparison.OrdinalIgnoreCase)
                || message.Contains("Permission", StringComparison.OrdinalIgnoreCase)
                || message.Contains("Operation not permitted", StringComparison.OrdinalIgnoreCase)
                || message.Contains("Access is denied", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
