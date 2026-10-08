using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

[assembly: InternalsVisibleTo("DotSpark.Tests")]

namespace DotSpark.Collection;

// Machine-wide memory/CPU facts (Linux /proc, Windows kernel32); any failure yields zeros.
// Inside a container /proc/meminfo reports host totals, so a cgroup memory limit narrows
// the scope to the container (docker stats reads the same files).
public static partial class HostProbe
{
    private const long BytesPerKb = 1024;

    // /proc/stat reports jiffies; USER_HZ is fixed at 100 on Linux.
    private const long JiffiesPerSecond = 100;

    // FILETIME counts 100 ns intervals.
    private const long FiletimeTicksPerMs = 10_000;

    private const string CgroupV2MemoryMax = "/sys/fs/cgroup/memory.max";
    private const string CgroupV2MemoryCurrent = "/sys/fs/cgroup/memory.current";
    private const string CgroupV2MemorySwapCurrent = "/sys/fs/cgroup/memory.swap.current";
    private const string CgroupV1MemoryLimit = "/sys/fs/cgroup/memory/memory.limit_in_bytes";
    private const string CgroupV1MemoryUsage = "/sys/fs/cgroup/memory/memory.usage_in_bytes";

    public static MemoryFacts ReadMemory()
    {
        try
        {
            if (OperatingSystem.IsLinux())
                return ApplyCgroupMemory(ParseMemInfo(File.ReadAllText("/proc/meminfo")));
            if (OperatingSystem.IsWindows() && TryReadWindowsMemory(out var status))
                return FromWindowsMemory(status);
        }
        catch (Exception)
        {
        }

        return default;
    }

    public static CpuSample ReadCpu(int pid = 0)
    {
        try
        {
            if (OperatingSystem.IsLinux())
                return ParseProcStat(File.ReadAllText("/proc/stat"), ProcessMs(pid));
            if (OperatingSystem.IsWindows() && TryReadWindowsCpu(out var idleTicks, out var totalTicks))
                return new CpuSample(idleTicks / FiletimeTicksPerMs, totalTicks / FiletimeTicksPerMs, ProcessMs(pid));
        }
        catch (Exception)
        {
        }

        return default;
    }

    // Physical used is MemTotal - MemAvailable, swap used is SwapTotal - SwapFree.
    internal static MemoryFacts ParseMemInfo(string text)
    {
        long totalKb = 0;
        long availableKb = -1;
        long swapTotalKb = 0;
        long swapFreeKb = -1;

        foreach (var line in text.Split('\n'))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0)
                continue;

