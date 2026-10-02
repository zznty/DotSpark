using System.Text.RegularExpressions;

namespace DotSpark.Sampling;

/// <summary>
/// Thread grouping compatible with spark's semantics: BY_POOL merges a trailing numeric suffix
/// (`^(.*?)[-# ]+(?:\d+|\(#?\d+\))$`) and appends the distinct-thread count to the label, AS_ONE folds
/// everything into "root", BY_NAME keeps the raw name.
/// </summary>
public sealed partial class ThreadGrouper
{
    private readonly Dictionary<string, string> _groupByThread = [];
    private readonly Dictionary<string, HashSet<string>> _seen = [];

    public ThreadGrouper(ThreadGroupingKind kind) => Kind = kind;

    public ThreadGroupingKind Kind { get; }

    [GeneratedRegex(@"^(.*?)[-# ]+(?:\d+|\(#?\d+\))$")]
    private static partial Regex PoolSuffix();

    public string Group(string threadName)
    {
        switch (Kind)
        {
            case ThreadGroupingKind.AsOne:
                Register("root", threadName);
                return "root";
            case ThreadGroupingKind.ByName:
                return threadName;
            default:
                var match = PoolSuffix().Match(threadName);
                var group = match.Success ? match.Groups[1].Value.Trim() : threadName;
                Register(group, threadName);
                return group;
        }
    }

    public string Label(string group)
    {
        if (Kind == ThreadGroupingKind.ByName)
        {
            return group;
        }

        var count = _seen.TryGetValue(group, out var set) ? Math.Max(1, set.Count) : 1;
        return Label(group, count);
    }

    public static string Label(string group, int count) => count <= 1 ? group : $"{group} (x{count})";

    private void Register(string group, string threadName)
    {
        if (!_seen.TryGetValue(group, out var set))
        {
            set = [];
            _seen[group] = set;
        }

        set.Add(threadName);
    }
}

public enum ThreadGroupingKind
{
    ByName = 0,
    ByPool = 1,
    AsOne = 2
}
