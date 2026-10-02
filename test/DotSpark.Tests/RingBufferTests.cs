using DotSpark.Game;
using DotSpark.Sampling;
using DotSpark.Spark;
using DotSpark.Spark.Proto;
using Google.Protobuf;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DotSpark.Tests;

[TestClass]
public class RingBufferTests
{
    private static readonly Frame Hot = new("game.dll", "Game.World", "Update", "()V", 10, FrameCategory.Managed);
    private static readonly Frame Cold = new("game.dll", "Game.Rare", "OnStartup", "()V", 20, FrameCategory.Managed);

    [TestMethod]
    public void PruneEvictsFramesThatLeftTheRing()
    {
        var model = new SampleModel(0, historyWindows: 2);
        var first = 29_800_000; // an arbitrary window id
        AddWindow(model, first, Hot, Cold);
        AddWindow(model, first + 1, Hot);

        Assert.AreEqual(2, model.NodeCount, "Hot and Cold are both alive before pruning");

        AddWindow(model, first + 2, Hot);
        model.Prune(first + 2);

        Assert.IsTrue(model.RetainedWindowCount <= 2, $"retained {model.RetainedWindowCount} windows");

        var parsed = SamplerData.Parser.ParseFrom(SparkDataBuilders.BuildSampler(model, new SparkEnvironment(),
            new SparkExportOptions(4000, ThreadSelection.All, [], ThreadGroupingKind.ByPool, false, -1, 0, 0, false, "", "test", null)).ToByteArray());
        var methods = parsed.Threads.SelectMany(t => t.Children).Select(n => n.MethodName).ToArray();
        CollectionAssert.DoesNotContain(methods, "OnStartup", $"OnStartup must be evicted; exported nodes: {string.Join(',', methods)}");
        CollectionAssert.Contains(methods, "Update");
    }

    [TestMethod]
    public void RetainedHistoryAndNodeCountStayBoundedUnderALongRun()
    {
        var model = new SampleModel(0, historyWindows: 3);
        var start = 29_900_000;

        for (var i = 0; i < 40; i++)
        {
            AddWindow(model, start + i, Hot, Cold);
            model.Prune(start + i);
        }

        Assert.IsTrue(model.RetainedWindowCount <= 3, $"retained {model.RetainedWindowCount}");
        Assert.AreEqual(2, model.NodeCount, "two distinct frames must not multiply across 40 windows");

        var windows = model.SnapshotWindows(out var baseWindow);
        Assert.AreEqual(baseWindow + windows.Length - 1, windows[^1]);
        Assert.AreEqual(3, windows.Length);
    }

    [TestMethod]
    public void ExportAfterPruningOnlyContainsRetainedWindowsAndKeepsSurvivingTime()
    {
        var model = new SampleModel(0, historyWindows: 2);
        var first = 29_700_000;
        AddWindow(model, first, Hot, Cold, micros: 5_000);
        AddWindow(model, first + 1, Hot, micros: 7_000);
        AddWindow(model, first + 2, Hot, micros: 11_000);
        model.Prune(first + 2);

        var data = SparkDataBuilders.BuildSampler(model, new SparkEnvironment(),
            new SparkExportOptions(4000, ThreadSelection.All, [], ThreadGroupingKind.ByPool, false, -1, 0, 0, false, "", "test", null));

        var parsed = SamplerData.Parser.ParseFrom(data.ToByteArray());
        Assert.AreEqual(2, parsed.TimeWindows.Count, "only retained windows may be exported");
        Assert.AreEqual(2, parsed.TimeWindowStatistics.Count);

        var thread = parsed.Threads.Single();
        Assert.AreEqual(2, thread.Times.Count);
        Assert.AreEqual(18.0, thread.Times.Sum(), 0.001, "7ms + 11ms survive, the evicted 5ms window does not");
        Assert.AreEqual("Update", thread.Children[thread.ChildrenRefs[0]].MethodName);
    }

    [TestMethod]
    public void WindowIdsAndStatisticsFollowThePrunedBase()
    {
        var model = new SampleModel(0, historyWindows: 2);
        var first = 29_600_000;
        for (var i = 0; i < 5; i++)
        {
            AddWindow(model, first + i, Hot);
            model.Prune(first + i);
        }

        Assert.AreEqual(2, model.RetainedWindowCount);
        CollectionAssert.AreEqual(new[] { first + 3, first + 4 }, model.SnapshotWindows(out _));
        CollectionAssert.AreEqual(new[] { first + 3, first + 4 }, model.WindowStatistics.Keys.OrderBy(k => k).ToArray());
    }

    private static void AddWindow(SampleModel model, int window, Frame frame, long micros = 1_000)
    {
        model.AddSample("Server thread", [frame], (long)window * SampleModel.WindowSizeMs + 500, micros);
        model.GetOrAddWindowStatistics(window).Ticks++;
    }

    private static void AddWindow(SampleModel model, int window, Frame a, Frame b, long micros = 1_000)
    {
        model.AddSample("Server thread", [b, a], (long)window * SampleModel.WindowSizeMs + 500, micros);
        model.GetOrAddWindowStatistics(window).Ticks++;
    }
}
