using System.Runtime.InteropServices;

namespace DotSpark.Sampling;

/// <summary>Rolling 1m/5m/15m values over the retained 60 s windows, in the shape the viewer's widgets expect.
/// Percentiles come from the pooled per-tick durations and rates from the observed wall span, not per-window medians.</summary>
public static class WindowRollups
{
    /// <summary>Wall-clock ticks/second over the newest <paramref name="windows"/> retained windows, or -1 when none carries an observed span.</summary>
    public static double Tps(SampleModel model, int windows)
    {
        double ticks = 0;
        double span = 0;
        foreach (var stats in Newest(model, windows))
        {
            var observed = stats.ObservedEndUnixMs - stats.ObservedStartUnixMs;
            if (observed <= 0)
            {
                continue;
            }

            ticks += stats.Ticks;

            // one tick's work is not yet reflected in the span, the same correction the per-window rate uses
            span += observed + stats.MsptMedian;
        }

        return span > 0 ? ticks * 1000.0 / span : -1;
    }

    /// <summary>Pooled tick-duration distribution over the newest <paramref name="windows"/> windows, or null when no
    /// tick was seen: the viewer's MSPT widget dereferences <c>mspt.last5M</c>, so an empty rollup must be omitted.</summary>
    public static RollingAverage? Mspt(SampleModel model, int windows)
    {
        var durations = new List<double>();
        foreach (var stats in Newest(model, windows))
        {
            durations.AddRange(stats.TickDurations);
        }

        return durations.Count == 0 ? null : RollingAverage.FromValues(CollectionsMarshal.AsSpan(durations));
    }

    /// <summary>Mean per-window CPU fraction (0..1 of the machine) over the newest <paramref name="windows"/> windows that carry a sample, or -1.</summary>
    public static double Cpu(SampleModel model, int windows, bool system)
    {
        double sum = 0;
        var samples = 0;
        foreach (var stats in Newest(model, windows))
        {
            var value = system ? stats.CpuSystem : stats.CpuProcess;
            if (value < 0)
            {
                continue;
            }

            sum += value;
            samples++;
        }

        return samples > 0 ? sum / samples : -1;
    }

    /// <summary>The newest <paramref name="windows"/> snapshots, oldest first; ids are taken under the model's lock, snapshots looked up by id (the tick thread writes the dictionary).</summary>
    private static List<WindowStatisticsSnapshot> Newest(SampleModel model, int windows)
    {
        var ids = model.SnapshotWindows(out _);
        var take = Math.Min(windows, ids.Length);
        var result = new List<WindowStatisticsSnapshot>(take);
        for (var i = ids.Length - take; i < ids.Length; i++)
        {
            result.Add(model.GetOrAddWindowStatistics(ids[i]));
        }

        return result;
    }
}
