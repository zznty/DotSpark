using System.Reflection;
using System.Xml.Linq;

namespace DotSpark.Ipc;

/// <summary>
/// Reads a <c>.gcdump</c> produced by <c>dotnet-gcdump collect</c>. The file is PerfView's
/// <c>Graphs.MemoryGraph</c> FastSerialization stream, which ClrMD's <c>LoadDump</c> does not accept
/// (it handles minidump/ELF-core/Mach-O-core only), and the format's reader is not a published API.
/// The only exact reader that exists is the one inside the <c>dotnet-gcdump</c> tool, so it is loaded
/// and driven through reflection: <c>GCHeapDump</c> deserialises the stream and
/// <c>MemoryGraph.HistogramByTypeXml</c> emits the summed per-type size and count.
///
/// The graph splits every type into size buckets above 1 KiB (<c>Foo (Bytes &gt; 1M)</c>), so bucket
/// names are folded back onto the bare type name; that is what makes the totals match the graph's own
/// <c>TotalSize</c> exactly, unlike the tool's <c>report</c> output, which prints the nominal
/// first-instance size per bucket.
/// </summary>
internal static class GcDumpReader
{
    public const string Source = "gcdump";

    private static string? _toolAssembly;
    private static string _toolVersion = string.Empty;

    public static bool IsGcDumpFile(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            Span<byte> head = stackalloc byte[32];
            var read = stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
            return System.Text.Encoding.ASCII.GetString(head[..read]).Contains("!FastSerialization", StringComparison.Ordinal);
        }
        catch (IOException)
        {
            return false;
        }
    }

    public static HeapHistogram Read(string path)
    {
        var toolAssembly = _toolAssembly ??= LocateToolAssembly();
        if (toolAssembly is null)
        {
            throw new HeapAnalysisException(
                "reading a .gcdump needs the dotnet-gcdump tool, which owns the format's reader " +
                "(ClrMD cannot open FastSerialization .gcdump files). Install it with " +
                "`dotnet tool install -g dotnet-gcdump`, or collect a core dump (`dotnet-dump collect -p <pid>`) and use --dump.");
        }

        var xml = ReadHistogramXml(toolAssembly, path);
        return ParseHistogramXml(xml);
    }

    public static string ToolVersion => _toolVersion;

    private static string ReadHistogramXml(string toolAssembly, string path)
    {
        Assembly tool;
        try
        {
            var directory = Path.GetDirectoryName(toolAssembly)!;
            var fastSerialization = Path.Combine(directory, "Microsoft.Diagnostics.FastSerialization.dll");
            if (File.Exists(fastSerialization))
            {
                _ = Assembly.LoadFrom(fastSerialization);
            }

            tool = Assembly.LoadFrom(toolAssembly);
        }
        catch (Exception ex)
        {
            throw new HeapAnalysisException($"could not load the dotnet-gcdump reader '{toolAssembly}': {AttachCommand.Flatten(ex)}");
        }

        _toolVersion = tool.GetName().Version?.ToString() ?? string.Empty;

        try
        {
            var dumpType = tool.GetType("GCHeapDump", throwOnError: false)
                ?? throw new HeapAnalysisException($"unexpected dotnet-gcdump layout at '{toolAssembly}': type GCHeapDump not found");
            var ctor = dumpType.GetConstructor([typeof(Stream), typeof(string)])
                ?? throw new HeapAnalysisException($"unexpected dotnet-gcdump layout at '{toolAssembly}': GCHeapDump(Stream, string) not found");

            object dump;
            using (var stream = File.OpenRead(path))
            {
                dump = ctor.Invoke([stream, Path.GetFileName(path)]);
            }

            var graph = dumpType.GetProperty("MemoryGraph")?.GetValue(dump)
                ?? throw new HeapAnalysisException($"unexpected dotnet-gcdump layout at '{toolAssembly}': MemoryGraph not found");
            var histogramMethod = graph.GetType().GetMethod("HistogramByTypeXml", [typeof(long)])
                ?? throw new HeapAnalysisException($"unexpected dotnet-gcdump layout at '{toolAssembly}': Graph.HistogramByTypeXml not found");

            return histogramMethod.Invoke(graph, [0L]) as string
                ?? throw new HeapAnalysisException($"dotnet-gcdump returned no histogram for '{path}'");
        }
        catch (HeapAnalysisException)
        {
            throw;
        }
        catch (TargetInvocationException ex)
        {
            throw new HeapAnalysisException($"'{path}' is not a readable .gcdump: {AttachCommand.Flatten(ex.InnerException ?? ex)}");
        }
        catch (Exception ex)
        {
            throw new HeapAnalysisException($"could not read .gcdump '{path}': {AttachCommand.Flatten(ex)}");
        }
    }

    private static HeapHistogram ParseHistogramXml(string xml)
    {
        XElement root;
        try
        {
            root = XDocument.Parse(xml).Root
                ?? throw new HeapAnalysisException("dotnet-gcdump produced an empty heap histogram");
        }
        catch (System.Xml.XmlException ex)
        {
            throw new HeapAnalysisException($"could not parse the dotnet-gcdump histogram: {ex.Message}");
        }

        var builder = new HistogramBuilder();
        foreach (var element in root.Elements("Type"))
        {
            var name = (string?)element.Attribute("Name");
            var size = (long?)element.Attribute("Size");
            var count = (long?)element.Attribute("Count");
            if (name is null || size is null || count is null)
            {
                continue;
            }

            builder.Add(BareTypeName(name), count.Value, size.Value);
        }

        return builder.Build(ClrMdHeap.MaxEntries);
    }

    /// <summary>Folds the size-bucket suffixes the graph reader adds for objects above 1 KiB.</summary>
    private static string BareTypeName(string name)
    {
        const string marker = " (Bytes > ";
        var index = name.LastIndexOf(marker, StringComparison.Ordinal);
        return index > 0 && name.EndsWith(')') ? name[..index] : name;
    }

    private static string? LocateToolAssembly()
    {
        var executableName = OperatingSystem.IsWindows() ? "dotnet-gcdump.exe" : "dotnet-gcdump";
        var executable = FindOnPath(executableName);
        if (executable is not null && FindInToolsRoot(Path.GetDirectoryName(executable)!) is { } fromPath)
        {
            return fromPath;
        }

        // Global tools live under the CLI tools root even when the shim is reachable from elsewhere.
        var cliHome = Environment.GetEnvironmentVariable("DOTNET_CLI_HOME");
        var roots = new List<string>();
        if (!string.IsNullOrEmpty(cliHome))
        {
            roots.Add(Path.Combine(cliHome, ".dotnet", "tools"));
            roots.Add(Path.Combine(cliHome, "tools"));
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(home))
        {
            roots.Add(Path.Combine(home, ".dotnet", "tools"));
        }

        foreach (var root in roots)
        {
            if (Directory.Exists(root) && FindInToolsRoot(root) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private static string? FindInToolsRoot(string toolsRoot)
    {
        var store = Path.Combine(toolsRoot, ".store", "dotnet-gcdump");
        if (Directory.Exists(store))
        {
            try
            {
                var newest = Directory.EnumerateFiles(store, "dotnet-gcdump.dll", SearchOption.AllDirectories)
                    .OrderByDescending(File.GetLastWriteTimeUtc)
                    .FirstOrDefault();
                if (newest is not null)
                {
                    return newest;
                }
            }
            catch (IOException)
            {
            }
        }

        var direct = Path.Combine(toolsRoot, "dotnet-gcdump.dll");
        return File.Exists(direct) ? direct : null;
    }

    private static string? FindOnPath(string fileName)
    {
        var path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(path))
        {
            return null;
        }

        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(directory, fileName);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
            catch (ArgumentException)
            {
            }
        }

        return null;
    }
}
