namespace DotSpark.Ipc;

internal static class Program
{
    // exit codes: 0 ok, 2 usage, 3 no samples (profile ran, idle target), 4 attach/analysis failed
    internal const int ExitOk = 0;

    internal const int ExitUsage = 2;

    internal const int ExitNoSamples = 3;

    internal const int ExitAttachFailed = 4;

    private static async Task<int> Main(string[] args)
    {
        if (args.Length == 0)
        {
            return PrintUsage();
        }

        var command = args[0];
        var rest = args[1..];
        try
        {
            return command switch
            {
                "attach" => await AttachCommand.RunAsync(rest).ConfigureAwait(false),
                "heap" => HeapCommand.Run(rest),
                "info" => InfoCommand.Run(rest),
                "list" => ListCommand.Run(rest),
                "help" or "--help" or "-h" => PrintUsage(),
                _ => UnknownCommand(command)
            };
        }
        catch (UsageException ex)
        {
            Console.Error.WriteLine($"error: {ex.Message}");
            return ExitUsage;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"{command} failed: {ex.Message}");
            return ExitAttachFailed;
        }
    }

    private static int UnknownCommand(string command)
    {
        Console.Error.WriteLine($"unknown command: {command}");
        _ = PrintUsage();
        return ExitUsage;
    }

    private static int PrintUsage()
    {
        Console.WriteLine("""
            dotspark-ipc — out-of-process profiling and heap analysis for .NET processes

              dotspark-ipc attach --pid <pid> [--duration <s>] [--out <dir>]
                                  [--grouping by-pool|by-name|as-one] [--only-ticks-over <ms>] [--live]
              dotspark-ipc heap --pid <pid> [--out <dir>]
              dotspark-ipc heap --gcdump <file> [--out <dir>]
              dotspark-ipc heap --dump <file> [--out <dir>]
              dotspark-ipc info --pid <pid>
              dotspark-ipc list

            attach  profiles a running process over the diagnostics IPC (EventPipe sample profiler, the CLR
                    runtime provider and System.Runtime counters). Nothing is injected into the target and
                    the target keeps running; samples only flow while the target is CPU-busy. Writes
                    <out>/dotspark-<pid>-<ts>.sparkprofile and .sparkhealth.
            heap    writes <out>/dotspark-<source>-<ts>.sparkheap (spark HeapData protobuf, <=10000 types).
            info    prints modules, method/type counts and heap size for a running process.
            list    prints the .NET processes publishing a diagnostics endpoint.

            exit codes: 0 ok, 2 usage, 3 no samples, 4 attach/analysis failed
            """);
        return ExitOk;
    }
}