            var value = line.AsSpan(colon + 1);
            switch (line.AsSpan(0, colon))
            {
                case "MemTotal":
                    if (TryReadLeadingNumber(value, out var total))
                        totalKb = total;
                    break;
                case "MemAvailable":
                    if (TryReadLeadingNumber(value, out var available))
                        availableKb = available;
                    break;
                case "SwapTotal":
                    if (TryReadLeadingNumber(value, out var swapTotal))
                        swapTotalKb = swapTotal;
                    break;
                case "SwapFree":
                    if (TryReadLeadingNumber(value, out var swapFree))
                        swapFreeKb = swapFree;
                    break;
            }
        }

        if (totalKb <= 0 || availableKb < 0)
            return default;

        var physicalUsed = (totalKb > availableKb ? totalKb - availableKb : 0) * BytesPerKb;
        var swapUsed = swapFreeKb >= 0 && swapTotalKb > swapFreeKb ? (swapTotalKb - swapFreeKb) * BytesPerKb : 0;
        return new MemoryFacts(physicalUsed, totalKb * BytesPerKb, swapUsed, swapTotalKb * BytesPerKb);
    }

    // A numeric limit below host total means this process runs capped; "max" (v2) or a
    // host-sized value (v1) means uncapped and the meminfo numbers already describe us.
    internal static MemoryFacts ApplyCgroupMemory(MemoryFacts host)
    {
        try
        {
            return ResolveCgroupMemory(
                host,
                ReadText(CgroupV2MemoryMax) ?? ReadText(CgroupV1MemoryLimit),
                ReadText(CgroupV2MemoryCurrent),
                ReadText(CgroupV1MemoryUsage),
                ReadText(CgroupV2MemorySwapCurrent));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return host;
        }
    }

    internal static MemoryFacts ResolveCgroupMemory(
        MemoryFacts host, string? maxText, string? currentText, string? usageText, string? swapText)
    {
        if (TryParseBytes(maxText) is not { } limit || limit <= 0 || limit >= host.PhysicalTotalBytes)
            return host;

        var used = TryParseBytes(currentText) ?? TryParseBytes(usageText);
        if (used is null)
            return host;

        return host with
        {
            PhysicalUsedBytes = used.Value,
            PhysicalTotalBytes = limit,
            SwapUsedBytes = TryParseBytes(swapText) ?? 0,
        };
    }

    private static string? ReadText(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static long? TryParseBytes(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        text = text.Trim();
        var end = 0;
        while (end < text.Length && char.IsAsciiDigit(text[end]))
            end++;

        return end == text.Length
            && long.TryParse(text.AsSpan(0, end), NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;
    }

    // Aggregate cpu line of /proc/stat: idle is idle + iowait; guest/guest_nice are already
    // counted in user/nice and excluded.
    internal static CpuSample ParseProcStat(string text, long processMs)
    {
        foreach (var line in text.Split('\n'))
        {
            if (!line.StartsWith("cpu ", StringComparison.Ordinal))
                continue;

            var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 9)
                return default;

            long total = 0;
            long idle = 0;
            for (var i = 1; i <= 8; i++)
            {
                if (!long.TryParse(fields[i], NumberStyles.None, CultureInfo.InvariantCulture, out var value))
                    return default;
                total += value;
                if (i == 4 || i == 5)
                    idle += value;
            }

            return new CpuSample(idle * 1000 / JiffiesPerSecond, total * 1000 / JiffiesPerSecond, processMs);
        }

        return default;
    }

    private static long ProcessMs(int pid)
    {
        try
        {
            if (pid == 0 || pid == Environment.ProcessId)
            {
                using var self = Process.GetCurrentProcess();
                return (long)self.TotalProcessorTime.TotalMilliseconds;
            }

            using var target = Process.GetProcessById(pid);
            return (long)target.TotalProcessorTime.TotalMilliseconds;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return 0;
        }
    }

    private static bool TryReadLeadingNumber(ReadOnlySpan<char> text, out long value)
    {
        value = 0;
        var start = 0;
        while (start < text.Length && char.IsWhiteSpace(text[start]))
            start++;

        var end = start;
        while (end < text.Length && char.IsAsciiDigit(text[end]))
            end++;

        return end > start &&
            long.TryParse(text[start..end], NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    private static bool TryReadWindowsMemory(out MemoryStatusEx status)
    {
        status = default;
        status.Length = (uint)Marshal.SizeOf<MemoryStatusEx>();
        return GlobalMemoryStatusEx(ref status);
    }

    // Windows has no swap counter: GlobalMemoryStatusEx reports only the commit limit, so swap
    // total and used are derived by subtracting physical.
    private static MemoryFacts FromWindowsMemory(in MemoryStatusEx status)
    {
        var physicalTotal = Saturate(status.TotalPhys);
        var physicalUsed = Saturate(Difference(status.TotalPhys, status.AvailPhys));
        var inUse = Difference(status.TotalPageFile, status.AvailPageFile);
        var swapTotal = Saturate(Difference(status.TotalPageFile, status.TotalPhys));
        var swapUsed = Saturate(inUse > (ulong)physicalUsed ? inUse - (ulong)physicalUsed : 0);
        return new MemoryFacts(physicalUsed, physicalTotal, swapUsed, swapTotal);
    }

    private static bool TryReadWindowsCpu(out long idleTicks, out long totalTicks)
    {
        idleTicks = 0;
        totalTicks = 0;
        if (!GetSystemTimes(out var idle, out var kernel, out var user))
            return false;

        // Kernel time already includes idle time, so total = kernel + user.
        idleTicks = idle;
        totalTicks = kernel + user;
        return true;
    }

    private static ulong Difference(ulong minuend, ulong subtrahend) => minuend > subtrahend ? minuend - subtrahend : 0;

    private static long Saturate(ulong value) => value > long.MaxValue ? long.MaxValue : (long)value;

    [StructLayout(LayoutKind.Sequential)]
    internal struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetSystemTimes(out long idleTime, out long kernelTime, out long userTime);
}
