namespace DotSpark.Sampling;

public enum FrameCategory
{
    Other = 0,
    Kernel = 1,
    Native = 2,
    Managed = 3,
    Gc = 4,
    Jit = 5,
    Clr = 6
}

public readonly record struct Frame(
    string Module,
    string ClassName,
    string MethodName,
    string? MethodDesc,
    int LineNumber,
    FrameCategory Category)
{
    public string Source => Module.Length != 0
        ? Module
        : Category switch
        {
            FrameCategory.Kernel => "kernel",
            FrameCategory.Native => "native",
            FrameCategory.Gc => "gc",
            FrameCategory.Jit => "jit",
            FrameCategory.Clr => "clr",
            _ => "unknown"
        };
}

public sealed class SampleNode
{
    public readonly Frame Frame;
    public Dictionary<Frame, SampleNode>? Children;
    public long[] Times;

    public SampleNode(Frame frame, int windows)
    {
        Frame = frame;
        Times = new long[windows];
    }
}

public sealed class ThreadSamples
{
    public readonly Dictionary<Frame, SampleNode> Roots = [];
    public long[] Times;
    public string Label = string.Empty;

    public ThreadSamples(int windows) => Times = new long[windows];
}

public sealed class WindowStatisticsSnapshot
{
    public int Ticks;
    /// <summary>CPU fraction 0..1 of the whole machine, or -1 when the window has no sample (must not be exported as 0%).</summary>
    public double CpuProcess = -1;

    public double CpuSystem = -1;
    public double Tps;
    public double MsptMedian;
    public double MsptMax;
    public int Players;
    public int Entities;
    public int TileEntities;
    public int Chunks;
    public long StartUnixMs;
    public long EndUnixMs;
    public int DurationMs = SampleModel.WindowSizeMs;
    public List<double> TickDurations = [];

    /// <summary>Observed tick span (wall clock), used for derived rates; StartUnixMs/EndUnixMs may be nominal.</summary>
    public long ObservedStartUnixMs;

    public long ObservedEndUnixMs;
}

/// <summary>Accumulates stack samples into the spark node model. Window ids are <c>(unixMs + jitter) / 60000</c> (what the viewer
/// expects for <c>time_windows</c>); <c>times</c> arrays are dense, indexed by <c>windowId - BaseWindow</c>, and <see cref="Prune"/>
/// shifts them so the base stays the oldest retained window. Stacks arrive leaf-first from the CLR, the tree is built root-first.</summary>
public sealed class SampleModel
{
    public const int WindowSizeMs = 60_000;
    public const int DefaultHistoryWindows = 60;

    private readonly object _lock = new();
    private readonly List<int> _windowIds = new(128);
    private int _baseWindow = -1;
    private int _capacity;

    public SampleModel(int windowJitterMs, int historyWindows = DefaultHistoryWindows)
    {
        WindowJitterMs = windowJitterMs;
        HistoryWindows = Math.Max(2, historyWindows);
    }

    public int WindowJitterMs { get; }

    /// <summary>Number of 60 s windows retained by the ring.</summary>
    public int HistoryWindows { get; }

    public int RetainedWindowCount
    {
        get
        {
            lock (_lock)
            {
                return _capacity;
            }
        }
    }

    public int NodeCount
    {
        get
        {
            lock (_lock)
            {
                var total = 0;
                foreach (var thread in Threads.Values)
                {
                    foreach (var root in thread.Roots.Values)
                    {
                        total += CountNodes(root);
                    }
                }

                return total;
            }
        }
    }

    public void PruneAt(long unixMs) => Prune(WindowOf(unixMs));

    public long StartUnixMs { get; private set; }

    public long EndUnixMs { get; private set; }

    public long TotalMicros { get; private set; }

    public long SampleCount { get; private set; }

    public Dictionary<string, ThreadSamples> Threads { get; } = [];

    public Dictionary<int, WindowStatisticsSnapshot> WindowStatistics { get; } = [];

    public int WindowOf(long unixMs) => (int)((unixMs + WindowJitterMs) / WindowSizeMs);

    public void SetBounds(long startUnixMs, long endUnixMs)
    {
        lock (_lock)
        {
            StartUnixMs = startUnixMs;
            EndUnixMs = endUnixMs;
        }
    }

    public void AddSample(string threadGroup, ReadOnlySpan<Frame> stack, long unixMs, long micros)
    {
        if (stack.Length == 0)
        {
            return;
        }

        var window = WindowOf(unixMs);
        lock (_lock)
        {
            var index = EnsureWindow(window);
            TotalMicros += micros;
            SampleCount++;

            if (!Threads.TryGetValue(threadGroup, out var thread))
            {
                thread = new ThreadSamples(_capacity)
                {
                    Label = ThreadGrouper.Label(threadGroup, 1)
                };
                Threads[threadGroup] = thread;
            }

            Grow(ref thread.Times);
            thread.Times[index] += micros;

            var level = thread.Roots;
            for (var i = stack.Length - 1; ; i--)
            {
                var frame = stack[i];
                if (!level.TryGetValue(frame, out var node))
                {
                    node = new SampleNode(frame, _capacity);
                    level[frame] = node;
                }

                Grow(ref node.Times);
                node.Times[index] += micros;

                if (i == 0)
                {
                    break;
                }

                // only interior frames own a child map: a leaf must stay allocation-free or the ring can never
                // evict it (an empty map reads as "has children")
                level = node.Children ??= [];
            }
        }
    }

