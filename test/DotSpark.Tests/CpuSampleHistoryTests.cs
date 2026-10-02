using DotSpark.Collection;
using DotSpark.Sampling;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DotSpark.Tests;

[TestClass]
public class CpuSampleHistoryTests
{
    [TestMethod]
    public void MeanIsWeightedByTheSpanEachSampleCovered()
    {
        var history = new CpuSampleHistory();
        history.Add(10_000, 1_000, 0.10, 0.20);
        history.Add(20_000, 1_000, 0.50, 0.60);

        Assert.AreEqual(0.30, history.MeanOver(0, 30_000, system: false), 0.0001);
        Assert.AreEqual(0.40, history.MeanOver(0, 30_000, system: true), 0.0001);

        Assert.AreEqual(0.50, history.MeanOver(15_000, 25_000, system: false), 0.0001);

        // a gap contributes nothing: 28 s without samples must not dilute two measured seconds
        Assert.AreEqual(0.30, history.MeanOver(5_000, 25_000, system: false), 0.0001);
    }

    [TestMethod]
    public void PartialOverlapsAreWeightedByTheOverlap()
    {
        var history = new CpuSampleHistory();
        history.Add(10_000, 1_000, 1.0, 1.0); // covers [9_000, 10_000]
        history.Add(11_000, 1_000, 0.0, 0.0); // covers [10_000, 11_000]

        Assert.AreEqual(1.0, history.MeanOver(9_000, 10_000, system: false), 0.0001);
        Assert.AreEqual(0.0, history.MeanOver(10_000, 11_000, system: false), 0.0001);

        Assert.AreEqual(0.50, history.MeanOver(9_500, 10_500, system: false), 0.0001);

        // one whole sample plus half of the next: (1 * 1000 + 0 * 500) / 1500
        Assert.AreEqual(1_000.0 / 1_500.0, history.MeanOver(9_000, 10_500, system: false), 0.0001);
    }

    [TestMethod]
    public void SamplesAreWeightedAgainstEachOtherBySpan()
    {
        var history = new CpuSampleHistory();
        history.Add(10_000, 1_000, 1.0, 1.0);
        history.Add(14_000, 3_000, 0.0, 0.0);

        // 1 s of 100% against 3 s of 0% is 25%, not the 50% an unweighted mean of samples would give
        Assert.AreEqual(0.25, history.MeanOver(0, 20_000, system: false), 0.0001);
    }

    [TestMethod]
    public void MeanIsUnknownWhenNothingOverlaps()
    {
        var history = new CpuSampleHistory();
        history.Add(10_000, 1_000, 0.5, 0.5);

        Assert.AreEqual(-1, history.MeanOver(30_000, 40_000, system: false));
        Assert.AreEqual(0.5, history.MeanOver(9_500, 10_000, system: false), 0.0001);
    }

    [TestMethod]
    public void ZeroLengthMeasurementsAreIgnored()
    {
        var history = new CpuSampleHistory();
        history.Add(10_000, 0, 1.0, 1.0);
        history.Add(10_000, -5, 1.0, 1.0);

        Assert.AreEqual(0, history.Count);
        Assert.AreEqual(-1, history.MeanOver(0, 20_000, system: false));
    }

    [TestMethod]
    public void MeasurementsOlderThanTheRetentionWindowAreDropped()
    {
        var history = new CpuSampleHistory();
        history.Add(1_000_000, 1_000, 0.9, 0.9);
        history.Add(1_000_000 + 16 * 60 * 1000, 1_000, 0.1, 0.1);

        Assert.AreEqual(1, history.Count, "only the last 15 minutes are retained");
        Assert.AreEqual(-1, history.MeanOver(1_000_000, 1_001_000, system: false));
        Assert.AreEqual(0.1, history.MeanOver(1_000_000 + 16 * 60 * 1000 - 500, 1_000_000 + 16 * 60 * 1000, system: false), 0.0001);
    }

    [TestMethod]
    public void ProbeReportsTheRequestedProcess()
    {
        var self = HostProbe.ReadCpu();
        var byPid = HostProbe.ReadCpu(Environment.ProcessId);

        Assert.IsTrue(self.TotalMs > 0, "the machine CPU counters must be readable on this host");
        Assert.IsTrue(self.ProcessMs > 0, "this test process has certainly used CPU");
        Assert.IsTrue(self.TotalMs > self.IdleMs);
        Assert.IsTrue(Math.Abs(byPid.ProcessMs - self.ProcessMs) < 1_000, "asking for this pid must be the same process");

        // a pid that cannot be read must not throw and must not claim CPU time for the target
        Assert.AreEqual(0, HostProbe.ReadCpu(int.MaxValue).ProcessMs);
    }
}
