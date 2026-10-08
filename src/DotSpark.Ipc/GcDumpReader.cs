using System.Xml.Linq;
using Graphs;
using Microsoft.Diagnostics.Tools.GCDump;

namespace DotSpark.Ipc;

// Reads .gcdump streams (PerfView Graphs.MemoryGraph FastSerialization) with the reader
// vendored from dotnet/diagnostics (MIT) under GcDump/: ClrMD cannot open them.
internal static class GcDumpReader
{
    public const string Source = "gcdump";

    public static bool IsGcDumpFile(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            Span<byte> head = stackalloc byte[32];
            var read = stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
            return head[..read].StartsWith("!FastSerialization"u8);
        }
        catch (IOException)
        {
            return false;
        }
    }

    public static HeapHistogram Read(string path)
    {
        MemoryGraph graph;
        try
        {
            using var stream = File.OpenRead(path);
            graph = new GCHeapDump(stream, Path.GetFileName(path)).MemoryGraph;
        }
        catch (HeapAnalysisException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new HeapAnalysisException($"'{path}' is not a readable .gcdump: {AttachCommand.Flatten(ex)}");
        }

        return Histogram(graph, path);
    }

    public static HeapHistogram Collect(int pid, TimeSpan timeout)
    {
        var graph = new MemoryGraph(50_000);
        var collected = EventPipeDotNetHeapDumper.DumpFromEventPipe(
            CancellationToken.None, pid, null!, graph, TextWriter.Null,
            (int)Math.Max(1, timeout.TotalSeconds), new DotNetHeapInfo());
        if (!collected)
            throw new HeapAnalysisException($"collecting a heap dump from pid {pid} produced no GC data");

        graph.AllowReading();
        return Histogram(graph, $"pid {pid}");
    }

    private static HeapHistogram Histogram(MemoryGraph graph, string where)
    {
        string xml;
        try
        {
            xml = graph.HistogramByTypeXml(0)
                ?? throw new HeapAnalysisException($"heap histogram came back empty for '{where}'");
        }
        catch (HeapAnalysisException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new HeapAnalysisException($"could not build the heap histogram for '{where}': {AttachCommand.Flatten(ex)}");
        }

        return ParseHistogramXml(xml);
    }

    private static HeapHistogram ParseHistogramXml(string xml)
    {
        XElement root;
        try
        {
            root = XDocument.Parse(xml).Root
            ?? throw new HeapAnalysisException("heap histogram came back empty");
        }
        catch (System.Xml.XmlException ex)
        {
            throw new HeapAnalysisException($"could not parse the heap histogram: {ex.Message}");
        }

        var builder = new HistogramBuilder();
        foreach (var element in root.Elements("Type"))
        {
            var name = (string?)element.Attribute("Name");
            var size = (long?)element.Attribute("Size");
            var count = (long?)element.Attribute("Count");
            if (name is null || size is null || count is null)
                continue;

            builder.Add(BareTypeName(name), count.Value, size.Value);
        }

        return builder.Build(ClrMdHeap.MaxEntries);
    }

    // The graph splits a type into size buckets above 1 KiB (Foo (Bytes > 1M)), folded back onto the bare name.
    private static string BareTypeName(string name)
    {
        const string marker = " (Bytes > ";
        var index = name.LastIndexOf(marker, StringComparison.Ordinal);
        return index > 0 && name.EndsWith(')') ? name[..index] : name;
    }
}
