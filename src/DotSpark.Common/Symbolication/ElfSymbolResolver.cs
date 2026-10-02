using System.Buffers.Binary;
using System.Text;

namespace DotSpark.Symbolication;

/// <summary>Resolves native addresses with an ELF module's <c>.dynsym</c>/<c>.symtab</c>. Symbol tables
/// are cached per file path on first use; <see cref="TryResolve"/> never blocks or throws.</summary>
public sealed class ElfSymbolResolver : ISymbolResolver
{
    // a hit further below the sampled address than this is treated as a gap, not a symbol
    private const ulong MaxForwardDistance = 0x1000000;

    private readonly NativeModuleMap _modules;
    private Dictionary<string, ElfTable> _cache = new(StringComparer.Ordinal);

    public ElfSymbolResolver(NativeModuleMap modules)
    {
        ArgumentNullException.ThrowIfNull(modules);
        _modules = modules;
    }

    public string Name => "elf";

    public int CachedFiles => Volatile.Read(ref _cache).Count;

    public bool TryResolve(in SymbolQuery query, out SymbolResult result)
    {
        result = default;

        string? path = query.ModulePath;
        ulong baseAddress = query.ModuleBase;
        if (baseAddress == 0 && _modules.TryFindModule(query.Ip, out var module))
        {
            baseAddress = module.Base;
            path ??= module.Path;
        }

        if (string.IsNullOrEmpty(path) || baseAddress == 0)
            return false;

        if (!TryGetTable(path, out var table))
            return false;

        ulong ip = query.Ip;
        if (ip < baseAddress)
            return false;

        // Symbol addresses are link-time virtual addresses. Recover the load bias by anchoring the
        // module's lowest mapped address -- what /proc maps and .NET module rundown report -- to the
        // lowest non-writable PT_LOAD vaddr (vaddrs are page-aligned with their mappings, so
        // Base == bias + that vaddr); a module whose only loads are writable falls back to the
        // executable PT_LOAD's vaddr. Guessing a second anchor for a caller that passed the text
        // mapping's own start instead would silently return neighbouring symbols, so we do not.
        ulong vaddr = (ip - baseAddress) + table.LoadVaddr;
        if (!TryResolveInTable(table, vaddr, out var name))
            return false;

        result = Create(table, name);
        return true;
    }

    private SymbolResult Create(ElfTable table, string name) =>
        new(table.FileName, string.Empty, name, null, -1, SymbolKind.Native, Name);

