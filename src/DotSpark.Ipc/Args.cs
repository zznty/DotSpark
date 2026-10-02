using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace DotSpark.Ipc;

/// <summary>Thrown for malformed command lines; the entry point maps it to exit code 2.</summary>
internal sealed class UsageException(string message) : Exception(message);

/// <summary>Minimal option reader shared by the commands. Unknown options are rejected, not ignored.</summary>
internal sealed class ArgReader(string[] args)
{
    private readonly string[] _args = args;
    private int _index;

    public bool TryNext([NotNullWhen(true)] out string? arg)
    {
        if (_index >= _args.Length)
        {
            arg = null;
            return false;
        }

        arg = _args[_index++];
        return true;
    }

    public string Value(string option)
    {
        if (_index >= _args.Length)
        {
            throw new UsageException($"missing value for {option}");
        }

        return _args[_index++];
    }

    public static int Int(string text, string option) =>
        int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : throw new UsageException($"invalid value for {option}: '{text}'");

    public static double Double(string text, string option) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            ? value
            : throw new UsageException($"invalid value for {option}: '{text}'");

    public static long Long(string text, string option) =>
        long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : throw new UsageException($"invalid value for {option}: '{text}'");

    public static string Timestamp() =>
        DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture);
}
