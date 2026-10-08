using DotSpark.Collection;
using DotSpark.Game;
using DotSpark.Sampling;
using DotSpark.Spark;
using DotSpark.Spark.Proto;
using Google.Protobuf;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DotSpark.Tests;

[TestClass]
public class SparkFormatTests
{
    private static DateTimeOffset UnixMs(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms);
    private static TimeSpan Millis(double ms) => TimeSpan.FromMilliseconds(ms);

    // the wire contract is the field numbers (names are not transmitted), pinned to lucko/spark's spark-common protos
    [TestMethod]
    public void FieldNumbersMatchUpstreamWireContract()
    {
        (string Name, int Actual, int Expected)[] table =
        [
            ("SamplerData.metadata", SamplerData.MetadataFieldNumber, 1),
            ("SamplerData.threads", SamplerData.ThreadsFieldNumber, 2),
            ("SamplerData.class_sources", SamplerData.ClassSourcesFieldNumber, 3),
            ("SamplerData.method_sources", SamplerData.MethodSourcesFieldNumber, 4),
            ("SamplerData.line_sources", SamplerData.LineSourcesFieldNumber, 5),
            ("SamplerData.time_windows", SamplerData.TimeWindowsFieldNumber, 6),
            ("SamplerData.time_window_statistics", SamplerData.TimeWindowStatisticsFieldNumber, 7),
            ("SamplerData.channel_info", SamplerData.ChannelInfoFieldNumber, 8),
            ("ThreadNode.name", ThreadNode.NameFieldNumber, 1),
            ("ThreadNode.children", ThreadNode.ChildrenFieldNumber, 3),
            ("ThreadNode.times", ThreadNode.TimesFieldNumber, 4),
            ("ThreadNode.children_refs", ThreadNode.ChildrenRefsFieldNumber, 5),
            ("StackTraceNode.class_name", StackTraceNode.ClassNameFieldNumber, 3),
            ("StackTraceNode.method_name", StackTraceNode.MethodNameFieldNumber, 4),
            ("StackTraceNode.parent_line_number", StackTraceNode.ParentLineNumberFieldNumber, 5),
            ("StackTraceNode.line_number", StackTraceNode.LineNumberFieldNumber, 6),
            ("StackTraceNode.method_desc", StackTraceNode.MethodDescFieldNumber, 7),
            ("StackTraceNode.times", StackTraceNode.TimesFieldNumber, 8),
            ("StackTraceNode.children_refs", StackTraceNode.ChildrenRefsFieldNumber, 9),
            ("SamplerMetadata.creator", SamplerMetadata.CreatorFieldNumber, 1),
            ("SamplerMetadata.start_time", SamplerMetadata.StartTimeFieldNumber, 2),
            ("SamplerMetadata.interval", SamplerMetadata.IntervalFieldNumber, 3),
            ("SamplerMetadata.thread_dumper", SamplerMetadata.ThreadDumperFieldNumber, 4),
            ("SamplerMetadata.data_aggregator", SamplerMetadata.DataAggregatorFieldNumber, 5),
            ("SamplerMetadata.platform_metadata", SamplerMetadata.PlatformMetadataFieldNumber, 7),
            ("SamplerMetadata.end_time", SamplerMetadata.EndTimeFieldNumber, 11),
            ("SamplerMetadata.number_of_ticks", SamplerMetadata.NumberOfTicksFieldNumber, 12),
            ("SamplerMetadata.sources", SamplerMetadata.SourcesFieldNumber, 13),
            ("SamplerMetadata.sampler_mode", SamplerMetadata.SamplerModeFieldNumber, 15),
            ("SamplerMetadata.sampler_engine", SamplerMetadata.SamplerEngineFieldNumber, 16),
            ("SamplerMetadata.sampler_engine_version", SamplerMetadata.SamplerEngineVersionFieldNumber, 17),
            ("PlatformMetadata.type", PlatformMetadata.TypeFieldNumber, 1),
            ("PlatformMetadata.spark_data_version (viewer: sparkVersion)", PlatformMetadata.SparkDataVersionFieldNumber, 7),
            ("PlatformMetadata.spark_version", PlatformMetadata.SparkVersionFieldNumber, 9),
            ("WindowStatistics.ticks", WindowStatistics.TicksFieldNumber, 1),
            ("WindowStatistics.tps", WindowStatistics.TpsFieldNumber, 4),
            ("WindowStatistics.mspt_median", WindowStatistics.MsptMedianFieldNumber, 5),
            ("WindowStatistics.mspt_max", WindowStatistics.MsptMaxFieldNumber, 6),
            ("WindowStatistics.start_time", WindowStatistics.StartTimeFieldNumber, 11),
            ("WindowStatistics.end_time", WindowStatistics.EndTimeFieldNumber, 12),
            ("WindowStatistics.duration", WindowStatistics.DurationFieldNumber, 13),
            ("HeapData.metadata", HeapData.MetadataFieldNumber, 1),
            ("HeapData.entries", HeapData.EntriesFieldNumber, 2),
            ("HeapEntry.instances", HeapEntry.InstancesFieldNumber, 2),
            ("HeapEntry.size", HeapEntry.SizeFieldNumber, 3),
            ("HeapEntry.type", HeapEntry.TypeFieldNumber, 4),
            ("HealthData.metadata", HealthData.MetadataFieldNumber, 1),
            ("HealthData.time_window_statistics", HealthData.TimeWindowStatisticsFieldNumber, 2),
            ("RawPacket.version", RawPacket.VersionFieldNumber, 1),
            ("RawPacket.public_key", RawPacket.PublicKeyFieldNumber, 2),
            ("RawPacket.signature", RawPacket.SignatureFieldNumber, 3),
            ("RawPacket.message", RawPacket.MessageFieldNumber, 4),
            ("PacketWrapper.server_pong", PacketWrapper.ServerPongFieldNumber, 1),
            ("PacketWrapper.server_connect_response", PacketWrapper.ServerConnectResponseFieldNumber, 2),
            ("PacketWrapper.server_update_sampler", PacketWrapper.ServerUpdateSamplerFieldNumber, 3),
            ("PacketWrapper.server_update_statistics", PacketWrapper.ServerUpdateStatisticsFieldNumber, 4),
            ("PacketWrapper.client_ping", PacketWrapper.ClientPingFieldNumber, 10),
            ("PacketWrapper.client_connect", PacketWrapper.ClientConnectFieldNumber, 11),
            ("SocketChannelInfo.channel_id", SocketChannelInfo.ChannelIdFieldNumber, 1),
            ("SocketChannelInfo.public_key", SocketChannelInfo.PublicKeyFieldNumber, 2)
        ];

        foreach (var (name, actual, expected) in table)
        {
            Assert.AreEqual(expected, actual, name);
        }
    }

