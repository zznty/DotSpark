using System.Runtime.InteropServices;

namespace DotSpark.Sampling;

// Rolling 1m/5m/15m values over the retained 60 s windows, shaped for the viewer's widgets.
public static class WindowRollups
{
    public static double Tps(SampleModel model, int windows)
    {
        double ticks = 0;
        double span = 0;
        foreach (var stats in Newest(model, windows))
        {
            var observed = stats.ObservedEndUnixMs - stats.ObservedStartUnixMs;
            if (observed <= 0)
                continue;

            ticks += stats.Ticks;

            // one tick's work is not yet reflected in the span, the same correction the per-window rate uses
            span += observed + stats.MsptMedian;
        }

        return span > 0 ? ticks * 1000.0 / span : -1;
    }

    // No ticks means no rollup: the viewer's MSPT widget dereferences mspt.last5M.
    public static RollingAverage? Mspt(SampleModel model, int windows)
    {
        var durations = new List<double>();
        foreach (var stats in Newest(model, windows))
            durations.AddRange(stats.TickDurations);

        return durations.Count == 0 ? null : RollingAverage.FromValues(CollectionsMarshal.AsSpan(durations));
    }

    public static double Cpu(SampleModel model, int windows, bool system)
    {
        double sum = 0;
        var samples = 0;
        foreach (var stats in Newest(model, windows))
        {
            var value = system ? stats.CpuSystem : stats.CpuProcess;
            if (value < 0)
                continue;

            sum += value;
            samples++;
        }

        return samples > 0 ? sum / samples : -1;
    }

    private static List<WindowStatisticsSnapshot> Newest(SampleModel model, int windows)
    {
        var ids = model.SnapshotWindows(out _);
        var take = Math.Min(windows, ids.Length);
        var result = new List<WindowStatisticsSnapshot>(take);
        for (var i = ids.Length - take; i < ids.Length; i++)
            result.Add(model.GetOrAddWindowStatistics(ids[i]));

        return result;
    }
}
