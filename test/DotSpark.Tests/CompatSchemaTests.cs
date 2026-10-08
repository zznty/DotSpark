using System.Reflection;
using DotSpark.Game;
using DotSpark.Sampling;
using DotSpark.Spark;
using DotSpark.Spark.Proto;
using Google.Protobuf;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Compat = DotSpark.Spark.Compat;

namespace DotSpark.Tests;

/// <summary>Proto/compat is the frozen upstream field set and Proto/ext only appends; these tests fail if a shared field number moves or the append order breaks.</summary>
[TestClass]
public class CompatSchemaTests
{
    private static DateTimeOffset UnixMs(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms);
    private static TimeSpan Millis(double ms) => TimeSpan.FromMilliseconds(ms);

    [TestMethod]
    public void SharedMessagesKeepIdenticalFieldNumbers()
    {
        var extended = typeof(SamplerData).Assembly;
        var compared = 0;

        foreach (var compatType in typeof(Compat.SamplerData).Assembly.GetTypes()
                     .Where(t => t.Namespace == "DotSpark.Spark.Compat" && t.IsClass && !t.IsAbstract && !t.IsNested && !t.Name.Contains('<'))
                     .Concat(NestedTypesOf(typeof(Compat.SamplerData).Assembly, "DotSpark.Spark.Compat")))
        {
            var extType = extended.GetType($"DotSpark.Spark.Proto.{ReflectedName(compatType)}", throwOnError: false);
            if (extType is null)
            {
                Assert.Fail($"extended schema is missing {ReflectedName(compatType)}, which the compat schema declares");
            }

            foreach (var field in compatType.GetFields(BindingFlags.Public | BindingFlags.Static)
                         .Where(f => f.IsLiteral && f.FieldType == typeof(int) && f.Name.EndsWith("FieldNumber", StringComparison.Ordinal)))
            {
                var extendedField = extType.GetField(field.Name, BindingFlags.Public | BindingFlags.Static);
                Assert.IsNotNull(extendedField, $"{extType.Name}.{field.Name} is missing from the extended schema");
                Assert.AreEqual(field.GetRawConstantValue(), extendedField!.GetRawConstantValue(), $"{extType.Name}.{field.Name}");
                compared++;
            }
        }

        Assert.IsTrue(compared >= 60, $"expected the compat schema to pin the full field set, compared only {compared}");
    }

    [TestMethod]
    public void ExtendedSchemaOnlyAppendsFields()
    {
        (string Name, int Actual, int Expected)[] table =
        [
            ("ext.SamplerData.tick_timeline", SamplerData.TickTimelineFieldNumber, 9),
            ("compat.SamplerData.channel_info", Compat.SamplerData.ChannelInfoFieldNumber, 8)
        ];
        foreach (var (name, actual, expected) in table)
        {
            Assert.AreEqual(expected, actual, name);
        }

        Assert.IsNull(typeof(Compat.SamplerData).GetProperty("TickTimeline"), "the compat schema must never gain the extension");

        foreach (var (name, number) in new[]
                 {
                     (nameof(SamplerData.MetadataFieldNumber), SamplerData.MetadataFieldNumber),
                     (nameof(SamplerData.ThreadsFieldNumber), SamplerData.ThreadsFieldNumber),
                     (nameof(SamplerData.TimeWindowsFieldNumber), SamplerData.TimeWindowsFieldNumber),
                     (nameof(SamplerData.TimeWindowStatisticsFieldNumber), SamplerData.TimeWindowStatisticsFieldNumber),
                     (nameof(SamplerData.ChannelInfoFieldNumber), SamplerData.ChannelInfoFieldNumber)
                 })
        {
            Assert.AreEqual(
                (int)typeof(Compat.SamplerData).GetField(name)!.GetRawConstantValue()!,
                number,
                name);
        }
    }

