using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

[assembly: InternalsVisibleTo("DotSpark.Tests")]

namespace DotSpark.Collection;

/// <summary>Machine-wide memory/CPU facts (Linux <c>/proc</c>, Windows <c>kernel32</c>); any failure yields zeros —
/// a probe never kills a profiling run, and zero means "unknown" to the widgets.</summary>
public static partial class HostProbe
{
    private const long BytesPerKb = 1024;

    /// <summary><c>/proc/stat</c> reports jiffies; <c>USER_HZ</c> is fixed at 100 on Linux.</summary>
    private const long JiffiesPerSecond = 100;

    /// <summary>FILETIME counts 100 ns intervals.</summary>
    private const long FiletimeTicksPerMs = 10_000;

    public static MemoryFacts ReadMemory()
    {
        try
        {
            if (OperatingSystem.IsLinux())
            {
                return ParseMemInfo(File.ReadAllText("/proc/meminfo"));
            }

            if (OperatingSystem.IsWindows() && TryReadWindowsMemory(out var status))
            {
                return FromWindowsMemory(status);
            }
        }
        catch (Exception)
        {
            // Best effort by contract: report "unknown" rather than throwing.
        }

        return default;
    }

    /// <summary>Cumulative CPU counters over a known span; callers diff two samples. Idle and total are
    /// machine-wide (all cores), while <c>ProcessMs</c> is this process's own CPU time.</summary>
    public static CpuSample ReadCpu(int pid = 0)
    {
        try
        {
            if (OperatingSystem.IsLinux())
            {
                var processMs = ProcessMs(pid);
                return ParseProcStat(File.ReadAllText("/proc/stat"), processMs);
            }

            if (OperatingSystem.IsWindows() &&
                TryReadWindowsCpu(out var idleTicks, out var totalTicks))
            {
                return new CpuSample(idleTicks / FiletimeTicksPerMs, totalTicks / FiletimeTicksPerMs, ProcessMs(pid));
            }
        }
        catch (Exception)
        {
        }

        return default;
    }

    /// <summary>Parses <c>/proc/meminfo</c>: physical used is <c>MemTotal - MemAvailable</c> (kdump/balloon-aware,
    /// unlike <c>MemFree</c>), swap used is <c>SwapTotal - SwapFree</c>.</summary>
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
            {
                continue;
            }

            var value = line.AsSpan(colon + 1);
            switch (line.AsSpan(0, colon))
            {
                case "MemTotal":
                    if (TryReadLeadingNumber(value, out var total))
                    {
                        totalKb = total;
                    }

                    break;
                case "MemAvailable":
                    if (TryReadLeadingNumber(value, out var available))
                    {
                        availableKb = available;
                    }

                    break;
                case "SwapTotal":
                    if (TryReadLeadingNumber(value, out var swapTotal))
                    {
                        swapTotalKb = swapTotal;
                    }

                    break;
                case "SwapFree":
                    if (TryReadLeadingNumber(value, out var swapFree))
                    {
                        swapFreeKb = swapFree;
                    }

                    break;
            }
        }

        if (totalKb <= 0 || availableKb < 0)
        {
            return default;
        }

        var physicalUsed = (totalKb > availableKb ? totalKb - availableKb : 0) * BytesPerKb;
        var swapUsed = swapFreeKb >= 0 && swapTotalKb > swapFreeKb ? (swapTotalKb - swapFreeKb) * BytesPerKb : 0;
        return new MemoryFacts(physicalUsed, totalKb * BytesPerKb, swapUsed, swapTotalKb * BytesPerKb);
    }

    /// <summary>Aggregate <c>cpu</c> line of <c>/proc/stat</c>: idle is <c>idle + iowait</c>;
    /// <c>guest</c>/<c>guest_nice</c> are excluded because they are already counted in user/nice.</summary>
    internal static CpuSample ParseProcStat(string text, long processMs)
    {
        foreach (var line in text.Split('\n'))
        {
            if (!line.StartsWith("cpu ", StringComparison.Ordinal))
            {
                continue;
            }

            var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 9)
            {
                return default;
            }

            long total = 0;
            long idle = 0;
            for (var i = 1; i <= 8; i++)
            {
                if (!long.TryParse(fields[i], NumberStyles.None, CultureInfo.InvariantCulture, out var value))
                {
                    return default;
                }

                total += value;
                if (i == 4 || i == 5)
                {
                    idle += value;
                }
            }

            return new CpuSample(idle * 1000 / JiffiesPerSecond, total * 1000 / JiffiesPerSecond, processMs);
        }

        return default;
    }

    /// <summary>CPU time of <paramref name="pid"/> (0 = this process): an out-of-process collector must report
    /// its target's CPU, not its own. An unreadable target reports 0, which callers treat as "unknown".</summary>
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
        {
            start++;
        }

        var end = start;
        while (end < text.Length && char.IsAsciiDigit(text[end]))
        {
            end++;
        }

        return end > start &&
            long.TryParse(text[start..end], NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    private static bool TryReadWindowsMemory(out MemoryStatusEx status)
    {
        status = default;
        status.Length = (uint)Marshal.SizeOf<MemoryStatusEx>();
        return GlobalMemoryStatusEx(ref status);
    }

    /// <summary>Windows has no swap counter: <c>GlobalMemoryStatusEx</c> reports only the commit limit (physical
    /// plus page-file backing), so swap total and used are derived by subtracting physical.</summary>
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
        {
            return false;
        }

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
