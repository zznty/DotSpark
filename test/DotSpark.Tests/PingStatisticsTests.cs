using DotSpark.Sampling;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DotSpark.Tests;

[TestClass]
public class PingStatisticsTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.FromUnixTimeMilliseconds(1_000_000);

    [TestMethod]
    public void SummaryReportsSortedDistribution()
    {
        var stats = new PingStatistics(() => new Dictionary<string, int>
        {
            ["b"] = 300,
            ["a"] = 100,
            ["c"] = 200,
        });

        var summary = stats.CurrentSummary();
        Assert.AreEqual(600, summary.Total);
        Assert.AreEqual(200.0, summary.Mean);
        Assert.AreEqual(100, summary.Min);
        Assert.AreEqual(300, summary.Max);
        Assert.AreEqual(200.0, summary.Median);
        Assert.AreEqual(300, summary.Percentile95);
    }

    [TestMethod]
    public void NonPositivePingsAreExcluded()
    {
        var stats = new PingStatistics(() => new Dictionary<string, int> { ["a"] = 0, ["b"] = -5 });
        var summary = stats.CurrentSummary();
        Assert.AreEqual(0, summary.Total);
        Assert.AreEqual(1, summary.Values.Length);
    }

    [TestMethod]
    public void QueryMatchesExactThenCaseInsensitive()
    {
        var stats = new PingStatistics(() => new Dictionary<string, int> { ["Steve"] = 42 });
        Assert.AreEqual(("Steve", 42), stats.Query("Steve"));
        Assert.AreEqual(("Steve", 42), stats.Query("steve"));
        Assert.IsNull(stats.Query("alex"));
    }

    [TestMethod]
    public void RollingAverageKeepsFifteenMinutesOfMedians()
    {
        var median = 0;
        var recorded = new List<RollingAverage>();
        var stats = new PingStatistics(
            () => new Dictionary<string, int> { ["a"] = median },
            recorded.Add);

        for (var i = 1; i <= 95; i++)
        {
            median = i;
            stats.PollIfDue(Start + TimeSpan.FromSeconds(10 * i));
        }

        Assert.AreEqual(90, stats.Samples);
        Assert.AreEqual(95, recorded.Count);
        var average = stats.Average;
        Assert.AreEqual(50.5, average.Mean, 0.001);
        Assert.AreEqual(6, average.Min, 0.001);
        Assert.AreEqual(95, average.Max, 0.001);

        stats.PollIfDue(Start + TimeSpan.FromSeconds(10 * 95 + 5));
        Assert.AreEqual(90, stats.Samples, "a poll inside the 10 s cadence records nothing");
    }

    [TestMethod]
    public void EmptyPollsRecordNothing()
    {
        var stats = new PingStatistics(() => new Dictionary<string, int>());
        stats.PollIfDue(Start + TimeSpan.FromSeconds(10));
        Assert.AreEqual(0, stats.Samples);
    }
}
