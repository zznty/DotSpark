namespace DotSpark.Ipc;

internal sealed class HeapAnalysisException(string message, bool permission = false) : Exception(message)
{
    public bool Permission { get; } = permission;
}

internal sealed class HeapHistogram
{
    public required IReadOnlyList<(string Type, int Instances, long Bytes)> Entries { get; init; }

    public required long ObjectCount { get; init; }

    public required long TotalBytes { get; init; }

    public required int TypeCount { get; init; }

    public bool GcStateInvalid { get; init; }
}

internal sealed class HistogramBuilder
{
    private readonly Dictionary<string, (long Count, long Bytes)> _byName = new(StringComparer.Ordinal);
    private long _objects;
    private long _bytes;

    public void Add(string type, long count, long bytes)
    {
        if (count <= 0)
            return;

        ref var slot = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(_byName, type, out _);
        slot.Count += count;
        slot.Bytes += bytes;
        _objects += count;
        _bytes += bytes;
    }

    // Entries are ranked (bytes desc, instances desc, type ordinal): BuildHeap assigns order from stream position.
    public HeapHistogram Build(int maxEntries, bool gcStateValid = true)
    {
        var ranked = new (string Type, long Count, long Bytes)[_byName.Count];
        var i = 0;
        foreach (var (name, value) in _byName)
            ranked[i++] = (name, value.Count, value.Bytes);

        Array.Sort(ranked, static (a, b) =>
        {
            var byBytes = b.Bytes.CompareTo(a.Bytes);
            if (byBytes != 0)
                return byBytes;

            var byCount = b.Count.CompareTo(a.Count);
            return byCount != 0 ? byCount : string.CompareOrdinal(a.Type, b.Type);
        });

        var take = Math.Min(maxEntries, ranked.Length);
        var entries = new (string Type, int Instances, long Bytes)[take];
        for (var index = 0; index < take; index++)
        {
            var item = ranked[index];
            entries[index] = (item.Type, (int)Math.Min(item.Count, int.MaxValue), item.Bytes);
        }

        return new HeapHistogram
        {
            Entries = entries,
            ObjectCount = _objects,
            TotalBytes = _bytes,
            TypeCount = ranked.Length,
            GcStateInvalid = !gcStateValid
        };
    }
}
