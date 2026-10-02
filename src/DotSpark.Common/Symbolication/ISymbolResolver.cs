namespace DotSpark.Symbolication;

public enum SymbolKind
{
    Unknown = 0,
    Managed = 1,
    Native = 2,
    Jit = 3,
    Kernel = 4
}

/// <summary>A stack address to name: the runtime does not always hand us symbols, so every
/// resolver only needs whatever it can get (ip, optional module base/path, pid).</summary>
public readonly record struct SymbolQuery(nuint Ip, ulong ModuleBase, string? ModulePath, int Pid);

public readonly record struct SymbolResult(
    string Module,
    string ClassName,
    string MethodName,
    string? MethodDesc,
    int LineNumber,
    SymbolKind Kind,
    string Resolver)
{
    public static SymbolResult Unknown(nuint ip) =>
        new(string.Empty, string.Empty, $"0x{ip:X16}", null, -1, SymbolKind.Unknown, "unknown");
}

public interface ISymbolResolver
{
    string Name { get; }

    bool TryResolve(in SymbolQuery query, out SymbolResult result);
}