    public void AddFlatSample(string threadGroup, in Frame frame, long unixMs, long micros)
    {
        Span<Frame> single = [frame];
        AddSample(threadGroup, single, unixMs, micros);
    }

    public int[] SnapshotWindows(out int baseWindow)
    {
        lock (_lock)
        {
            baseWindow = _baseWindow;
            return [.. _windowIds];
        }
    }

    public WindowStatisticsSnapshot GetOrAddWindowStatistics(int window)
    {
        lock (_lock)
        {
            if (!WindowStatistics.TryGetValue(window, out var stats))
            {
                // register the window too: exporters write TimeWindows from the ids and statistics from this map,
                // so an unregistered window's statistics are unreachable
                EnsureWindow(window);
                stats = new WindowStatisticsSnapshot
                {
                    StartUnixMs = (long)window * WindowSizeMs - WindowJitterMs,
                    EndUnixMs = (long)(window + 1) * WindowSizeMs - WindowJitterMs
                };
                WindowStatistics[window] = stats;
            }

            return stats;
        }
    }

    public void Prune(int newestWindow)
    {
        lock (_lock)
        {
            if (_baseWindow < 0)
            {
                return;
            }

            // exact N-window ring: newest window plus HistoryWindows - 1 preceding
            var cutoff = newestWindow - HistoryWindows + 1;
            var shift = cutoff - _baseWindow;
            if (shift <= 0)
            {
                return;
            }

            if (shift >= _capacity)
            {
                Threads.Clear();
                WindowStatistics.Clear();
                _windowIds.Clear();
                _baseWindow = newestWindow;
                _capacity = 0;
                return;
            }

            List<string>? deadThreads = null;
            foreach (var (group, thread) in Threads)
            {
                Shift(ref thread.Times, shift);
                EvictNodes(thread.Roots, shift);
                if (thread.Roots.Count == 0)
                {
                    (deadThreads ??= []).Add(group);
                }
            }

            if (deadThreads is not null)
            {
                foreach (var group in deadThreads)
                {
                    Threads.Remove(group);
                }
            }

            _windowIds.RemoveRange(0, shift);
            foreach (var key in WindowStatistics.Keys.Where(k => k < cutoff).ToArray())
            {
                WindowStatistics.Remove(key);
            }

            _baseWindow = cutoff;
            _capacity -= shift;
        }
    }

    /// <summary>Shifts a level of the tree and drops nodes no retained window has time in. Inclusive times mean an
    /// empty parent implies empty children, so eviction is bottom-up.</summary>
    private static void EvictNodes(Dictionary<Frame, SampleNode> level, int shift)
    {
        List<Frame>? dead = null;
        foreach (var (frame, node) in level)
        {
            Shift(ref node.Times, shift);
            if (node.Children is { Count: 0 })
            {
                node.Children = null;
            }

            if (node.Children is { Count: > 0 } children)
            {
                EvictNodes(children, shift);
                if (children.Count == 0)
                {
                    node.Children = null;
                }
            }

            if (node.Children is null && IsEmpty(node.Times))
            {
                (dead ??= []).Add(frame);
            }
        }

        if (dead is not null)
        {
            foreach (var frame in dead)
            {
                level.Remove(frame);
            }
        }
    }

    private static int CountNodes(SampleNode node)
    {
        var total = 1;
        if (node.Children is null)
        {
            return total;
        }

        foreach (var child in node.Children.Values)
        {
            total += CountNodes(child);
        }

        return total;
    }

    private static bool IsEmpty(long[] times)
    {
        foreach (var time in times)
        {
            if (time != 0)
            {
                return false;
            }
        }

        return true;
    }

    private static void Shift(ref long[] array, int shift)
    {
        var length = array.Length - shift;
        if (length > 0)
        {
            Array.Copy(array, shift, array, 0, length);
        }

        Array.Clear(array, Math.Max(0, length), array.Length - Math.Max(0, length));
    }

    private int EnsureWindow(int window)
    {
        if (_baseWindow < 0)
        {
            _baseWindow = window;
        }

        var index = window - _baseWindow;
        if (index >= _capacity)
        {
            var previous = _capacity;
            _capacity = index + 1;
            if (index == previous)
            {
                _windowIds.Add(window);
            }
            else
            {
                // out-of-order window (clock skew): register every id in between
                for (var w = previous; w <= index; w++)
                {
                    _windowIds.Add(_baseWindow + w);
                }
            }
        }

        return index;
    }

    private void Grow(ref long[] array)
    {
        if (array.Length < _capacity)
        {
            Array.Resize(ref array, Math.Max(_capacity, array.Length * 2));
        }
    }
}
