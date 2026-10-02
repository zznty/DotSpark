namespace DotSpark.Ipc;

/// <summary>A heap histogram could not be produced. <see cref="Permission"/> marks the cases where the
/// OS refused access to the target, so the command can add the ptrace hint instead of guessing.</summary>
internal sealed class HeapAnalysisException(string message, bool permission = false) : Exception(message)
{
    public bool Permission { get; } = permission;
}

/// <summary>Flat per-type histogram: entries are already ranked (bytes desc, then instances desc, then
/// type ordinal) because <c>SparkDataBuilders.BuildHeap</c> assigns <c>order</c> from stream position.</summary>
internal sealed class HeapHistogram
{
    public required IReadOnlyList<(string Type, int Instances, long Bytes)> Entries { get; init; }

    /// <summary>Objects walked, including any dropped by the entry cap.</summary>
    public required long ObjectCount { get; init; }

    /// <summary>Summed shallow size of every walked object, before the cap.</summary>
    public required long TotalBytes { get; init; }

    /// <summary>Distinct type names seen, before the cap.</summary>
    public required int TypeCount { get; init; }

    /// <summary>
    /// False when ClrMD reported the GC structures as not valid for traversal (the runtime was mutating
    /// the heap when the dump was taken). The walk still runs — SOS needs <c>-ignoreGCState</c> for the
    /// same data — but the numbers can be inconsistent.
    /// </summary>
    public bool GcStateInvalid { get; init; }
}

/// <summary>Accumulates name-keyed type statistics and ranks them for the spark heap artifact.</summary>
internal sealed class HistogramBuilder
{
    private readonly Dictionary<string, (long Count, long Bytes)> _byName = new(StringComparer.Ordinal);
    private long _objects;
    private long _bytes;

    public void Add(string type, long count, long bytes)
    {
        if (count <= 0)
        {
            return;
        }

        ref var slot = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(_byName, type, out _);
        slot.Count += count;
        slot.Bytes += bytes;
        _objects += count;
        _bytes += bytes;
    }

    public HeapHistogram Build(int maxEntries, bool gcStateValid = true)
    {
        var ranked = new (string Type, long Count, long Bytes)[_byName.Count];
        var i = 0;
        foreach (var (name, value) in _byName)
        {
            ranked[i++] = (name, value.Count, value.Bytes);
        }

        Array.Sort(ranked, static (a, b) =>
        {
            var byBytes = b.Bytes.CompareTo(a.Bytes);
            if (byBytes != 0)
            {
                return byBytes;
            }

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
