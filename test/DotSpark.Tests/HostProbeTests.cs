using System.Diagnostics;
using DotSpark.Collection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DotSpark.Tests;

[TestClass]
public class HostProbeTests
{
    private const long Kb = 1024;

    [TestMethod]
    public void ReadMemoryReportsThisMachinesPhysicalAndSwap()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("These assertions describe /proc/meminfo; the bench host is Linux.");
        }

        var memory = HostProbe.ReadMemory();

        Assert.IsTrue(memory.PhysicalTotalBytes > 0, "physical total must be a real machine reading");
        Assert.IsTrue(memory.PhysicalUsedBytes >= 0, $"used {memory.PhysicalUsedBytes} must not be negative");
        Assert.IsTrue(
            memory.PhysicalUsedBytes <= memory.PhysicalTotalBytes,
            $"used {memory.PhysicalUsedBytes} exceeds total {memory.PhysicalTotalBytes}");
        Assert.IsTrue(memory.SwapTotalBytes >= 0, "swap total must not be negative");
        Assert.IsTrue(
            memory.SwapUsedBytes <= memory.SwapTotalBytes,
            $"swap used {memory.SwapUsedBytes} exceeds swap total {memory.SwapTotalBytes}");

        // TotalAvailableMemoryBytes is the GC heap limit (physical RAM, or the cgroup limit it sits inside); a bytes/kB mix-up is 1024x and the factor-of-four bound still catches it.
        var availableToGc = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        Assert.IsTrue(availableToGc > 0, "GC must report a non-zero memory limit");
        Assert.IsTrue(
            memory.PhysicalTotalBytes <= availableToGc * 4 && memory.PhysicalTotalBytes * 4 >= availableToGc,
            $"physical total {memory.PhysicalTotalBytes} is not within a factor of 4 of GC's {availableToGc}");
    }

    [TestMethod]
    public void ParseMemInfoConvertsKilobytesToBytes()
    {
        const string meminfo =
            "MemTotal:       16000000 kB\n" +
            "MemFree:         2000000 kB\n" +
            "MemAvailable:    6000000 kB\n" +
            "Buffers:          500000 kB\n" +
            "SwapTotal:       2000000 kB\n" +
            "SwapFree:        1500000 kB\n";

        var memory = HostProbe.ParseMemInfo(meminfo);

        Assert.AreEqual(10_000_000L * Kb, memory.PhysicalUsedBytes, "used = (MemTotal - MemAvailable) kB");
        Assert.AreEqual(16_000_000L * Kb, memory.PhysicalTotalBytes, "MemTotal is kB");
        Assert.AreEqual(500_000L * Kb, memory.SwapUsedBytes, "swap used = SwapTotal - SwapFree");
        Assert.AreEqual(2_000_000L * Kb, memory.SwapTotalBytes, "SwapTotal is kB");
    }

    [TestMethod]
    public void ParseMemInfoRejectsGarbage()
    {
        Assert.AreEqual(default(MemoryFacts), HostProbe.ParseMemInfo(string.Empty));
        Assert.AreEqual(default(MemoryFacts), HostProbe.ParseMemInfo("this is not /proc/meminfo\nat all\n"));
        Assert.AreEqual(default(MemoryFacts), HostProbe.ParseMemInfo("MemTotal: notanumber kB\nMemAvailable: 5 kB\n"));
    }

    [TestMethod]
    public void ParseProcStatConvertsJiffiesToMilliseconds()
    {
        const string stat =
            "cpu  100 20 30 400 50 5 6 7 0 0\n" +
            "cpu0 50 10 15 200 25 2 3 3 0 0\n" +
            "intr 12345 0 0\n";

        var sample = HostProbe.ParseProcStat(stat, processMs: 1234);

        // jiffies are 10 ms at 100 Hz: idle + iowait = 450 jiffies, the eight counters sum to 618.
        Assert.AreEqual(4500L, sample.IdleMs, "idle is idle + iowait");
        Assert.AreEqual(6180L, sample.TotalMs, "total sums the eight counters, guest excluded");
        Assert.AreEqual(1234L, sample.ProcessMs, "the process counter is passed through unchanged");
    }

    [TestMethod]
    public void ParseProcStatRejectsGarbage()
    {
        Assert.AreEqual(default(CpuSample), HostProbe.ParseProcStat(string.Empty, 7));
        Assert.AreEqual(default(CpuSample), HostProbe.ParseProcStat("no cpu line here\ncpu0 1 2 3\n", 7));
        Assert.AreEqual(default(CpuSample), HostProbe.ParseProcStat("cpu  1 2 3 4\n", 7), "too few counters");
        Assert.AreEqual(default(CpuSample), HostProbe.ParseProcStat("cpu  a b c d e f g h\n", 7));
    }

    [TestMethod]
    public void CgroupLimitNarrowsMemoryToTheContainer()
    {
        var host = new MemoryFacts(6_000_000_000, 8_000_000_000, 0, 0);

        var limited = HostProbe.ResolveCgroupMemory(host, "2147483648\n", "1073741824\n", null, "12345\n");
        Assert.AreEqual(2147483648L, limited.PhysicalTotalBytes);
        Assert.AreEqual(1073741824L, limited.PhysicalUsedBytes);
        Assert.AreEqual(12345L, limited.SwapUsedBytes);

        Assert.AreEqual(host, HostProbe.ResolveCgroupMemory(host, "max\n", "1073741824\n", null, null),
            "an uncapped v2 hierarchy keeps the meminfo numbers");
        Assert.AreEqual(host, HostProbe.ResolveCgroupMemory(host, "9223372036854771712\n", "1073741824\n", null, null),
            "an uncapped v1 hierarchy keeps the meminfo numbers");
    }

    [TestMethod]
    public void CgroupV1UsageAppliesLikeV2Current()
    {
        var host = new MemoryFacts(6_000_000_000, 8_000_000_000, 1, 2);
        var resolved = HostProbe.ResolveCgroupMemory(host, "2147483648\n", null, "536870912\n", null);
        Assert.AreEqual(2147483648L, resolved.PhysicalTotalBytes);
        Assert.AreEqual(536870912L, resolved.PhysicalUsedBytes);
        Assert.AreEqual(0L, resolved.SwapUsedBytes, "no swap file, no swap usage");
        Assert.AreEqual(2L, resolved.SwapTotalBytes, "swap capacity stays host-scoped");
    }

    [TestMethod]
    public void CgroupGarbageFallsBackToHostNumbers()
    {
        var host = new MemoryFacts(6_000_000_000, 8_000_000_000, 1, 2);

        Assert.AreEqual(host, HostProbe.ResolveCgroupMemory(host, null, null, null, null));
        Assert.AreEqual(host, HostProbe.ResolveCgroupMemory(host, "garbage\n", "100\n", null, null));
        Assert.AreEqual(host, HostProbe.ResolveCgroupMemory(host, "2147483648\n", null, null, null),
            "a limit without a readable usage keeps the meminfo numbers");
        Assert.AreEqual(host, HostProbe.ResolveCgroupMemory(host, "9000000000\n", "100\n", null, null),
            "a limit above host total is not a limit");
    }

    [TestMethod]
    public void CpuCountersAreWellFormedAndAdvanceWhileBusy()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Machine CPU probes only exist on Linux and Windows.");
        }

        var before = HostProbe.ReadCpu();
        Assert.IsTrue(before.TotalMs > before.IdleMs, $"total {before.TotalMs} must exceed idle {before.IdleMs}");
        Assert.IsTrue(before.IdleMs >= 0, "idle must not be negative");
        Assert.IsTrue(before.ProcessMs >= 0, "process CPU must not be negative");

        // process-time accounting ticks at ~10 ms, so burn CPU in bounded attempts: the counter cannot stay still while we spin.
        var advanced = false;
        for (var attempt = 0; attempt < 3 && !advanced; attempt++)
        {
            BusyWait(40);
            var after = HostProbe.ReadCpu();

            Assert.IsTrue(after.TotalMs >= before.TotalMs, "the total counter must not go backwards");
            Assert.IsTrue(after.IdleMs >= before.IdleMs, "the idle counter must not go backwards");
            Assert.IsTrue(after.ProcessMs >= before.ProcessMs, "the process counter must not go backwards");
            Assert.IsTrue(after.TotalMs > after.IdleMs, $"total {after.TotalMs} must exceed idle {after.IdleMs}");

            advanced = after.TotalMs > before.TotalMs || after.ProcessMs > before.ProcessMs;
            before = after;
        }

        Assert.IsTrue(advanced, "a 40 ms busy loop must move either the machine or the process CPU counter");
    }

    private static void BusyWait(int milliseconds)
    {
        var until = Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * (milliseconds / 1000.0));
        var accumulator = 0.0;
        while (Stopwatch.GetTimestamp() < until)
        {
            accumulator += Math.Sqrt(accumulator + 1);
        }

        GC.KeepAlive(accumulator);
    }
}