    private static bool TryResolveInTable(ElfTable table, ulong vaddr, out string name)
    {
        name = string.Empty;

        var symbols = table.Symbols;
        if (symbols.Length == 0)
            return false;

        int lo = 0, hi = symbols.Length - 1, found = -1;
        while (lo <= hi)
        {
            int mid = (int)(((uint)lo + (uint)hi) >> 1);
            if (symbols[mid].Address <= vaddr)
            {
                found = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        if (found < 0 || vaddr - symbols[found].Address > MaxForwardDistance)
            return false;

        name = symbols[found].Name;
        return true;
    }

    private bool TryGetTable(string path, out ElfTable table)
    {
        var cache = Volatile.Read(ref _cache);
        if (cache.TryGetValue(path, out var cached))
        {
            table = cached;
            return table.Symbols.Length != 0;
        }

        table = Parse(path) ?? ElfTable.Empty;

        var next = new Dictionary<string, ElfTable>(cache, StringComparer.Ordinal) { [path] = table };
        Volatile.Write(ref _cache, next);

        return table.Symbols.Length != 0;
    }

    private static ElfTable? Parse(string path)
    {
        byte[] data;
        try
        {
            data = File.ReadAllBytes(path);
        }
        catch
        {
            return null;
        }

        var span = data.AsSpan();
        if (span.Length < 64)
            return null;
        if (span[0] != 0x7f || span[1] != (byte)'E' || span[2] != (byte)'L' || span[3] != (byte)'F')
            return null;
        // Elf64 only, little-endian only
        if (span[4] != 2 || span[5] != 1)
            return null;

        ulong phoff = BinaryPrimitives.ReadUInt64LittleEndian(span[32..40]);
        ushort phentsize = BinaryPrimitives.ReadUInt16LittleEndian(span[54..56]);
        ushort phnum = BinaryPrimitives.ReadUInt16LittleEndian(span[56..58]);
        ulong shoff = BinaryPrimitives.ReadUInt64LittleEndian(span[40..48]);
        ushort shentsize = BinaryPrimitives.ReadUInt16LittleEndian(span[58..60]);
        ushort shnum = BinaryPrimitives.ReadUInt16LittleEndian(span[60..62]);

        if (shoff == 0 || shentsize < 64 || shnum == 0)
            return null;
        if (!InRange(span.Length, phoff, (ulong)phentsize * phnum) ||
            !InRange(span.Length, shoff, (ulong)shentsize * shnum))
            return null;

        ulong loadVaddr = ulong.MaxValue;
        ulong execVaddr = 0;
        for (int i = 0; i < phnum; i++)
        {
            var phdr = span.Slice((int)(phoff + (ulong)i * phentsize), phentsize);
            if (BinaryPrimitives.ReadUInt32LittleEndian(phdr[..4]) != 1)
                continue;

            uint flags = BinaryPrimitives.ReadUInt32LittleEndian(phdr[4..8]);
            ulong vaddr = BinaryPrimitives.ReadUInt64LittleEndian(phdr[16..24]);

            if ((flags & 1) != 0 && execVaddr == 0)
                execVaddr = vaddr;
            if ((flags & 2) == 0 && vaddr < loadVaddr)
                loadVaddr = vaddr;
        }

        if (loadVaddr == ulong.MaxValue)
            loadVaddr = execVaddr;

        var symbols = ReadSymbols(span, shoff, shentsize, shnum, 2, out var symtabCount);
        if (symtabCount == 0)
            symbols = ReadSymbols(span, shoff, shentsize, shnum, 11, out _);
        if (symbols is null)
            return null;

        symbols.Sort(static (a, b) => a.Address.CompareTo(b.Address));
        return new ElfTable(
            symbols.ToArray(),
            loadVaddr,
            System.IO.Path.GetFileName(path));
    }

    /// <summary>Reads a symbol table section of <paramref name="sectionType"/> (2 = SHT_SYMTAB,
    /// 11 = SHT_DYNSYM), using <c>sh_link</c> to reach its string table.</summary>
    private static List<Symbol>? ReadSymbols(
        ReadOnlySpan<byte> data,
        ulong shoff,
        ushort shentsize,
        ushort shnum,
        uint sectionType,
        out int count)
    {
        count = 0;
        for (int i = 0; i < shnum; i++)
        {
            var shdr = data.Slice((int)(shoff + (ulong)i * shentsize), shentsize);
            if (BinaryPrimitives.ReadUInt32LittleEndian(shdr[4..8]) != sectionType)
                continue;

            uint link = BinaryPrimitives.ReadUInt32LittleEndian(shdr[40..44]);
            ulong offset = BinaryPrimitives.ReadUInt64LittleEndian(shdr[24..32]);
            ulong size = BinaryPrimitives.ReadUInt64LittleEndian(shdr[32..40]);
            if (link >= shnum || size == 0 || !InRange(data.Length, offset, size))
                return null;

            var strShdr = data.Slice((int)(shoff + (ulong)link * shentsize), shentsize);
            ulong strOffset = BinaryPrimitives.ReadUInt64LittleEndian(strShdr[24..32]);
            ulong strSize = BinaryPrimitives.ReadUInt64LittleEndian(strShdr[32..40]);
            if (!InRange(data.Length, strOffset, strSize))
                return null;

            var strtab = data.Slice((int)strOffset, (int)strSize);
            var table = data.Slice((int)offset, (int)size);
            var symbols = new List<Symbol>((int)(size / 24));

            for (int s = 0; s + 24 <= table.Length; s += 24)
            {
                var entry = table.Slice(s, 24);
                byte info = entry[4];
                uint type = (uint)(info & 0xf);
                if (type != 0 && type != 1 && type != 2)
                    continue;

                uint nameOffset = BinaryPrimitives.ReadUInt32LittleEndian(entry[..4]);
                ulong value = BinaryPrimitives.ReadUInt64LittleEndian(entry[8..16]);
                if (value == 0 || nameOffset >= (uint)strtab.Length)
                    continue;

                var name = ReadCString(strtab, (int)nameOffset);
                if (name.Length != 0)
                    symbols.Add(new Symbol(value, name));
            }

            count = symbols.Count;
            return symbols;
        }

        return null;
    }

    private static string ReadCString(ReadOnlySpan<byte> data, int offset)
    {
        int end = offset;
        while (end < data.Length && data[end] != 0)
            end++;
        return Encoding.UTF8.GetString(data[offset..end]);
    }

    private static bool InRange(int length, ulong offset, ulong size) =>
        offset <= (ulong)length && size <= (ulong)length - offset;

    private readonly record struct Symbol(ulong Address, string Name);

    private sealed class ElfTable(Symbol[] symbols, ulong loadVaddr, string fileName)
    {
        public static readonly ElfTable Empty = new([], 0, string.Empty);

        public readonly Symbol[] Symbols = symbols;
        public readonly ulong LoadVaddr = loadVaddr;
        public readonly string FileName = fileName;
    }
}
