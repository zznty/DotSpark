using DotSpark.Symbolication;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DotSpark.Tests.Symbolication;

[TestClass]
public sealed class SymbolicationChainTests
{
    private sealed class StubResolver(string name, bool handles) : ISymbolResolver
    {
        public int Calls { get; private set; }

        public string Name => name;

        public bool TryResolve(in SymbolQuery query, out SymbolResult result)
        {
            Calls++;
            result = new SymbolResult(name, "Type", $"{name}.Method", "()", 1, SymbolKind.Managed, name);
            return handles;
        }
    }

    private sealed class ThrowingResolver : ISymbolResolver
    {
        public string Name => "throwing";

        public bool TryResolve(in SymbolQuery query, out SymbolResult result) =>
            throw new InvalidOperationException("resolver exploded");
    }

    private sealed class DefaultResultResolver : ISymbolResolver
    {
        public string Name => "default";

        public bool TryResolve(in SymbolQuery query, out SymbolResult result)
        {
            result = default;
            return true;
        }
    }

    private static SymbolQuery Garbage => new(0, ulong.MaxValue, "not\0a/path", -1);

    [TestMethod]
    public void EmptyChainFallsBackToUnknown()
    {
        var chain = new SymbolResolverChain([]);

        Assert.AreEqual(0, chain.Resolvers.Count);
        var result = chain.Resolve(Garbage);
        Assert.AreEqual(SymbolKind.Unknown, result.Kind);
        Assert.AreEqual("unknown", result.Resolver);
        Assert.IsNotNull(result.MethodName);
        Assert.AreEqual("0x0000000000000000", result.MethodName);
    }

    [TestMethod]
    public void FirstHandledResolverWins()
    {
        var first = new StubResolver("first", false);
        var second = new StubResolver("second", true);
        var third = new StubResolver("third", true);
        var chain = new SymbolResolverChain([first, second, third]);

        var result = chain.Resolve(Garbage);
        Assert.AreEqual("second", result.Resolver);
        Assert.AreEqual(1, first.Calls);
        Assert.AreEqual(1, second.Calls);
        Assert.AreEqual(0, third.Calls);
    }

    [TestMethod]
    public void AddAppendsAndPreservesOrder()
    {
        var first = new StubResolver("first", true);
        var second = new StubResolver("second", true);
        var chain = new SymbolResolverChain([first]);

        Assert.AreEqual(1, chain.Resolvers.Count);
        chain.Add(second);

        Assert.AreEqual(2, chain.Resolvers.Count);
        Assert.AreSame(first, chain.Resolvers[0]);
        Assert.AreSame(second, chain.Resolvers[1]);
        Assert.AreEqual("first", chain.Resolve(Garbage).Resolver);
    }

    [TestMethod]
    public void FallsThroughFalseAndThrowingResolvers()
    {
        var chain = new SymbolResolverChain(
            [new StubResolver("miss", false), new ThrowingResolver(), new StubResolver("hit", true)]);

        var result = chain.Resolve(Garbage);
        Assert.AreEqual("hit", result.Resolver);
    }

    [TestMethod]
    public void IgnoresResolversThatReportDefaultStruct()
    {
        var chain = new SymbolResolverChain([new DefaultResultResolver(), new StubResolver("hit", true)]);

        var result = chain.Resolve(Garbage);
        Assert.AreEqual("hit", result.Resolver);
        Assert.IsNotNull(result.MethodName);
    }

    [TestMethod]
    public void ResolveNeverThrowsOrReturnsDefault()
    {
        var resolvers = new ISymbolResolver[] { new ThrowingResolver(), new DefaultResultResolver() };
        var queries = new[]
        {
            new SymbolQuery(0, 0, null, 0),
            new SymbolQuery(nuint.MaxValue, ulong.MaxValue, string.Empty, int.MinValue),
            new SymbolQuery(0xDEADBEEF, 0x1000, "/does/not/exist.so", int.MaxValue),
        };

        foreach (var resolver in resolvers)
        {
            var chain = new SymbolResolverChain([resolver]);
            foreach (var query in queries)
            {
                var result = chain.Resolve(in query);
                Assert.IsFalse(result.Equals(default(SymbolResult)));
                Assert.IsNotNull(result.MethodName);
                Assert.AreEqual(SymbolKind.Unknown, result.Kind);
            }
        }
    }

    [TestMethod]
    public void NullResolversAreIgnored()
    {
        var chain = new SymbolResolverChain([null!, new StubResolver("hit", true)]);

        Assert.AreEqual(1, chain.Resolvers.Count);
        Assert.AreEqual("hit", chain.Resolve(Garbage).Resolver);
    }

    [TestMethod]
    public void UnknownSymbolResolverAlwaysSucceeds()
    {
        var resolver = new UnknownSymbolResolver();
        Assert.AreEqual("unknown", resolver.Name);

        Assert.IsTrue(resolver.TryResolve(new SymbolQuery(0xABC, 0, null, 1), out var result));
        Assert.AreEqual("0x0000000000000ABC", result.MethodName);
        Assert.AreEqual(SymbolKind.Unknown, result.Kind);
        Assert.AreEqual("unknown", result.Resolver);
    }
}
