namespace DotSpark.Symbolication;

/// <summary>Terminal resolver: always succeeds with an address-shaped placeholder so callers never
/// have to special-case a failed lookup.</summary>
public sealed class UnknownSymbolResolver : ISymbolResolver
{
    public string Name => "unknown";

    public bool TryResolve(in SymbolQuery query, out SymbolResult result)
    {
        result = new SymbolResult(string.Empty, string.Empty, $"0x{query.Ip:X16}", null, -1, SymbolKind.Unknown, Name);
        return true;
    }
}
