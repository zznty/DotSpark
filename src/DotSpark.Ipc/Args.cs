using System.Globalization;

namespace DotSpark.Ipc;

internal sealed class UsageException(string message) : Exception(message);

internal sealed class ArgReader(string[] args)
{
    private int _index;

    public string? Next() => _index >= args.Length ? null : args[_index++];

    public string Value(string option) =>
        _index >= args.Length ? throw new UsageException($"missing value for {option}") : args[_index++];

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
