using DotSpark.Game;
using DotSpark.Sampling;
using DotSpark.Spark;
using DotSpark.Spark.Proto;
using Google.Protobuf;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DotSpark.Tests;

[TestClass]
public class WindowRollupTests
{
    // viewers render mspt.last5M.min/median/percentile95/max and the tps 1m/5m/15m scalars, so the rollups must be the real distribution over the retained windows

    [TestMethod]
    public void TpsUsesTheObservedSpanNotTheNominalWindowLength()
    {
        var model = new SampleModel(0);
        var stats = model.GetOrAddWindowStatistics(model.WindowOf(1_000_000));
        stats.Ticks = 2;
        stats.MsptMedian = 4;
        stats.ObservedStartUnixMs = 1_000_000;
        stats.ObservedEndUnixMs = 1_001_000;

        // a 1 s observation with two ticks is 2/s, not 2 per nominal 60 s window
        Assert.AreEqual(2 * 1000.0 / 1004.0, WindowRollups.Tps(model, 1), 0.0001);
    }

    [TestMethod]
    public void TpsIsUnknownWithoutAnObservedSpan()
    {
        var model = new SampleModel(0);
        var stats = model.GetOrAddWindowStatistics(model.WindowOf(2_000_000));
        stats.Ticks = 5;

        Assert.AreEqual(-1, WindowRollups.Tps(model, 1), "a window with ticks but no span carries no rate");
    }

    [TestMethod]
    public void MsptPoolsEveryTickDurationAndIsNullWithoutTicks()
    {
        var model = new SampleModel(0);
        var first = model.GetOrAddWindowStatistics(model.WindowOf(5_000_000));
        first.TickDurations.AddRange([1, 2, 3, 4, 1_000]);
        var second = model.GetOrAddWindowStatistics(model.WindowOf(5_060_000));
        Assert.AreEqual(0, second.TickDurations.Count);

        var rollup = WindowRollups.Mspt(model, 5);

        Assert.IsNotNull(rollup);
        Assert.AreEqual(1, rollup.Value.Min);
        Assert.AreEqual(1_000, rollup.Value.Max);
        Assert.AreEqual(3, rollup.Value.Median);
        Assert.AreEqual(1_000, rollup.Value.Percentile95);
        Assert.AreEqual((1 + 2 + 3 + 4 + 1_000) / 5.0, rollup.Value.Mean, 0.0001);

        Assert.IsNull(WindowRollups.Mspt(model, 1), "the newest window has no tick, so there is nothing to send");

        // and the empty newest window must not hide the measured one from the 5m rollup
        Assert.AreEqual(1_000, WindowRollups.Mspt(model, 5)!.Value.Max);
    }

    [TestMethod]
    public void RollupsOnlyCoverTheNewestWindows()
    {
        var model = new SampleModel(0);
        var older = model.GetOrAddWindowStatistics(model.WindowOf(6_000_000));
        older.TickDurations.AddRange([100, 100]);
        var newer = model.GetOrAddWindowStatistics(model.WindowOf(6_060_000));
        newer.TickDurations.AddRange([1, 2]);

        Assert.AreEqual(2, WindowRollups.Mspt(model, 1)!.Value.Max, "only the newest window is in the 1m rollup");
        Assert.AreEqual(100, WindowRollups.Mspt(model, 5)!.Value.Max, "the 5m rollup covers both");
    }

    [TestMethod]
    public void CpuRollupSkipsWindowsWithoutASample()
    {
        var model = new SampleModel(0);
        var sampled = model.GetOrAddWindowStatistics(model.WindowOf(7_000_000));
        sampled.CpuProcess = 0.5;
        sampled.CpuSystem = 0.25;
        var unsampled = model.GetOrAddWindowStatistics(model.WindowOf(7_060_000));

        Assert.AreEqual(-1, unsampled.CpuProcess, "unsampled windows must not default to a real looking 0%");
        Assert.AreEqual(0.5, WindowRollups.Cpu(model, 5, system: false), 0.0001);
        Assert.AreEqual(0.25, WindowRollups.Cpu(model, 5, system: true), 0.0001);
    }

