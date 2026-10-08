using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Havok;
using Sandbox;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.World;
using VRage.Game.Components;
using VRage.Network;
using VRage.Plugins;

namespace DotSpark.Se;

// Game-thread only: every hook below fires on the update thread into the carrier's accumulators.
internal static class SeTimelinePatches
{
    private const string HarmonyId = "dotspark.se.timeline";
    private const int SlotComponent = 0;
    private const int SlotReplication = 1;
    internal const int SlotPlugin = 2;

    private static Harmony? _harmony;
    internal static SePhaseTimeline? Timeline;

    internal static readonly (Type Type, string Name, int Slot)[] DispatchSites =
    [
        (typeof(MySessionComponentBase), nameof(MySessionComponentBase.UpdateBeforeSimulation), SlotComponent),
        (typeof(MyReplicationLayer), nameof(MyReplicationLayer.Simulate), SlotReplication),
        (typeof(MySessionComponentBase), nameof(MySessionComponentBase.Simulate), SlotComponent),
        (typeof(MySessionComponentBase), nameof(MySessionComponentBase.UpdateAfterSimulation), SlotComponent),
    ];

    internal static void Apply(SePhaseTimeline timeline)
    {
        // OnSessionReady refires on every session load: unpatch first, or prefixes stack
        // (spans counted twice) and transpilers nest inside their own output.
        Remove();
        Timeline = timeline;
        var harmony = new Harmony(HarmonyId);
        _harmony = harmony;
        Harmony.DEBUG = true;

        harmony.PatchAll(typeof(SeTimelinePatches).Assembly);
        
        Harmony.DEBUG = false;
    }

    internal static void Remove()
    {
        _harmony?.UnpatchAll(HarmonyId);
        _harmony = null;
        Timeline = null;
    }

    // Wraps every listed call site with Enter/Exit timing. Shared by both transpilers so the
    // instruction order is defined once: prologue, original call, epilogue.
    internal static IEnumerable<CodeInstruction> WrapCallSites(
        IEnumerable<CodeInstruction> instructions, ILGenerator generator, IReadOnlyList<(MethodInfo Method, int Slot)> sites)
    {
        var item = generator.DeclareLocal(typeof(object));
        var start = generator.DeclareLocal(typeof(long));
        var enter = AccessTools.Method(typeof(SeTimelinePatches), nameof(Enter));
        var exit = AccessTools.Method(typeof(SeTimelinePatches), nameof(Exit));
        var matcher = new CodeMatcher(instructions, generator);
        foreach (var (method, slot) in sites)
        {
            var wrapped = 0;
            matcher.Start();
            while (matcher.MatchStartForward(CodeMatch.Calls(method)).IsValid)
            {
                WrapCallSite(matcher, item, start, enter, exit, slot);
                wrapped++;
            }

            if (wrapped == 0)
                throw new InvalidOperationException($"call site not found: {method.DeclaringType?.Name}.{method.Name}");
        }

        return matcher.InstructionEnumeration();
    }

    private static void WrapCallSite(
        CodeMatcher matcher, LocalBuilder item, LocalBuilder start, MethodInfo enter, MethodInfo exit, int slot)
    {
        // Branch targets must land on the timing prologue, not skip it.
        var call = matcher.Instruction;
        var head = new CodeInstruction(OpCodes.Dup);
        head.labels.AddRange(call.labels);
        call.labels.Clear();
        CodeInstruction[] prologue =
        [
            head,
            new CodeInstruction(OpCodes.Stloc, item),
            new CodeInstruction(OpCodes.Ldloc, item),
            new CodeInstruction(OpCodes.Call, enter),
            new CodeInstruction(OpCodes.Stloc, start),
        ];
        matcher.Insert(prologue);
        // Past the prologue and the original call: the epilogue runs after it returns.
        matcher.Advance(prologue.Length + 1);
        matcher.Insert(
            new CodeInstruction(OpCodes.Ldloc, item),
            new CodeInstruction(OpCodes.Ldc_I4, slot),
            new CodeInstruction(OpCodes.Ldloc, start),
            new CodeInstruction(OpCodes.Call, exit));
    }

    private static long Enter(object? _) => Stopwatch.GetTimestamp();

    private static void Exit(object? item, int slot, long start)
    {
        var elapsed = Stopwatch.GetTimestamp() - start;
        if (slot == SlotReplication)
        {
            Timeline?.AddReplication(elapsed);
            return;
        }
        if (item is null) return;
        
        if (slot == SlotPlugin)
            Timeline?.AddPlugin(item.ToString()!, elapsed);
        else
            Timeline?.AddComponent(item.GetType().AssemblyQualifiedName ?? item.ToString()!, elapsed);
    }
}

[HarmonyPatch(typeof(MySandboxGame), "Update")]
internal class TimelinePluginsPatch
{
    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
    {
        var update = AccessTools.DeclaredMethod(typeof(IPlugin), nameof(IPlugin.Update))
                     ?? throw new MissingMethodException(typeof(IPlugin).FullName, nameof(IPlugin.Update));

        return SeTimelinePatches.WrapCallSites(instructions, generator, [(update, SeTimelinePatches.SlotPlugin)]);
    }
}

[HarmonyPatch(typeof(MySession), nameof(MySession.UpdateComponents))]
internal class TimelineUpdateComponentsPatch
{
    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
    {
        var sites = new List<(MethodInfo Method, int Slot)>(SeTimelinePatches.DispatchSites.Length);
        foreach (var (type, name, slot) in SeTimelinePatches.DispatchSites)
            sites.Add((AccessTools.DeclaredMethod(type, name) ?? throw new MissingMethodException(type.FullName, name), slot));

        return SeTimelinePatches.WrapCallSites(instructions, generator, sites);
    }
    
    private static void Prefix(out long __state) => __state = Stopwatch.GetTimestamp();

    private static void Finalizer(long __state) =>
        SeTimelinePatches.Timeline?.AddDispatch(Stopwatch.GetTimestamp() - __state);
}

[HarmonyPatch(typeof(HkJobThreadPool), nameof(HkJobThreadPool.WaitForCompletion))]
internal class TimelineWaitPatch
{
    private static void Prefix(out long __state) => __state = Stopwatch.GetTimestamp();

    private static void Finalizer(long __state) =>
        SeTimelinePatches.Timeline?.AddWait(Stopwatch.GetTimestamp() - __state);
}

[HarmonyPatch(typeof(MyProgrammableBlock), "RunSandboxedProgramAction")]
internal class TimelineScriptPatch
{
    private static void Prefix(out long __state) => __state = Stopwatch.GetTimestamp();

    private static void Finalizer(MyProgrammableBlock __instance, long __state) =>
        SeTimelinePatches.Timeline?.AddScript($"{__instance.CustomName} ({__instance.EntityId})",
            Stopwatch.GetTimestamp() - __state);
}