    [TestMethod]
    public void UpstreamParserProjectionIsIdenticalWithAndWithoutTheTimeline()
    {
        var without = BuildPayload(withTimeline: false);
        var with = BuildPayload(withTimeline: true);

        var withoutBytes = without.ToByteArray();
        var withBytes = with.ToByteArray();
        Assert.IsTrue(withBytes.Length > withoutBytes.Length, "the timeline must add bytes");
        CollectionAssert.AreEqual(
            withoutBytes,
            withBytes.Take(withoutBytes.Length).ToArray(),
            "the extension must be appended after every upstream field");

        var compatWith = Compat.SamplerData.Parser.ParseFrom(withBytes);
        var compatWithout = Compat.SamplerData.Parser.ParseFrom(withoutBytes);
        // the upstream parser preserves unknown fields, so compare the known projection, not the raw message
        CollectionAssert.AreEqual(
            compatWithout.ToByteArray(),
            Projection(compatWith).ToByteArray(),
            "the known projection must be byte-identical when the extension is stripped");
        Assert.IsTrue(compatWith.TimeWindows.Count > 0);
        Assert.IsTrue(compatWith.Threads.Count > 0);
        Assert.IsTrue(compatWith.ClassSources.Count > 0);
    }

    private static readonly long StartUnixMs = (long)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private static Compat.SamplerData Projection(Compat.SamplerData parsed)
    {
        var projection = new Compat.SamplerData
        {
            Metadata = parsed.Metadata?.Clone(),
            ChannelInfo = parsed.ChannelInfo?.Clone()
        };

        projection.Threads.AddRange(parsed.Threads.Select(static t => t.Clone()));
        projection.TimeWindows.AddRange(parsed.TimeWindows);
        foreach (var (window, stats) in parsed.TimeWindowStatistics)
        {
            projection.TimeWindowStatistics[window] = stats.Clone();
        }

        foreach (var (key, value) in parsed.ClassSources)
        {
            projection.ClassSources[key] = value;
        }

        foreach (var (key, value) in parsed.MethodSources)
        {
            projection.MethodSources[key] = value;
        }

        foreach (var (key, value) in parsed.LineSources)
        {
            projection.LineSources[key] = value;
        }

        return projection;
    }

    private static SamplerData BuildPayload(bool withTimeline)
    {
        var model = new SampleModel(0);
        var startUnixMs = StartUnixMs;
        var tick = new Frame("game.dll", "Game.World", "Tick", "()V", 10, FrameCategory.Managed);
        var inner = new Frame("game.dll", "Game.Physics", "Step", "()V", 20, FrameCategory.Managed);
        model.AddSample("Server thread", [inner, tick], startUnixMs, 4_000);
        model.AddSample("Server thread", [inner, tick], startUnixMs + 60_000, 4_000);
        model.SetBounds(startUnixMs, startUnixMs + 120_000);

        TickTimeline? timeline = null;
        if (withTimeline)
        {
            var timelineModel = new TickTimelineModel(64);
            timelineModel.RegisterPhases([
                new PhaseDefinition("Update", null, PhaseKind.Instrumented, 0, "#4E9BE6"),
                new PhaseDefinition("Physics", "Update", PhaseKind.Instrumented, 1, "#E271D5")
            ]);
            timelineModel.AddBand(UnixMs(startUnixMs + 5), UnixMs(startUnixMs + 8), "gc_pause", PhaseKind.ProfilerEvent);
            timelineModel.AddTick(new TickPhaseSample(1, UnixMs(startUnixMs + 20), Millis(20), [("Update", Millis(8)), ("Update/Physics", Millis(5))], []));
            timeline = timelineModel.Build();
        }

        return SparkDataBuilders.BuildSampler(
            model,
            new SparkEnvironment { PlatformName = "test" },
            new SparkExportOptions(4000, ThreadSelection.All, [], ThreadGroupingKind.ByPool, false, -1, 0, 0, false, "", "engine", null),
            timeline);
    }

    private static IEnumerable<Type> NestedTypesOf(Assembly assembly, string @namespace)
    {
        foreach (var type in assembly.GetTypes().Where(t => t.Namespace == @namespace))
        {
            foreach (var nested in Nested(type))
            {
                yield return nested;
                foreach (var deeper in Nested(nested))
                {
                    yield return deeper;
                }
            }
        }

    }

    private static IEnumerable<Type> Nested(Type type) => type.GetNestedTypes(BindingFlags.Public)
        .Where(t => !t.Name.Contains('<') && !t.Name.Contains('$'));

    /// <summary>Reflection name of a (possibly nested) type: `Outer+Inner`.</summary>
    private static string ReflectedName(Type type)
    {
        var name = type.Name;
        for (var declaring = type.DeclaringType; declaring is not null; declaring = declaring.DeclaringType)
        {
            name = declaring.Name + "+" + name;
        }

        return name;
    }
}
