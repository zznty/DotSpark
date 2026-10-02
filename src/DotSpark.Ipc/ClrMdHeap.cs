using System.Diagnostics;
using Microsoft.Diagnostics.Runtime;

namespace DotSpark.Ipc;

/// <summary>
/// Heap histograms from ClrMD: a live process (<c>AttachToProcess</c>, which reads the target's memory
/// through ptrace on Linux and pauses it for the walk) or an offline dump (<c>LoadDump</c>, minidump /
/// ELF core / Mach-O core). Objects are grouped by <see cref="ClrType"/> identity while walking and
/// only materialised as names at the end, so two modules defining the same name cannot collide mid-walk.
/// </summary>
internal static class ClrMdHeap
{
    public const int MaxEntries = 10_000;

    public static HeapHistogram CollectLive(int pid, out long pauseMs, out string runtimeVersion)
    {
        var stopwatch = Stopwatch.StartNew();
        DataTarget target;
        try
        {
            target = DataTarget.AttachToProcess(pid, suspend: true);
        }
        catch (Exception ex)
        {
            throw new HeapAnalysisException(
                $"could not attach to pid {pid}: {AttachCommand.Flatten(ex)}",
                AttachCommand.IsPermissionFailure(ex));
        }

        using (target)
        {
            var runtime = OpenRuntime(target, $"pid {pid}");
            runtimeVersion = DescribeRuntimeVersion(runtime);
            var histogram = WalkOrThrow(runtime, $"heap walk of pid {pid} failed (the target may have exited)");
            pauseMs = stopwatch.ElapsedMilliseconds;
            return histogram;
        }
    }

    public static HeapHistogram CollectDump(string path, out string runtimeVersion)
    {
        DataTarget target;
        try
        {
            target = DataTarget.LoadDump(path);
        }
        catch (Exception ex)
        {
            throw new HeapAnalysisException($"could not read dump '{path}': {AttachCommand.Flatten(ex)}");
        }

        using (target)
        {
            var runtime = OpenRuntime(target, $"dump '{path}'");
            runtimeVersion = DescribeRuntimeVersion(runtime);
            return WalkOrThrow(runtime, $"heap walk of '{path}' failed");
        }
    }

    private static HeapHistogram WalkOrThrow(ClrRuntime runtime, string failure)
    {
        try
        {
            return Walk(runtime);
        }
        catch (HeapAnalysisException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new HeapAnalysisException($"{failure}: {AttachCommand.Flatten(ex)}", AttachCommand.IsPermissionFailure(ex));
        }
    }

    /// <summary>ClrMD's sentinel when the runtime version could not be read from the image (common on
    /// Linux, where the ELF file version is unavailable).</summary>
    private static readonly Version UnknownRuntimeVersion = new(42, 42, 42, 42424);

    internal static ClrRuntime OpenRuntime(DataTarget target, string label)
    {
        if (target.ClrVersions.Length == 0)
        {
            throw new HeapAnalysisException($"no managed runtime in {label} (NativeAOT or native process)");
        }

        var clr = target.ClrVersions[0];
        try
        {
            return clr.CreateRuntime();
        }
        catch (Exception ex)
        {
            throw new HeapAnalysisException(
                $"could not create a .NET {clr.Version} runtime over {label} (missing/mismatched DAC?): {AttachCommand.Flatten(ex)}");
        }
    }

    /// <summary>
    /// Runtime version for display/artifacts. When ClrMD cannot read it, the shared framework
    /// directory that holds the runtime module names it (<c>.../Microsoft.NETCore.App/10.0.0/libcoreclr.so</c>).
    /// </summary>
    internal static string DescribeRuntimeVersion(ClrRuntime runtime)
    {
        var clr = runtime.ClrInfo;
        if (clr.Version != UnknownRuntimeVersion && clr.Version.Major != 0)
        {
            return clr.Version.ToString();
        }

        var fileName = clr.ModuleInfo?.FileName;
        if (!string.IsNullOrEmpty(fileName))
        {
            var directory = Path.GetFileName(Path.GetDirectoryName(fileName) ?? string.Empty);
            if (Version.TryParse(directory, out var fromPath))
            {
                return fromPath.ToString();
            }
        }

        return "unknown";
    }

    private static HeapHistogram Walk(ClrRuntime runtime)
    {
        using (runtime)
        {
            var heap = runtime.Heap;
            // CanWalkHeap mirrors SOS's GC-state gate: false means the dump/attachment was taken while
            // the runtime was mutating the heap. SOS needs -ignoreGCState to read such a dump; refusing
            // would reject data that is usually complete, so walk it and flag the result instead.
            var perType = new Dictionary<ClrType, (long Count, long Bytes)>();
            foreach (var obj in heap.EnumerateObjects())
            {
                if (!obj.IsValid || obj.IsFree)
                {
                    continue;
                }

                var type = obj.Type;
                if (type is null)
                {
                    continue;
                }

                ref var slot = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(perType, type, out _);
                slot.Count++;
                slot.Bytes += (long)obj.Size;
            }

            if (perType.Count == 0)
            {
                throw new HeapAnalysisException(
                    heap.CanWalkHeap
                        ? "the heap walk found no objects"
                        : "the heap walk found no objects and the GC structures are not in a valid state for traversal");
            }

            var builder = new HistogramBuilder();
            foreach (var (type, value) in perType)
            {
                builder.Add(type.Name ?? "<unknown>", value.Count, value.Bytes);
            }

            return builder.Build(MaxEntries, heap.CanWalkHeap);
        }
    }
}
