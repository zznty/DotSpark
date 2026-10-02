using DotSpark.Symbolication;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DotSpark.Tests.Symbolication;

[TestClass]
public sealed class SymbolicationPerfMapTests
{
    private string _dir = null!;

    [TestInitialize]
    public void Setup() => _dir = Directory.CreateTempSubdirectory("dotspark-perfmap-").FullName;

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

    private string Write(string fileName, params string[] lines)
    {
        var path = Path.Combine(_dir, fileName);
        File.WriteAllLines(path, lines);
        return path;
    }

    [TestMethod]
    public void ParsesManagedSymbolShape()
    {
        var path = Write("perf.map", "7f0000000000 100 [System.Private.CoreLib] System.Object::.ctor()");
        var resolver = new PerfMapResolver(1, path);
        resolver.Refresh();

        Assert.AreEqual(1, resolver.Count);
        Assert.IsTrue(resolver.TryResolve(new SymbolQuery(unchecked((nuint)0x7F0000000000UL), 0, null, 1), out var result));
        Assert.AreEqual("System.Private.CoreLib", result.Module);
        Assert.AreEqual("System.Object", result.ClassName);
        Assert.AreEqual(".ctor", result.MethodName);
        Assert.AreEqual("()", result.MethodDesc);
        Assert.AreEqual(-1, result.LineNumber);
        Assert.AreEqual(SymbolKind.Jit, result.Kind);
        Assert.AreEqual("perfmap", result.Resolver);
    }

    [TestMethod]
    public void ParsesRealCoreClrLinesWithReturnTypeAndTierSuffix()
    {
        var path = Write(
            "perf.map",
            "0x7f5b57951860 11f void [pmtest] Program::<Main>$(string[])[QuickJitted]",
            "0x7f5b57951a80 5c int64 [pmtest] Program::<<Main>$>g__Hot|0_0(class [System.Runtime]System.Text.StringBuilder)[OptimizedTier1OSR]",
            "0x7f5b57951f00 439 !0 [System.Private.CoreLib] System.RuntimeType+IGenericCacheEntry`1[System.__Canon]::CreateAndCache(class System.RuntimeType)[QuickJitted]",
            "0x7f5b57952c30 23 !!0[] [System.Private.CoreLib] System.Array::Empty()[QuickJitted]");
        var resolver = new PerfMapResolver(1, path);
        resolver.Refresh();

        Assert.AreEqual(4, resolver.Count);
        Assert.IsTrue(resolver.TryResolve(new SymbolQuery(unchecked((nuint)0x7F5B57951860UL), 0, null, 1), out var main));
        Assert.AreEqual("pmtest", main.Module);
        Assert.AreEqual("Program", main.ClassName);
        Assert.AreEqual("<Main>$", main.MethodName);
        Assert.AreEqual("(string[])", main.MethodDesc);
        Assert.AreEqual(SymbolKind.Jit, main.Kind);

        Assert.IsTrue(resolver.TryResolve(new SymbolQuery(unchecked((nuint)0x7F5B57951A80UL), 0, null, 1), out var hot));
        Assert.AreEqual("Program", hot.ClassName);
        Assert.AreEqual("<<Main>$>g__Hot|0_0", hot.MethodName);
        Assert.AreEqual("(class [System.Runtime]System.Text.StringBuilder)", hot.MethodDesc);

        Assert.IsTrue(resolver.TryResolve(new SymbolQuery(unchecked((nuint)0x7F5B57951F00UL), 0, null, 1), out var generic));
        Assert.AreEqual("System.Private.CoreLib", generic.Module);
        Assert.AreEqual("System.RuntimeType+IGenericCacheEntry`1[System.__Canon]", generic.ClassName);
        Assert.AreEqual("CreateAndCache", generic.MethodName);
        Assert.AreEqual("(class System.RuntimeType)", generic.MethodDesc);

        Assert.IsTrue(resolver.TryResolve(new SymbolQuery(unchecked((nuint)0x7F5B57952C30UL), 0, null, 1), out var array));
        Assert.AreEqual("System.Array", array.ClassName);
        Assert.AreEqual("Empty", array.MethodName);
        Assert.AreEqual("()", array.MethodDesc);
    }

    [TestMethod]
    public void ParsesSpacedTierSuffixVariant()
    {
        var path = Write(
            "perf.map",
            "400000 20 [System.Private.CoreLib] System.Object::.ctor() [Tier1]",
            "400100 20 [System.Private.CoreLib] System.Object::.ctor()");
        var resolver = new PerfMapResolver(1, path);
        resolver.Refresh();

        Assert.IsTrue(resolver.TryResolve(new SymbolQuery((nuint)0x400000, 0, null, 1), out var suffixed));
        Assert.IsTrue(resolver.TryResolve(new SymbolQuery((nuint)0x400100, 0, null, 1), out var plain));
        Assert.AreEqual(plain.Module, suffixed.Module);
        Assert.AreEqual(plain.ClassName, suffixed.ClassName);
        Assert.AreEqual(plain.MethodName, suffixed.MethodName);
        Assert.AreEqual(plain.MethodDesc, suffixed.MethodDesc);
        Assert.AreEqual(SymbolKind.Jit, suffixed.Kind);
    }

