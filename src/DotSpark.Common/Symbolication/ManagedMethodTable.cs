namespace DotSpark.Symbolication;

/// <summary>Ranges of JIT-compiled managed methods, fed from EventPipe/rundown or the profiler
/// sidecar. Writers publish a new sorted array; readers never lock.</summary>
public sealed class ManagedMethodTable : ISymbolResolver
{
    private Entry[] _entries = [];

    public ManagedMethodTable(string name = "managed:rundown") => Name = name;

    public string Name { get; }

    public int Count => Volatile.Read(ref _entries).Length;

    public void Add(
        ulong start,
        ulong end,
        string module,
        string className,
        string methodName,
        string? methodDesc,
        int lineNumber)
    {
        ArgumentNullException.ThrowIfNull(module);
        ArgumentNullException.ThrowIfNull(className);
        ArgumentNullException.ThrowIfNull(methodName);

        if (end <= start)
            return;

        var current = Volatile.Read(ref _entries);
        var next = new Entry[current.Length + 1];
        Array.Copy(current, next, current.Length);
        next[^1] = new Entry(start, end, module, className, methodName, methodDesc, lineNumber);
        Array.Sort(next, static (a, b) => a.Start.CompareTo(b.Start));
        Volatile.Write(ref _entries, next);
    }

    public bool TryResolve(in SymbolQuery query, out SymbolResult result)
    {
        result = default;
        var entries = Volatile.Read(ref _entries);
        ulong ip = query.Ip;

        int lo = 0, hi = entries.Length - 1, found = -1;
        while (lo <= hi)
        {
            int mid = (int)(((uint)lo + (uint)hi) >> 1);
            if (entries[mid].Start <= ip)
            {
                found = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        if (found < 0 || ip >= entries[found].End)
            return false;

        ref readonly var entry = ref entries[found];
        result = new SymbolResult(
            entry.Module,
            entry.ClassName,
            entry.MethodName,
            entry.MethodDesc,
            entry.LineNumber,
            SymbolKind.Managed,
            Name);
        return true;
    }

    private readonly record struct Entry(
        ulong Start,
        ulong End,
        string Module,
        string ClassName,
        string MethodName,
        string? MethodDesc,
        int LineNumber);
}
