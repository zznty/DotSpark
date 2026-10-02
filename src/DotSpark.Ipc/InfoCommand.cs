using System.Diagnostics;
using System.Globalization;
using Microsoft.Diagnostics.Runtime;

namespace DotSpark.Ipc;

/// <summary>
/// Runtime facts for a live process, read through ClrMD. Attaching suspends the target for the walk
/// (that is what makes the module/type enumeration consistent), so this is an explicit command and not
/// a side effect of anything else.
/// </summary>
internal static class InfoCommand
{
    public static int Run(string[] args)
    {
        int? pid = null;
        var reader = new ArgReader(args);
        while (reader.TryNext(out var arg))
        {
            switch (arg)
            {
                case "--pid":
                    pid = ArgReader.Int(reader.Value(arg), arg);
                    break;
                default:
                    throw new UsageException($"unknown option: {arg}");
            }
        }

        if (pid is not int targetPid || targetPid <= 0)
        {
            throw new UsageException("info requires --pid <pid>");
        }

        DataTarget target;
        try
        {
            target = DataTarget.AttachToProcess(targetPid, suspend: true);
        }
        catch (Exception ex)
        {
            return AttachCommand.AttachFailure($"could not attach to pid {targetPid}", ex);
        }

        using (target)
        {
            ClrRuntime runtime;
            try
            {
                runtime = ClrMdHeap.OpenRuntime(target, $"pid {targetPid}");
            }
            catch (HeapAnalysisException ex)
            {
                Console.Error.WriteLine(ex.Message);
                return Program.ExitAttachFailed;
            }

            using (runtime)
            {
                try
                {
                    var processName = ProcessName(targetPid);
                    var (types, methods, modules) = CountTypesAndMethods(runtime);

                    Console.WriteLine($"pid         : {targetPid}");
                    Console.WriteLine($"process     : {processName}");
                    Console.WriteLine($"runtime     : .NET {ClrMdHeap.DescribeRuntimeVersion(runtime)} ({runtime.ClrInfo.Flavor})");
                    Console.WriteLine($"modules     : {modules}");
                    Console.WriteLine($"types       : {types}");
                    Console.WriteLine($"methods     : {methods}");
                    Console.WriteLine($"heap        : {FormatBytes(HeapBytes(runtime))}");

                    Console.WriteLine("modules:");
                    foreach (var module in runtime.EnumerateModules())
                    {
                        var name = module.Name ?? module.AssemblyName ?? "<unnamed>";
                        Console.WriteLine($"  {name}  ({FormatBytes((long)module.Size)})");
                    }
                }
                catch (Exception ex)
                {
                    return AttachCommand.AttachFailure($"could not read the runtime facts of pid {targetPid} (the target may have exited)", ex);
                }
            }
        }

        return Program.ExitOk;
    }

    private static (long Types, long Methods, long Modules) CountTypesAndMethods(ClrRuntime runtime)
    {
        long types = 0;
        long methods = 0;
        long modules = 0;
        foreach (var module in runtime.EnumerateModules())
        {
            modules++;
            foreach (var (methodTable, _) in module.EnumerateTypeDefToMethodTableMap())
            {
                types++;
                var type = runtime.GetTypeByMethodTable(methodTable);
                if (type is not null)
                {
                    methods += type.Methods.Length;
                }
            }
        }

        return (types, methods, modules);
    }

    private static long HeapBytes(ClrRuntime runtime)
    {
        long bytes = 0;
        foreach (var segment in runtime.Heap.Segments)
        {
            bytes += (long)segment.Length;
        }

        return bytes;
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

    private static string FormatBytes(long bytes) =>
        bytes >= 1024L * 1024 * 1024
            ? (bytes / 1024.0 / 1024.0 / 1024.0).ToString("F2", CultureInfo.InvariantCulture) + " GiB"
            : bytes >= 1024 * 1024
                ? (bytes / 1024.0 / 1024.0).ToString("F1", CultureInfo.InvariantCulture) + " MiB"
                : bytes >= 1024
                    ? (bytes / 1024.0).ToString("F1", CultureInfo.InvariantCulture) + " KiB"
                    : bytes + " B";
}
