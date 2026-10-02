using System.Globalization;

namespace DotSpark.Symbolication;

/// <summary>One file-backed module's mapped extent. <paramref name="Base"/> is the lowest mapped
/// address of the module (the load-bias anchor), <paramref name="End"/> the end of its highest kept
/// mapping.</summary>
public readonly record struct ModuleRange(ulong Base, ulong End, string Path);

/// <summary>Snapshot of a process' file-backed module mappings from <c>/proc/{pid}/maps</c>. Readers
/// are lock-free; <see cref="Refresh"/> publishes a new merged array.</summary>
public sealed class NativeModuleMap
{
    private readonly int _pid;
    private ModuleRange[] _ranges = [];

    private NativeModuleMap(int pid) => _pid = pid;

    public static NativeModuleMap FromProcMaps(int pid)
    {
        var map = new NativeModuleMap(pid);
        map.Refresh();
        return map;
    }

    public int Count => Volatile.Read(ref _ranges).Length;

    public void Refresh()
    {
        if (_pid <= 0)
            return;

        ModuleRange[] ranges;
        try
        {
            ranges = Parse(File.ReadLines($"/proc/{_pid}/maps"));
        }
        catch
        {
            return;
        }

        Volatile.Write(ref _ranges, ranges);
    }

    public bool TryFindModule(ulong ip, out ModuleRange module)
    {
        var ranges = Volatile.Read(ref _ranges);
        int lo = 0, hi = ranges.Length - 1;
        while (lo <= hi)
        {
            int mid = (int)(((uint)lo + (uint)hi) >> 1);
            ref readonly var range = ref ranges[mid];
            if (ip < range.Base)
                hi = mid - 1;
            else if (ip >= range.End)
                lo = mid + 1;
            else
            {
                module = range;
                return true;
            }
        }

        module = default;
        return false;
    }

    private static ModuleRange[] Parse(IEnumerable<string> lines)
    {
        var entries = new List<ModuleRange>(256);
        foreach (var line in lines)
        {
            if (TryParseLine(line, out var start, out var end, out var path))
                entries.Add(new ModuleRange(start, end, path));
        }

        if (entries.Count == 0)
            return [];

        entries.Sort(static (a, b) => a.Base.CompareTo(b.Base));

        var merged = new List<ModuleRange>(entries.Count);
        foreach (var entry in entries)
        {
            if (merged.Count > 0)
            {
                var last = merged[^1];
                if (entry.Base <= last.End && string.Equals(entry.Path, last.Path, StringComparison.Ordinal))
                {
                    if (entry.End > last.End)
                        merged[^1] = last with { End = entry.End };
                    continue;
                }
            }

            merged.Add(entry);
        }

        return merged.ToArray();
    }

    private static bool TryParseLine(ReadOnlySpan<char> line, out ulong start, out ulong end, out string path)
    {
        start = 0;
        end = 0;
        path = string.Empty;

        int dash = line.IndexOf('-');
        if (dash <= 0 || !TryParseHex(line[..dash], out start))
            return false;

        int i = IndexOfChar(line, ' ', dash + 1);
        if (i < 0 || !TryParseHex(line[(dash + 1)..i], out end) || end <= start)
            return false;

        i = SkipSpaces(line, i);
        if (i + 4 > line.Length)
            return false;

        // only private read-only or executable file mappings are candidates; everything else is
        // anonymous, shared, or writable data we cannot symbolicate
        var perms = line.Slice(i, 4);
        if (perms[3] != 'p' || (perms[2] != 'x' && !(perms[0] == 'r' && perms[1] == '-' && perms[2] == '-')))
            return false;

        // perms, offset, dev, inode
        i = SkipToken(line, i);
        i = SkipToken(line, i);
        i = SkipToken(line, i);
        i = SkipToken(line, i);

        i = SkipSpaces(line, i);
        if (i < 0)
            return false;

        var name = line[i..].TrimEnd();
        if (name.Length == 0 || name[0] != '/')
            return false;

        path = name.ToString();
        return true;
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

    private static int SkipToken(ReadOnlySpan<char> line, int i)
    {
        i = SkipSpaces(line, i);
        while (i < line.Length && line[i] != ' ')
            i++;
        return i;
    }

    private static bool TryParseHex(ReadOnlySpan<char> text, out ulong value)
    {
        if (text.StartsWith("0x") || text.StartsWith("0X"))
            text = text[2..];
        return ulong.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
    }
}
