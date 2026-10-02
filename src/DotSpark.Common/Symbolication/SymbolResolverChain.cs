namespace DotSpark.Symbolication;

/// <summary>An ordered list of resolvers. The first one that produces a name wins; anything else —
/// including a resolver that throws — falls through to the next, and an exhausted chain always ends
/// with <see cref="SymbolResult.Unknown"/>.</summary>
public sealed class SymbolResolverChain
{
    private ISymbolResolver[] _resolvers;

    public SymbolResolverChain(IEnumerable<ISymbolResolver> resolvers)
    {
        ArgumentNullException.ThrowIfNull(resolvers);

        var list = new List<ISymbolResolver>();
        foreach (var resolver in resolvers)
        {
            if (resolver is not null)
                list.Add(resolver);
        }

        _resolvers = list.ToArray();
    }

    public IReadOnlyList<ISymbolResolver> Resolvers => Volatile.Read(ref _resolvers);

    public void Add(ISymbolResolver resolver)
    {
        ArgumentNullException.ThrowIfNull(resolver);

        var current = Volatile.Read(ref _resolvers);
        var next = new ISymbolResolver[current.Length + 1];
        Array.Copy(current, next, current.Length);
        next[^1] = resolver;
        Volatile.Write(ref _resolvers, next);
    }

    public SymbolResult Resolve(in SymbolQuery query)
    {
        var resolvers = Volatile.Read(ref _resolvers);
        for (int i = 0; i < resolvers.Length; i++)
        {
            try
            {
                if (resolvers[i].TryResolve(in query, out var result) && result.MethodName is not null)
                    return result;
            }
            catch
            {
                // a broken resolver must never take the chain down
            }
        }

        return SymbolResult.Unknown(query.Ip);
    }
}
