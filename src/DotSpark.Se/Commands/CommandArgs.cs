using System.Globalization;

namespace DotSpark.Se.Commands;

internal sealed class CommandArgs(IReadOnlyList<string> args)
{
    public IReadOnlyList<string> All => args;

    public string Subcommand => args.Count > 0 && !IsFlag(args[0]) ? args[0] : string.Empty;
    public bool Has(string flag) => args.Any(a => FlagName(a) == flag);

    public List<string> Values(string flag)
    {
        var values = new List<string>();
        for (var i = 0; i < args.Count; i++)
        {
            var (name, inline) = Split(args[i]);
            if (name != flag)
                continue;
            if (inline is not null)
                values.Add(inline);
            else if (i + 1 < args.Count && !IsFlag(args[i + 1]))
                values.Add(args[++i]);
        }

        return values;
    }

    public string? Value(string flag) => Values(flag).FirstOrDefault();

    public int? Int(string flag)
    {
        var value = Value(flag);
        return value is not null && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
    }

    public double? Double(string flag)
    {
        var value = Value(flag);
        return value is not null && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
    }

    private static bool IsFlag(string arg) => arg.StartsWith("--", StringComparison.Ordinal);

    private static string FlagName(string arg)
    {
        if (!IsFlag(arg))
            return string.Empty;
        var end = arg.IndexOf('=', StringComparison.Ordinal);
        return end < 0 ? arg[2..] : arg[2..end];
    }

    private static (string Name, string? Inline) Split(string arg)
    {
        if (!IsFlag(arg))
            return (string.Empty, null);
        var end = arg.IndexOf('=', StringComparison.Ordinal);
        return end < 0 ? (arg[2..], null) : (arg[2..end], arg[(end + 1)..]);
    }
}