    [TestMethod]
    public void NonManagedSymbolStaysRawAndNative()
    {
        var path = Write(
            "perf.map",
            "0x7f9d97510000 10000 stub ReportStubBlock<MethodCallThunk>",
            "0x7f9d96630000 110 stub InitThreadManagerPerfMapData<JIT_CopiedWriteBarriers>");
        var resolver = new PerfMapResolver(1, path);
        resolver.Refresh();

        Assert.IsTrue(resolver.TryResolve(new SymbolQuery(unchecked((nuint)0x7F9D97510000UL), 0, null, 1), out var stub));
        Assert.AreEqual("stub ReportStubBlock<MethodCallThunk>", stub.MethodName);
        Assert.AreEqual(string.Empty, stub.Module);
        Assert.AreEqual(string.Empty, stub.ClassName);
        Assert.IsNull(stub.MethodDesc);
        Assert.AreEqual(SymbolKind.Native, stub.Kind);
    }

    [TestMethod]
    public void ResolvesBinarySearchBoundaries()
    {
        var path = Write(
            "perf.map",
            "1000 100 first",
            "2000 10 second",
            "3000 10 third");
        var resolver = new PerfMapResolver(1, path);
        resolver.Refresh();

        Assert.AreEqual(3, resolver.Count);
        Assert.IsTrue(resolver.TryResolve(new SymbolQuery((nuint)0x1000, 0, null, 1), out var atStart));
        Assert.AreEqual("first", atStart.MethodName);
        Assert.IsTrue(resolver.TryResolve(new SymbolQuery((nuint)0x10FF, 0, null, 1), out var atLast));
        Assert.AreEqual("first", atLast.MethodName);
        Assert.IsTrue(resolver.TryResolve(new SymbolQuery((nuint)0x2005, 0, null, 1), out var middle));
        Assert.AreEqual("second", middle.MethodName);

        Assert.IsFalse(resolver.TryResolve(new SymbolQuery((nuint)0x0FFF, 0, null, 1), out _));
        Assert.IsFalse(resolver.TryResolve(new SymbolQuery((nuint)0x1100, 0, null, 1), out _));
        Assert.IsFalse(resolver.TryResolve(new SymbolQuery((nuint)0x2FFF, 0, null, 1), out _));
        Assert.IsFalse(resolver.TryResolve(new SymbolQuery((nuint)0x3010, 0, null, 1), out _));
    }

    [TestMethod]
    public void SortsUnsortedInputAndIgnoresGarbage()
    {
        var path = Write(
            "perf.map",
            "3000 10 third",
            "# comment",
            "not-a-line",
            "",
            "1000 100 first",
            "2000 0 zero-size",
            "2000 10 second");
        var resolver = new PerfMapResolver(1, path);
        resolver.Refresh();

        Assert.AreEqual(3, resolver.Count);
        Assert.IsTrue(resolver.TryResolve(new SymbolQuery((nuint)0x1000, 0, null, 1), out var first));
        Assert.AreEqual("first", first.MethodName);
        Assert.IsTrue(resolver.TryResolve(new SymbolQuery((nuint)0x200A, 0, null, 1), out var second));
        Assert.AreEqual("second", second.MethodName);
        Assert.IsTrue(resolver.TryResolve(new SymbolQuery((nuint)0x3009, 0, null, 1), out var third));
        Assert.AreEqual("third", third.MethodName);
    }

    [TestMethod]
    public void RefreshPicksUpAppendedSymbols()
    {
        var path = Write("perf.map", "1000 10 first");
        var resolver = new PerfMapResolver(1, path);
        resolver.Refresh();
        Assert.AreEqual(1, resolver.Count);

        File.AppendAllText(path, "2000 10 second\n");
        resolver.Refresh();

        Assert.AreEqual(2, resolver.Count);
        Assert.IsTrue(resolver.TryResolve(new SymbolQuery((nuint)0x2000, 0, null, 1), out var second));
        Assert.AreEqual("second", second.MethodName);
    }

    [TestMethod]
    public void MissingFileIsEmptyAndNeverThrows()
    {
        var resolver = new PerfMapResolver(1, Path.Combine(_dir, "absent.map"));
        resolver.Refresh();

        Assert.AreEqual(0, resolver.Count);
        Assert.IsFalse(resolver.TryResolve(new SymbolQuery(0, 0, null, 1), out _));
    }

    [TestMethod]
    public void DefaultPathIsPerfPidMap()
    {
        const int pid = 2147483647;
        var path = $"/tmp/perf-{pid}.map";
        File.WriteAllText(path, "1000 10 default-path\n");
        try
        {
            var resolver = new PerfMapResolver(pid);
            resolver.Refresh();

            Assert.AreEqual(1, resolver.Count);
            Assert.IsTrue(resolver.TryResolve(new SymbolQuery((nuint)0x1000, 0, null, pid), out var result));
            Assert.AreEqual("default-path", result.MethodName);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