    [TestMethod]
    public void ViewerVersionGateIsSatisfiedByTheExportedDataVersion()
    {
        // the viewer gates on spark_data_version >= 2
        (string Name, int Actual, int Expected)[] table = [("platform.spark_data_version", PlatformMetadata.SparkDataVersionFieldNumber, 7)];
        foreach (var (name, actual, expected) in table)
        {
            Assert.AreEqual(expected, actual, name);
        }

        var platform = SparkMetadataBuilders.BuildPlatform(new SparkEnvironment());
        Assert.AreEqual(2, platform.SparkDataVersion);
    }

    [TestMethod]
    public void SamplerExportSatisfiesTheWidgetInputContract()
    {
        var model = BuildModel();
        var environment = new SparkEnvironment { PlatformName = "test", ServerName = "srv" };
        var options = new SparkExportOptions(4000, ThreadSelection.All, [], ThreadGroupingKind.ByPool, false, -1, 0, 3, false, "c", "engine", null);

        var parsed = SamplerData.Parser.ParseFrom(SparkDataBuilders.BuildSampler(model, environment, options).ToByteArray());

        // Widgets.tsx dereferences disk, the cpu usages and the memory pools with `!` and MsptWidget reads mspt.last5M.min
        Assert.IsNotNull(parsed.Metadata.SystemStatistics.Disk, "system_statistics.disk must always be emitted");
        Assert.IsNotNull(parsed.Metadata.SystemStatistics.Cpu.ProcessUsage);
        Assert.IsNotNull(parsed.Metadata.SystemStatistics.Cpu.SystemUsage);
        Assert.IsNotNull(parsed.Metadata.SystemStatistics.Memory.Physical);
        Assert.IsNotNull(parsed.Metadata.SystemStatistics.Memory.Swap);
        Assert.IsNotNull(parsed.Metadata.PlatformStatistics.Memory.Heap);

        // statistics the host cannot supply must be omitted, not faked: an mspt skeleton crashes MsptWidget, a -1 sentinel renders "-1.00"
        Assert.IsNull(parsed.Metadata.PlatformStatistics.Mspt, "mspt is emitted only with real rolling averages");
        Assert.IsNull(parsed.Metadata.PlatformStatistics.Tps, "tps is emitted only when the host reported one");

        environment.TpsLast1M = 19.8;
        var withTps = SamplerData.Parser.ParseFrom(SparkDataBuilders.BuildSampler(model, environment, options).ToByteArray());
        Assert.AreEqual(19.8, withTps.Metadata.PlatformStatistics.Tps.Last5M, 0.001);
    }

