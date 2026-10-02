using DotSpark.Game;
using DotSpark.Sampling;
using DotSpark.Spark.Proto;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DotSpark.Tests;

[TestClass]
public class TimelineModelTests
{
    private static readonly PhaseDefinition Update = new("Update", null, PhaseKind.Instrumented, 0, "#4E9BE6");
    private static readonly PhaseDefinition Physics = new("Physics", "Update", PhaseKind.Instrumented, 1, "#E271D5");

    [TestMethod]
    public void TickBandsAreIntersectedWithTheTickWindow()
    {
        var model = NewModel();
        model.AddBand(800, 830, "gc_pause", PhaseKind.ProfilerEvent);

        // tick period is [end - period, end] = [900, 1000], so this band is outside it
        model.AddTick(new TickPhaseSample(1, 1_000, 100, [("Update", 60)], []));
        var built = model.Build()!;

        var gc = SeriesIndex(built, "gc_pause");
        Assert.AreEqual(0, built.Values[gc], 0.001, "a band that starts when the tick ends contributes nothing");

        model.AddBand(1_500, 1_560, "gc_pause", PhaseKind.ProfilerEvent);
        model.AddTick(new TickPhaseSample(2, 1_600, 200, [("Update", 100)], []));
        built = model.Build()!;
        gc = SeriesIndex(built, "gc_pause");
        var ticks = built.FrameMs.Count;
        Assert.AreEqual(60.0, built.Values[(gc * ticks) + (ticks - 1)], 0.001);
    }

    [TestMethod]
    public void OverlappingBandsFromTwoSourcesCountOnce()
    {
        var model = NewModel();
        model.AddBand(2_000, 2_040, "gc_pause", PhaseKind.ProfilerEvent);
        model.AddBand(2_010, 2_045, "gc_pause", PhaseKind.ProfilerEvent);
        model.AddTick(new TickPhaseSample(1, 2_100, 100, [("Update", 40)], []));
        var built = model.Build()!;

        var index = SeriesIndex(built, "gc_pause");
        var ticks = built.FrameMs.Count;
        Assert.AreEqual(45.0, built.Values[(index * ticks) + (ticks - 1)], 0.001, "union of 2000..2040 and 2010..2045");
    }

    [TestMethod]
    public void BandsRaisedWithTheTickCountTowardsTheResidualAndBecomeASeries()
    {
        var model = NewModel();
        model.AddTick(new TickPhaseSample(1, 9_000, 50, [("Update", 40)], [("parallel_wait", 9)]));

        var built = model.Build()!;
        var index = SeriesIndex(built, "parallel_wait");
        Assert.AreEqual(9.0, built.Values[index], 0.001);
        Assert.AreEqual(PhaseKindPb.PhaseParallelWait, built.SeriesKinds[index]);
        Assert.AreEqual(1.0, built.ResidualMs[0], 0.001, "frame 50 = Update 40 + parallel_wait 9 + 1 residual");
    }

    [TestMethod]
    public void WorkPausesAndIdlePartitionTheTickPeriod()
    {
        var model = NewModel();

        model.AddTick(new TickPhaseSample(1, 1_000, 100, [("Update", 100)], []));
        // tick 2: period 500 - body 100 - pause 60 = 340 ms idle
        model.AddBand(1_100, 1_160, "gc_pause", PhaseKind.ProfilerEvent);
        model.AddTick(new TickPhaseSample(2, 1_500, 100, [("Update", 100)], []));

        var built = model.Build()!;
        CollectionAssert.AreEqual(new[] { 0.0, 340.0 }, built.IdleMs.Select(v => Math.Round(v, 3)).ToArray());
        Assert.AreEqual(60.0, built.Values[SeriesIndex(built, "gc_pause") * 2 + 1], 0.001, "the pause lands in the tick whose period contains it");
        Assert.AreEqual(0, built.ResidualViolationTicks.Count, "the body is fully accounted for in both ticks");
    }

    [TestMethod]
    public void ResidualIsFrameMinusTopLevelPhasesAndPerTickBandsButNotPauses()
    {
        var model = NewModel();
        // a process-wide pause overlays the tick, not part of the body partition: counting it in the residual would double count
        model.AddBand(3_000, 3_010, "gc_pause", PhaseKind.ProfilerEvent);
        // nested phase: only the top level counts towards the accounted sum
        model.AddTick(new TickPhaseSample(1, 3_100, 100, [("Update", 60), ("Update/Physics", 40)], []));
        var built = model.Build()!;

        Assert.AreEqual(10.0, built.Values[SeriesIndex(built, "gc_pause")], 0.001, "the pause is still reported for the tick");
        Assert.AreEqual(40.0, built.ResidualMs[0], 0.001, "frame 100 - Update 60");
        Assert.AreEqual(40.0, built.WorstResidualMs, 0.001);
        CollectionAssert.AreEqual(new[] { 0u }, built.ResidualViolationTicks.ToArray(), "a 40 ms residual must be reported, not smoothed");
    }

