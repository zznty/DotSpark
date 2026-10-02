using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using DotSpark.Symbolication;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DotSpark.Tests.Symbolication;

[TestClass]
public sealed class SymbolicationElfTests
{
    private string _dir = null!;

    [TestInitialize]
    public void Setup() => _dir = Directory.CreateTempSubdirectory("dotspark-elf-").FullName;

    [TestCleanup]
    public void Cleanup()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch
        {
            // best effort
        }
    }

    [TestMethod]
    public void ResolvesLiveLibcSymbolThroughModuleMap()
    {
        if (!TryFindLibc(out var malloc, out var module))
        {
            Assert.Inconclusive("requires Linux with a mapped libc exporting malloc");
            return;
        }

        var map = NativeModuleMap.FromProcMaps(Environment.ProcessId);
        var resolver = new ElfSymbolResolver(map);
        Assert.AreEqual(0, resolver.CachedFiles);

        Assert.IsTrue(
            resolver.TryResolve(new SymbolQuery((nuint)malloc, 0, null, Environment.ProcessId), out var result),
            "malloc address should resolve against libc");

        Assert.AreEqual(SymbolKind.Native, result.Kind);
        Assert.IsTrue(result.Module.Contains("libc", StringComparison.OrdinalIgnoreCase), result.Module);
        Assert.IsTrue(result.MethodName.Contains("malloc", StringComparison.OrdinalIgnoreCase), result.MethodName);
        Assert.IsNull(result.MethodDesc);
        Assert.AreEqual(-1, result.LineNumber);
        Assert.IsTrue(resolver.CachedFiles >= 1);

        var cached = resolver.CachedFiles;
        Assert.IsTrue(resolver.TryResolve(new SymbolQuery((nuint)malloc, 0, null, Environment.ProcessId), out _));
        Assert.AreEqual(cached, resolver.CachedFiles);
        Assert.IsTrue(module.Base <= malloc && malloc < module.End);
    }

    [TestMethod]
    public void ResolvesWithExplicitModulePathAndBase()
    {
        if (!TryFindLibc(out var malloc, out var module))
        {
            Assert.Inconclusive("requires Linux with a mapped libc exporting malloc");
            return;
        }

        // empty module map: the query itself carries the module identity
        var resolver = new ElfSymbolResolver(NativeModuleMap.FromProcMaps(int.MaxValue));

        Assert.IsTrue(
            resolver.TryResolve(new SymbolQuery((nuint)malloc, module.Base, module.Path, 1), out var result),
            "explicit module path/base should resolve");
        Assert.AreEqual(SymbolKind.Native, result.Kind);
        Assert.IsTrue(result.MethodName.Contains("malloc", StringComparison.OrdinalIgnoreCase), result.MethodName);
    }

    [TestMethod]
    public void AddressesOutsideModuleBaseDoNotResolve()
    {
        if (!TryFindLibc(out _, out var module))
        {
            Assert.Inconclusive("requires Linux with a mapped libc exporting malloc");
            return;
        }

        var resolver = new ElfSymbolResolver(NativeModuleMap.FromProcMaps(int.MaxValue));

        Assert.IsFalse(
            resolver.TryResolve(new SymbolQuery((nuint)(module.Base - 1), module.Base, module.Path, 1), out _));
        Assert.IsFalse(
            resolver.TryResolve(new SymbolQuery((nuint)(module.Base - 0x100000), module.Base, module.Path, 1), out _));
    }

    [TestMethod]
    public void MissingAndUnparseableModulesReturnFalse()
    {
        var map = NativeModuleMap.FromProcMaps(int.MaxValue);
        var resolver = new ElfSymbolResolver(map);
        var text = Path.Combine(_dir, "not-an-elf.so");
        File.WriteAllText(text, "definitely not an elf file");

        Assert.IsFalse(resolver.TryResolve(new SymbolQuery(0x1000, 0x1000, Path.Combine(_dir, "absent.so"), 1), out _));
        Assert.IsFalse(resolver.TryResolve(new SymbolQuery(0x1000, 0x1000, text, 1), out _));
        Assert.IsFalse(resolver.TryResolve(new SymbolQuery(0x1000, 0, null, 1), out _));
        Assert.IsFalse(resolver.TryResolve(new SymbolQuery(0x1000, 0, text, 1), out _));
    }

    [TestMethod]
    public void TruncatedAndWrongClassElvesReturnFalse()
    {
        var map = NativeModuleMap.FromProcMaps(int.MaxValue);
        var resolver = new ElfSymbolResolver(map);

        var truncated = Path.Combine(_dir, "truncated.so");
        var header = new byte[] { 0x7f, (byte)'E', (byte)'L', (byte)'F', 2, 1, 1, 0 };
        File.WriteAllBytes(truncated, header);

        var elf32 = Path.Combine(_dir, "elf32.so");
        var elf32Bytes = new byte[64];
        elf32Bytes[0] = 0x7f;
        elf32Bytes[1] = (byte)'E';
        elf32Bytes[2] = (byte)'L';
        elf32Bytes[3] = (byte)'F';
        elf32Bytes[4] = 1;
        elf32Bytes[5] = 1;
        File.WriteAllBytes(elf32, elf32Bytes);

        Assert.IsFalse(resolver.TryResolve(new SymbolQuery(0x1000, 0x1000, truncated, 1), out _));
        Assert.IsFalse(resolver.TryResolve(new SymbolQuery(0x1000, 0x1000, elf32, 1), out _));
    }

    [TestMethod]
    public void ResolvesHandBuiltExecutableElf()
    {
        var path = Path.Combine(_dir, "fixture-exec.elf");
        File.WriteAllBytes(path, BuildExecutableElf());
        var resolver = new ElfSymbolResolver(NativeModuleMap.FromProcMaps(int.MaxValue));

        // 0x400000 is the first PT_LOAD (R), 0x401000 the executable PT_LOAD: anchoring Base to the
        // lowest non-writable load gives back the linked vaddr unchanged for ET_EXEC.
        Assert.AreEqual("alpha", ResolveName(resolver, path, 0x401000));
        Assert.AreEqual("alpha", ResolveName(resolver, path, 0x4010FF));
        Assert.AreEqual("beta", ResolveName(resolver, path, 0x401100));
        Assert.AreEqual("beta", ResolveName(resolver, path, 0x4011FF));
        Assert.AreEqual("gamma", ResolveName(resolver, path, 0x401200));
        Assert.AreEqual("gamma", ResolveName(resolver, path, 0x401600));   // gap between symbols
        Assert.AreEqual("gamma", ResolveName(resolver, path, 0x401FFF));   // end-1 of the text segment
        Assert.AreEqual("gamma", ResolveName(resolver, path, 0x401500));   // IFUNC symbol is ignored
        Assert.AreEqual("delta", ResolveName(resolver, path, 0x402000));   // OBJECT symbols are kept

        Assert.IsFalse(resolver.TryResolve(new SymbolQuery(0x400FFF, 0x400000, path, 1), out _));
        Assert.IsFalse(resolver.TryResolve(new SymbolQuery(0x400000, 0x400000, path, 1), out _));
        Assert.IsFalse(resolver.TryResolve(new SymbolQuery(0x402000, 0x400000, Path.Combine(_dir, "absent.elf"), 1), out _));
        Assert.IsTrue(resolver.CachedFiles >= 1);
    }

    [TestMethod]
    public void ResolvedFixtureCarriesModuleAndKind()
    {
        var path = Path.Combine(_dir, "fixture-kind.elf");
        File.WriteAllBytes(path, BuildExecutableElf());
        var resolver = new ElfSymbolResolver(NativeModuleMap.FromProcMaps(int.MaxValue));

        Assert.IsTrue(resolver.TryResolve(new SymbolQuery(0x4010FF, 0x400000, path, 1), out var result));
        Assert.AreEqual("fixture-kind.elf", result.Module);
        Assert.AreEqual(string.Empty, result.ClassName);
        Assert.AreEqual("alpha", result.MethodName);
        Assert.IsNull(result.MethodDesc);
        Assert.AreEqual(-1, result.LineNumber);
        Assert.AreEqual(SymbolKind.Native, result.Kind);
        Assert.AreEqual("elf", result.Resolver);
    }

    private static string ResolveName(ElfSymbolResolver resolver, string path, ulong ip)
    {
        Assert.IsTrue(resolver.TryResolve(new SymbolQuery((nuint)ip, 0x400000, path, 1), out var result),
            $"0x{ip:X} should resolve");
        return result.MethodName;
    }

    /// <summary>ELF64 ET_EXEC with an R load at 0x400000 and an RX load at 0x401000, plus one
    /// SHT_SYMTAB and its string table.</summary>
    private static byte[] BuildExecutableElf()
    {
        const int ehSize = 64;
        const int phSize = 56;
        const int shSize = 64;
        const int shCount = 3;
        const ulong roVaddr = 0x400000;
        const ulong textVaddr = 0x401000;

        string[] names = ["", "alpha", "beta", "gamma", "delta", "zero", "ifunc"];
        var strtab = new List<byte>();
        var nameOffsets = new int[names.Length];
        for (int i = 0; i < names.Length; i++)
        {
            nameOffsets[i] = strtab.Count;
            strtab.AddRange(Encoding.ASCII.GetBytes(names[i]));
            strtab.Add(0);
        }

        const int symCount = 7;
        int symtabOffset = ehSize + phSize * 2 + shSize * shCount;
        int strtabOffset = symtabOffset + symCount * 24;
        var file = new byte[strtabOffset + strtab.Count];

        file[0] = 0x7f;
        file[1] = (byte)'E';
        file[2] = (byte)'L';
        file[3] = (byte)'F';
        file[4] = 2;
        file[5] = 1;
        file[6] = 1;
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(0x10), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(0x12), 0x3E);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(0x14), 1);
        BinaryPrimitives.WriteUInt64LittleEndian(file.AsSpan(0x18), textVaddr);
        BinaryPrimitives.WriteUInt64LittleEndian(file.AsSpan(0x20), ehSize);
        BinaryPrimitives.WriteUInt64LittleEndian(file.AsSpan(0x28), ehSize + phSize * 2);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(0x34), ehSize);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(0x36), phSize);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(0x38), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(0x3a), shSize);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(0x3c), shCount);

        WriteProgramHeader(file.AsSpan(ehSize), flags: 4, offset: 0, vaddr: roVaddr);
        WriteProgramHeader(file.AsSpan(ehSize + phSize), flags: 5, offset: 0x1000, vaddr: textVaddr);

        int shdr = ehSize + phSize * 2;
        WriteSectionHeader(file.AsSpan(shdr + shSize), type: 3, offset: (ulong)strtabOffset, size: (ulong)strtab.Count, link: 0, entsize: 0);
        WriteSectionHeader(file.AsSpan(shdr + shSize * 2), type: 2, offset: (ulong)symtabOffset, size: symCount * 24, link: 1, entsize: 24);

        WriteSymbol(file.AsSpan(symtabOffset), name: nameOffsets[1], info: 0x12, value: textVaddr, size: 0x100);
        WriteSymbol(file.AsSpan(symtabOffset + 24), nameOffsets[2], 0x12, textVaddr + 0x100, 0x100);
        WriteSymbol(file.AsSpan(symtabOffset + 48), nameOffsets[3], 0x10, textVaddr + 0x200, 0x100);
        WriteSymbol(file.AsSpan(symtabOffset + 72), nameOffsets[4], 0x11, 0x402000, 0x40);
        WriteSymbol(file.AsSpan(symtabOffset + 96), nameOffsets[5], 0x12, 0, 0);
        WriteSymbol(file.AsSpan(symtabOffset + 120), nameOffsets[6], 0x1A, textVaddr + 0x500, 0x80);

        strtab.CopyTo(file.AsSpan(strtabOffset));
        return file;
    }

    private static void WriteProgramHeader(Span<byte> target, uint flags, ulong offset, ulong vaddr)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(target, 1);
        BinaryPrimitives.WriteUInt32LittleEndian(target[4..], flags);
        BinaryPrimitives.WriteUInt64LittleEndian(target[8..], offset);
        BinaryPrimitives.WriteUInt64LittleEndian(target[16..], vaddr);
        BinaryPrimitives.WriteUInt64LittleEndian(target[24..], vaddr);
        BinaryPrimitives.WriteUInt64LittleEndian(target[32..], 0x1000);
        BinaryPrimitives.WriteUInt64LittleEndian(target[40..], 0x1000);
        BinaryPrimitives.WriteUInt64LittleEndian(target[48..], 0x1000);
    }

    private static void WriteSectionHeader(Span<byte> target, uint type, ulong offset, ulong size, uint link, ulong entsize)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(target[4..], type);
        BinaryPrimitives.WriteUInt64LittleEndian(target[8..], type == 3 ? 0UL : 2UL);
        BinaryPrimitives.WriteUInt64LittleEndian(target[24..], offset);
        BinaryPrimitives.WriteUInt64LittleEndian(target[32..], size);
        BinaryPrimitives.WriteUInt32LittleEndian(target[40..], link);
        BinaryPrimitives.WriteUInt64LittleEndian(target[56..], entsize);
    }

    private static void WriteSymbol(Span<byte> target, int name, byte info, ulong value, ulong size)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(target, (uint)name);
        target[4] = info;
        BinaryPrimitives.WriteUInt64LittleEndian(target[8..], value);
        BinaryPrimitives.WriteUInt64LittleEndian(target[16..], size);
    }

    private static bool TryFindLibc(out ulong malloc, out ModuleRange module)
    {
        malloc = 0;
        module = default;
        if (!OperatingSystem.IsLinux())
            return false;

        try
        {
            var libc = NativeLibrary.Load("libc.so.6");
            if (!NativeLibrary.TryGetExport(libc, "malloc", out var export))
                return false;

            malloc = (ulong)export;
            if (malloc == 0)
                return false;
        }
        catch
        {
            return false;
        }

        var map = NativeModuleMap.FromProcMaps(Environment.ProcessId);
        return map.TryFindModule(malloc, out module);
    }
}