    [TestMethod]
    public void DiskProbeReportsTheVolumeTheProcessWritesTo()
    {
        var environment = SparkEnvironment.From(NullGameAdapter.Instance, new DotSparkOptions());

        Assert.IsTrue(environment.DiskTotalBytes > 0, "the probe must find the volume the process writes to");
        Assert.IsTrue(environment.DiskUsedBytes >= 0);
        Assert.IsTrue(environment.DiskUsedBytes <= environment.DiskTotalBytes);
    }

    [TestMethod]
    public void SamplerExportPreservesTreeWindowsAndViewerInvariants()
    {
        var model = BuildModel();
        var environment = new SparkEnvironment { PlatformName = "test", ServerName = "srv" };
        var options = new SparkExportOptions(4000, ThreadSelection.All, [], ThreadGroupingKind.ByPool, false, -1, 0, 3, false, "c", "engine", null);

        var data = SparkDataBuilders.BuildSampler(model, environment, options);
        var parsed = SamplerData.Parser.ParseFrom(data.ToByteArray());

        Assert.AreEqual(3, parsed.Threads.Count);
        var expectedWindows = model.SnapshotWindows(out _);
        Assert.AreEqual(expectedWindows.Length, parsed.TimeWindows.Count);
        CollectionAssert.AreEqual(expectedWindows, parsed.TimeWindows.ToArray());

        // every window id the viewer may index must have statistics (RefineGraph indexes unguarded)
        foreach (var window in parsed.TimeWindows)
        {
            Assert.IsTrue(parsed.TimeWindowStatistics.ContainsKey(window), $"missing statistics for window {window}");
            Assert.IsTrue(parsed.TimeWindowStatistics[window].Duration > 0);
            Assert.IsTrue(parsed.TimeWindowStatistics[window].Ticks >= 0);
        }

        var expectedTotalMs = model.TotalMicros / 1000.0;
        double totalMs = 0;
        foreach (var thread in parsed.Threads)
        {
            Assert.AreEqual(parsed.TimeWindows.Count, thread.Times.Count, $"thread {thread.Name} times are not aligned to time_windows");
            Assert.IsTrue(thread.ChildrenRefs.Count > 0);
            Assert.IsTrue(thread.Children.Count > 0);

            // the viewer resolves childrenRefs against the thread's own flat node array
            foreach (var reference in thread.ChildrenRefs)
            {
                Assert.IsTrue(reference >= 0 && reference < thread.Children.Count, $"root ref {reference} out of range");
            }

            foreach (var node in thread.Children)
            {
                foreach (var reference in node.ChildrenRefs)
                {
                    Assert.IsTrue(reference >= 0 && reference < thread.Children.Count, $"child ref {reference} out of range");
                }
            }

            foreach (var time in thread.Times)
            {
                totalMs += time;
            }
        }

        Assert.AreEqual(expectedTotalMs, totalMs, expectedTotalMs * 0.001 + 0.001);

        // root frames of a thread must be the outermost frames of the inserted (leaf-first) stacks
        var serverThread = parsed.Threads.Single(t => t.Name.StartsWith("Server thread", StringComparison.Ordinal));
        var rootFrame = serverThread.Children[serverThread.ChildrenRefs[0]];
        Assert.AreEqual("Tick", rootFrame.MethodName);

        Assert.IsTrue(parsed.ClassSources.Count > 0);
        Assert.AreEqual("System.Private.CoreLib.dll", parsed.ClassSources["System.String"]);
    }

    [TestMethod]
    public void SamplerExportMarksAggregatorAndTickMetadata()
    {
        var model = BuildModel();
        var simple = SparkDataBuilders.BuildSampler(model, new SparkEnvironment(),
            new SparkExportOptions(4000, ThreadSelection.Default, [], ThreadGroupingKind.ByPool, false, -1, 0, 0, false, "", "engine", null));
        Assert.AreEqual(SamplerMetadata.Types.DataAggregator.Types.Type.Simple, simple.Metadata.DataAggregator.Type);
        Assert.AreEqual(ThreadGroupingKind.ByPool, (ThreadGroupingKind)(int)simple.Metadata.DataAggregator.ThreadGrouper);

        var ticked = SparkDataBuilders.BuildSampler(model, new SparkEnvironment(),
            new SparkExportOptions(4000, ThreadSelection.All, ["*"], ThreadGroupingKind.AsOne, true, 100, 4, 500, false, "", "engine", null));
        Assert.AreEqual(SamplerMetadata.Types.DataAggregator.Types.Type.Ticked, ticked.Metadata.DataAggregator.Type);
        Assert.AreEqual(100, ticked.Metadata.DataAggregator.TickLengthThreshold);
        Assert.AreEqual(4, ticked.Metadata.DataAggregator.NumberOfIncludedTicks);
        Assert.AreEqual(500, ticked.Metadata.NumberOfTicks);
        Assert.AreEqual(SamplerMetadata.Types.ThreadDumper.Types.Type.All, ticked.Metadata.ThreadDumper.Type);
    }