    [TestMethod]
    public void TicksWithoutInstrumentedPhasesAreNotCountedAsViolations()
    {
        var model = NewModel();
        model.AddTick(TickPhaseSample.Empty(1, 4_000, 16.6));
        var built = model.Build()!;

        Assert.AreEqual(1, built.FrameMs.Count, "the tick still contributes a frame-time point");
        Assert.AreEqual(0, built.ResidualViolationTicks.Count, "nothing was measured, so nothing is a violation");
        Assert.AreEqual(0.0, built.WorstResidualMs, 0.001);
    }

    [TestMethod]
    public void SmallResidualWithinToleranceIsAccepted()
    {
        var model = NewModel();
        model.AddTick(new TickPhaseSample(1, 5_000, 100, [("Update", 99.8)], []));

        Assert.AreEqual(0, model.ViolationCount, "0.2 ms is inside the 0.5 ms tolerance");
        Assert.AreEqual(0.2, model.WorstResidualMs, 0.001);
    }

    [TestMethod]
    public void SeriesLayoutIsAlignedAndPadded()
    {
        var model = NewModel();
        model.AddTick(new TickPhaseSample(1, 6_000, 20, [("Update", 10)], []));
        model.AddTick(new TickPhaseSample(2, 6_020, 20, [("Update", 11)], []));
        model.AddBand(6_020, 6_030, "gc_pause", PhaseKind.ProfilerEvent);
        model.AddTick(new TickPhaseSample(3, 6_040, 20, [("Update", 12)], []));

        var built = model.Build()!;
        var series = built.SeriesNames.Count;

        Assert.AreEqual(series + 1, built.SeriesOffsets.Count);
        Assert.AreEqual((uint)built.Values.Count, built.SeriesOffsets[^1]);
        Assert.AreEqual(series, built.SeriesKinds.Count);
        Assert.AreEqual(series, built.SeriesParents.Count);
        Assert.AreEqual(3, built.FrameMs.Count);
        Assert.AreEqual(3, built.ResidualMs.Count);

        var gc = SeriesIndex(built, "gc_pause");
        Assert.AreEqual(0.0, built.Values[(gc * 3) + 0], 0.001, "older ticks pad with zero");
        Assert.AreEqual(10.0, built.Values[(gc * 3) + 2], 0.001);
    }

    [TestMethod]
    public void FlowCarriesPercentilesAndNesting()
    {
        var model = NewModel();
        for (var tick = 0; tick < 10; tick++)
        {
            model.AddTick(new TickPhaseSample(tick, 7_000 + (tick * 20), 20, [("Update", 10 + tick), ("Update/Physics", 4 + tick)], []));
        }

        var flow = model.Build()!.Flow;
        var physics = flow.Nodes.Single(n => n.Name == "Update/Physics");
        Assert.AreEqual("Update", physics.Parent);
        Assert.AreEqual(85.0, physics.TotalUs / 1000.0, 0.01, "sum of 4..13 ms over ten ticks");
        Assert.IsTrue(physics.P50Us <= physics.P95Us);
        Assert.AreEqual(10, physics.Ticks);
        Assert.AreEqual("instrumented", physics.Source);

        var update = flow.Nodes.Single(n => n.Name == "Update");
        Assert.AreEqual(string.Empty, update.Parent);
    }

    [TestMethod]
    public void TimelineDropsNothingButKeepsTheNewestTicks()
    {
        var model = new TickTimelineModel(maxTicks: 16);
        for (var tick = 0; tick < 100; tick++)
        {
            model.AddTick(new TickPhaseSample(tick, 8_000 + (tick * 20), 20, [("Update", 20)], []));
        }

        Assert.AreEqual(16, model.TickCount);
        var built = model.Build()!;
        Assert.AreEqual(16, built.FrameMs.Count);
        Assert.AreEqual(15, built.TickDeltasMs.Count);
        Assert.IsTrue(built.StartTimestampMs > 0);
    }

    private static TickTimelineModel NewModel()
    {
        var model = new TickTimelineModel(64);
        model.RegisterPhases([Update, Physics]);
        return model;
    }

    private static int SeriesIndex(TickTimeline timeline, string name)
    {
        var index = timeline.SeriesNames.IndexOf(name);
        Assert.IsTrue(index >= 0, $"series {name} missing; have {string.Join(",", timeline.SeriesNames)}");
        return index;
    }
}