    [TestMethod]
    public void ExportEmitsRealTpsAndMsptAndOmitsThemWithoutMeasurements()
    {
        var model = new SampleModel(0);
        var stats = model.GetOrAddWindowStatistics(model.WindowOf(8_000_000));
        stats.Ticks = 20;
        stats.MsptMedian = 50;
        stats.ObservedStartUnixMs = 8_000_000;
        stats.ObservedEndUnixMs = 8_001_000;
        stats.TickDurations.AddRange([40, 45, 50, 55, 60]);

        var environment = new SparkEnvironment { PlatformName = "test", ServerName = "srv", GameMaxIdealMspt = 50 };
        var options = new SparkExportOptions(4000, ThreadSelection.All, [], ThreadGroupingKind.ByPool, false, -1, 0, 3, false, "c", "engine", null);

        var bare = SamplerData.Parser.ParseFrom(SparkDataBuilders.BuildSampler(model, environment, options).ToByteArray());
        Assert.IsNull(bare.Metadata.PlatformStatistics.Tps, "no window rollup means no tps statistics");
        Assert.IsNull(bare.Metadata.PlatformStatistics.Mspt, "no tick durations means no mspt statistics");

        environment.TpsLast1M = 19.9;
        environment.TpsLast5M = 19.8;
        environment.TpsLast15M = 20.1;
        environment.MsptLast1M = RollingAverage.FromValues([40, 45, 50, 55, 60]);
        environment.MsptLast5M = environment.MsptLast1M;

        var parsed = SamplerData.Parser.ParseFrom(SparkDataBuilders.BuildSampler(model, environment, options).ToByteArray());
        Assert.AreEqual(19.9, parsed.Metadata.PlatformStatistics.Tps.Last1M, 0.001);
        Assert.AreEqual(19.8, parsed.Metadata.PlatformStatistics.Tps.Last5M, 0.001);
        Assert.AreEqual(20.1, parsed.Metadata.PlatformStatistics.Tps.Last15M, 0.001);
        Assert.AreEqual(50, parsed.Metadata.PlatformStatistics.Mspt.GameMaxIdealMspt);

        var mspt = parsed.Metadata.PlatformStatistics.Mspt.Last5M;
        Assert.IsNotNull(mspt, "the viewer dereferences mspt.last5M");
        Assert.AreEqual(40, mspt.Min, 0.001);
        Assert.AreEqual(50, mspt.Median, 0.001);
        Assert.AreEqual(60, mspt.Max, 0.001);
        Assert.AreEqual(60, mspt.Percentile95, 0.001);
        Assert.AreEqual(50, mspt.Mean, 0.001);
    }

    [TestMethod]
    public void NegativeCpuSamplesAreClampedAtTheWireBoundary()
    {
        var model = new SampleModel(0);
        var stats = model.GetOrAddWindowStatistics(model.WindowOf(9_000_000));
        stats.CpuProcess = -1;
        stats.CpuSystem = -1;

        var window = SparkDataBuilders.BuildSampler(
            model,
            new SparkEnvironment { PlatformName = "test" },
            new SparkExportOptions(4000, ThreadSelection.All, [], ThreadGroupingKind.ByPool, false, -1, 0, 3, false, "c", "engine", null))
            .ToByteArray();
        var parsed = SamplerData.Parser.ParseFrom(window);

        foreach (var statistics in parsed.TimeWindowStatistics.Values)
        {
            Assert.AreEqual(0, statistics.CpuProcess, "a window with no CPU sample must not be exported as a negative percentage");
            Assert.AreEqual(0, statistics.CpuSystem);
        }

        Assert.AreEqual(0, parsed.Metadata.SystemStatistics.Cpu.ProcessUsage.Last1M, "an unknown CPU reading is 0%, never negative");
        Assert.AreEqual(0, parsed.Metadata.SystemStatistics.Cpu.SystemUsage.Last1M);
    }

    [TestMethod]
    public void GameThresholdsComeFromTheAdapterAndAreOptional()
    {
        var model = new SampleModel(0);
        var options = new SparkExportOptions(4000, ThreadSelection.All, [], ThreadGroupingKind.ByPool, false, -1, 0, 3, false, "c", "engine", null);
        var environment = new SparkEnvironment { PlatformName = "test", TpsLast1M = 60, MsptLast1M = RollingAverage.FromValues([16]), MsptLast5M = RollingAverage.FromValues([16]) };

        var parsed = SamplerData.Parser.ParseFrom(SparkDataBuilders.BuildSampler(model, environment, options).ToByteArray());
        Assert.AreEqual(0, parsed.Metadata.PlatformStatistics.Tps.GameTargetTps, "the viewer falls back to its own thresholds when the adapter declares none");
        Assert.AreEqual(0, parsed.Metadata.PlatformStatistics.Mspt.GameMaxIdealMspt);

        Assert.AreEqual(0, ((IGameAdapter)NullGameAdapter.Instance).GameTargetTps);
        Assert.AreEqual(0, ((IGameAdapter)NullGameAdapter.Instance).GameMaxIdealMspt);
    }
}