    [TestMethod]
    public void HeapAndHealthArtifactsCarryMetadataAndEntries()
    {
        var model = BuildModel();
        var environment = new SparkEnvironment { PlatformName = "bench", PlatformVersion = "1.0" };
        var heap = SparkDataBuilders.BuildHeap([("System.String", 12, 4096), ("System.Byte[]", 3, 512)], environment);

        Assert.AreEqual(2, heap.Entries.Count);
        Assert.AreEqual(1, heap.Entries[0].Order);
        Assert.AreEqual(4096, heap.Entries[0].Size);
        Assert.AreEqual("bench", heap.Metadata.PlatformMetadata.Name);
        Assert.AreEqual(2, heap.Metadata.PlatformMetadata.SparkDataVersion);

        var health = SparkDataBuilders.BuildHealth(model, environment, null);
        Assert.AreEqual(model.WindowStatistics.Count, health.TimeWindowStatistics.Count);
        Assert.AreEqual(2, health.Metadata.PlatformMetadata.SparkDataVersion);

        var reparsed = HeapData.Parser.ParseFrom(heap.ToByteArray());
        Assert.AreEqual("System.Byte[]", reparsed.Entries[1].Type);
    }

    [TestMethod]
    public void ByPoolGroupingMergesNumericSuffixes()
    {
        var grouper = new ThreadGrouper(ThreadGroupingKind.ByPool);
        Assert.AreEqual("ForkJoinPool-1-worker", grouper.Group("ForkJoinPool-1-worker-3"));
        Assert.AreEqual("Worker", grouper.Group("Worker #12"));
        Assert.AreEqual("Server thread", grouper.Group("Server thread"));
        var first = grouper.Group("Pool-1");
        var second = grouper.Group("Pool-2");
        Assert.AreEqual("Pool", first);
        Assert.AreEqual("Pool", second);
        Assert.AreEqual("Pool (x2)", grouper.Label(first));
    }

    [TestMethod]
    public void TickFilterAcceptsOnlyExceedingTicks()
    {
        var filter = new TickFilter(TimeSpan.FromMilliseconds(100));
        Assert.IsTrue(filter.Enabled);
        Assert.IsFalse(filter.Accept(UnixMs(1_000)));

        filter.OnTick(new TickRecord(1, Millis(20), UnixMs(2_000)));
        filter.OnTick(new TickRecord(2, Millis(300), UnixMs(3_000)));
        Assert.AreEqual(1, filter.IncludedTicks);
        Assert.IsFalse(filter.Accept(UnixMs(1_500)));
        Assert.IsTrue(filter.Accept(UnixMs(2_900)));
        Assert.IsFalse(filter.Accept(UnixMs(3_500)));
    }

    private static SampleModel BuildModel()
    {
        var model = new SampleModel(0);
        var startUnixMs = (long)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        var tick = new Frame("MyGame.dll", "MyGame.World", "Tick", "()V", 42, FrameCategory.Managed);
        var update = new Frame("MyGame.dll", "MyGame.World", "UpdateEntities", "()V", 88, FrameCategory.Managed);
        var concat = new Frame("System.Private.CoreLib.dll", "System.String", "Concat", "(S,S)", -1, FrameCategory.Managed);
        var native = new Frame(string.Empty, string.Empty, "memcpy", null, -1, FrameCategory.Native);

        // leaf-first stacks
        model.AddSample("Server thread", [concat, update, tick], startUnixMs, 4_000);
        model.AddSample("Server thread", [native, concat, update, tick], startUnixMs + 10, 4_000);
        model.AddSample("Server thread", [concat, update, tick], startUnixMs + 70_000, 4_000);
        model.AddSample("Worker-3", [native, update], startUnixMs + 70_010, 4_000);
        model.AddSample("Worker-7", [native, update], startUnixMs + 70_020, 4_000);
        model.SetBounds(startUnixMs, startUnixMs + 120_000);

        foreach (var window in model.SnapshotWindows(out _))
        {
            model.GetOrAddWindowStatistics(window).Ticks = 20;
        }

        return model;
    }
}
