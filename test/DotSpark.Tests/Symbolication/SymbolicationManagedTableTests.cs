using DotSpark.Symbolication;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DotSpark.Tests.Symbolication;

[TestClass]
public sealed class SymbolicationManagedTableTests
{
    [TestMethod]
    public void ResolvesAddedMethods()
    {
        var table = new ManagedMethodTable();
        table.Add(0x2000, 0x2100, "App.dll", "App.Worker", "Run", "()", 42);
        table.Add(0x1000, 0x1100, "App.dll", "App.Program", "Main", "(string[])", 7);
        table.Add(0x3000, 0x3080, "Lib.dll", "Lib.Helper", "Twice", "(int)", -1);

        Assert.AreEqual(3, table.Count);
        Assert.AreEqual("managed:rundown", table.Name);

        Assert.IsTrue(table.TryResolve(new SymbolQuery((nuint)0x1000, 0, null, 1), out var main));
        Assert.AreEqual("App.dll", main.Module);
        Assert.AreEqual("App.Program", main.ClassName);
        Assert.AreEqual("Main", main.MethodName);
        Assert.AreEqual("(string[])", main.MethodDesc);
        Assert.AreEqual(7, main.LineNumber);
        Assert.AreEqual(SymbolKind.Managed, main.Kind);
        Assert.AreEqual("managed:rundown", main.Resolver);
    }

    [TestMethod]
    public void ResolvesBinarySearchBoundaries()
    {
        var table = new ManagedMethodTable();
        table.Add(0x2000, 0x2010, "m", "C", "Second", null, -1);
        table.Add(0x1000, 0x1010, "m", "C", "First", null, -1);

        Assert.IsTrue(table.TryResolve(new SymbolQuery((nuint)0x1000, 0, null, 1), out var first));
        Assert.AreEqual("First", first.MethodName);
        Assert.IsTrue(table.TryResolve(new SymbolQuery((nuint)0x100F, 0, null, 1), out var last));
        Assert.AreEqual("First", last.MethodName);
        Assert.IsTrue(table.TryResolve(new SymbolQuery((nuint)0x2000, 0, null, 1), out var second));
        Assert.AreEqual("Second", second.MethodName);

        Assert.IsFalse(table.TryResolve(new SymbolQuery((nuint)0x0FFF, 0, null, 1), out _));
        Assert.IsFalse(table.TryResolve(new SymbolQuery((nuint)0x1010, 0, null, 1), out _));
        Assert.IsFalse(table.TryResolve(new SymbolQuery((nuint)0x1FFF, 0, null, 1), out _));
        Assert.IsFalse(table.TryResolve(new SymbolQuery((nuint)0x2010, 0, null, 1), out _));
    }

    [TestMethod]
    public void EmptyTableResolvesNothing()
    {
        var table = new ManagedMethodTable();
        Assert.AreEqual(0, table.Count);
        Assert.IsFalse(table.TryResolve(new SymbolQuery(0x1234, 0, null, 1), out _));
    }

    [TestMethod]
    public void IgnoresInvalidRanges()
    {
        var table = new ManagedMethodTable();
        table.Add(0x1000, 0x1000, "m", "C", "Empty", null, -1);
        table.Add(0x2000, 0x1000, "m", "C", "Reversed", null, -1);

        Assert.AreEqual(0, table.Count);
        Assert.IsFalse(table.TryResolve(new SymbolQuery((nuint)0x1000, 0, null, 1), out _));
    }

    [TestMethod]
    public void ConcurrentAddsAndReadsStayConsistent()
    {
        var table = new ManagedMethodTable();
        const int count = 256;

        var writer = Task.Run(() =>
        {
            for (int i = 0; i < count; i++)
                table.Add((ulong)(0x10000 + i * 0x100), (ulong)(0x10000 + i * 0x100 + 0x80), "m", "C", $"M{i}", null, i);
        });
        var reader = Task.Run(() =>
        {
            for (int i = 0; i < 10_000; i++)
                table.TryResolve(new SymbolQuery((nuint)0x10000, 0, null, 1), out _);
        });

        Task.WaitAll(writer, reader);
        Assert.AreEqual(count, table.Count);
        Assert.IsTrue(table.TryResolve(new SymbolQuery((nuint)(0x10000 + (count - 1) * 0x100), 0, null, 1), out var last));
        Assert.AreEqual($"M{count - 1}", last.MethodName);
    }
}
