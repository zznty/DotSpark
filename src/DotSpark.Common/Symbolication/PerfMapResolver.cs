using System.Globalization;

namespace DotSpark.Symbolication;

/// <summary>Symbols written by the CoreCLR JIT into <c>/tmp/perf-{pid}.map</c> (one line per compiled
/// method: <c>hex-start hex-size name</c>). The file is append-only, so <see cref="Refresh"/>
/// re-reads it and publishes a new sorted table.</summary>
public sealed class PerfMapResolver : ISymbolResolver
{
    private readonly string _path;
    private Table _table = Table.Empty;

    public PerfMapResolver(int pid, string? path = null) => _path = path ?? $"/tmp/perf-{pid}.map";

    public string Name => "perfmap";

    public int Count => Volatile.Read(ref _table).Starts.Length;

    public void Refresh()
    {
        var entries = new List<(ulong Start, ulong End, string Symbol)>(1024);
        try
        {
            foreach (var line in File.ReadLines(_path))
            {
                if (TryParseLine(line, out var start, out var end, out var symbol))
                    entries.Add((start, end, symbol));
            }
        }
        catch
        {
            return;
        }

        entries.Sort(static (a, b) => a.Start.CompareTo(b.Start));

        int n = entries.Count;
        var starts = new ulong[n];
        var ends = new ulong[n];
        var symbols = new string[n];
        for (int i = 0; i < n; i++)
        {
            var entry = entries[i];
            starts[i] = entry.Start;
            ends[i] = entry.End;
            symbols[i] = entry.Symbol;
        }

        Volatile.Write(ref _table, new Table(starts, ends, symbols));
    }

    public bool TryResolve(in SymbolQuery query, out SymbolResult result)
    {
        result = default;
        var table = Volatile.Read(ref _table);
        ulong ip = query.Ip;

        int lo = 0, hi = table.Starts.Length - 1, found = -1;
        while (lo <= hi)
        {
            int mid = (int)(((uint)lo + (uint)hi) >> 1);
            if (table.Starts[mid] <= ip)
            {
                found = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        if (found < 0 || ip >= table.Ends[found])
            return false;

        var symbol = table.Symbols[found];
        result = TryParseManaged(symbol, out var module, out var className, out var methodName, out var methodDesc)
            ? new SymbolResult(module, className, methodName, methodDesc, -1, SymbolKind.Jit, Name)
            : new SymbolResult(string.Empty, string.Empty, symbol, null, -1, SymbolKind.Native, Name);
        return true;
    }

    private static bool TryParseLine(ReadOnlySpan<char> line, out ulong start, out ulong end, out string symbol)
    {
        start = 0;
        end = 0;
        symbol = string.Empty;

        line = line.Trim();
        if (line.Length == 0 || line[0] == '#')
            return false;

        int i = line.IndexOf(' ');
        if (i <= 0 || !TryParseHex(line[..i], out start))
            return false;

        i = SkipSpaces(line, i);
        int j = IndexOfChar(line, ' ', i);
        var sizeText = j < 0 ? line[i..] : line[i..j];
        if (!TryParseHex(sizeText, out var size) || size == 0)
            return false;

        var name = j < 0 ? ReadOnlySpan<char>.Empty : line[(j + 1)..].Trim();
        if (name.Length == 0)
            return false;

        ulong last = start + size;
        if (last <= start)
            return false;

        end = last;
        symbol = name.ToString();
        return true;
    }

    /// <summary>Parses <c>[Assembly] Ns.Type::Method(sig)</c>, tolerating the return-type prefix
    /// <c>GetFullMethodInfo</c> renders (<c>void [pmtest] Program::Main(string[])</c>) and the
    /// <c>[Tier]</c> suffix written when PerfMapShowOptimizationTiers is enabled
    /// (<c>...[OptimizedTier1OSR]</c>).</summary>
    private static bool TryParseManaged(
        string symbol,
        out string module,
        out string className,
        out string methodName,
        out string? methodDesc)
    {
        module = string.Empty;
        className = string.Empty;
        methodName = string.Empty;
        methodDesc = null;

        var text = StripTierSuffix(symbol.AsSpan().Trim());
        int sep = text.LastIndexOf("::");
        if (sep <= 0 || sep + 2 >= text.Length)
            return false;

        var head = text[..sep];
        var tail = text[(sep + 2)..];

        // the assembly tag is the last bracket group in the declaring-type part that stands alone as a
        // token: preceded by whitespace (or the start of the symbol) and followed by the type name.
        // Generic arguments of the type attach to their name (`List`1[System.Int32]`) and never qualify.
        int search = head.Length - 1;
        int open = -1, close = -1;
        while (search >= 0)
        {
            int bracket = -1;
            for (int i = search; i >= 0; i--)
            {
                if (head[i] == '[')
                {
                    bracket = i;
                    break;
                }
            }

            if (bracket < 0)
                break;

            if (bracket == 0 || head[bracket - 1] == ' ')
            {
                int end = IndexOfChar(head, ']', bracket + 1);
                if (end > bracket + 1 && end + 1 < head.Length)
                {
                    open = bracket;
                    close = end;
                    break;
                }
            }

            search = bracket - 1;
        }

        if (open < 0)
            return false;

        module = head[(open + 1)..close].ToString();
        className = head[(close + 1)..].Trim().ToString();
        if (className.Length == 0)
            return false;

        int paren = tail.IndexOf('(');
        if (paren < 0)
        {
            methodName = tail.Trim().ToString();
        }
        else
        {
            methodName = tail[..paren].Trim().ToString();
            methodDesc = tail[paren..].TrimEnd().ToString();
        }

        return methodName.Length > 0;
    }

    /// <summary>Drops a trailing rejit/optimization marker such as <c>[OptimizedTier1OSR]</c>,
    /// <c>[QuickJitted]</c> or <c>[PreJit-cold]</c>.</summary>
    private static ReadOnlySpan<char> StripTierSuffix(ReadOnlySpan<char> text)
    {
        if (text.Length < 3 || text[^1] != ']')
            return text;

        int open = -1;
        for (int i = text.Length - 2; i >= 0; i--)
        {
            if (text[i] == ']')
                return text;
            if (text[i] == '[')
            {
                open = i;
                break;
            }
        }

        if (open < 0)
            return text;

        var content = text[(open + 1)..^1];
        if (content.Length == 0)
            return text;

        foreach (var c in content)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c != '-')
                return text;
        }

        return text[..open].TrimEnd();
    }

    private static int SkipSpaces(ReadOnlySpan<char> line, int i)
    {
        while (i < line.Length && line[i] == ' ')
            i++;
        return i;
    }

    private static int IndexOfChar(ReadOnlySpan<char> line, char value, int start)
    {
        for (int i = start; i < line.Length; i++)
        {
            if (line[i] == value)
                return i;
        }

        return -1;
    }

    private static bool TryParseHex(ReadOnlySpan<char> text, out ulong value)
    {
        if (text.StartsWith("0x") || text.StartsWith("0X"))
            text = text[2..];
        return ulong.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
    }

    private sealed class Table(ulong[] starts, ulong[] ends, string[] symbols)
    {
        public static readonly Table Empty = new([], [], []);

        public readonly ulong[] Starts = starts;
        public readonly ulong[] Ends = ends;
        public readonly string[] Symbols = symbols;
    }
}
