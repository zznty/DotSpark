using System.Runtime.InteropServices;
using DotSpark.Symbolication;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DotSpark.Tests.Symbolication;

[TestClass]
public sealed class SymbolicationModuleMapTests
{
    [TestMethod]
    public void EmptyForUnreadablePid()
    {
        var map = NativeModuleMap.FromProcMaps(int.MaxValue);

        Assert.AreEqual(0, map.Count);
        Assert.IsFalse(map.TryFindModule(0x1000, out _));
    }

    [TestMethod]
    public void EmptyForNonPositivePid()
    {
        var map = NativeModuleMap.FromProcMaps(0);

        Assert.AreEqual(0, map.Count);
        map.Refresh();
        Assert.AreEqual(0, map.Count);
    }

    [TestMethod]
    public void ReadsProcessMapAndLocatesLibc()
    {
        if (!OperatingSystem.IsLinux() || !TryGetMallocAddress(out var malloc))
        {
            Assert.Inconclusive("requires Linux with a libc exporting malloc");
            return;
        }

        var map = NativeModuleMap.FromProcMaps(Environment.ProcessId);

        Assert.IsTrue(map.Count > 0);
        Assert.IsTrue(map.TryFindModule(malloc, out var module), "malloc should live inside a mapped module");
        Assert.IsTrue(module.Path.Contains("libc", StringComparison.OrdinalIgnoreCase), module.Path);
        Assert.IsTrue(module.Base <= malloc && malloc < module.End);

        map.Refresh();
        Assert.IsTrue(map.Count > 0);
        Assert.IsTrue(map.TryFindModule(malloc, out _));
    }

    private static bool TryGetMallocAddress(out ulong address)
    {
        address = 0;
        try
        {
            var libc = NativeLibrary.Load("libc.so.6");
            if (!NativeLibrary.TryGetExport(libc, "malloc", out var malloc))
                return false;

            address = (ulong)malloc;
            return address != 0;
        }
        catch
        {
            return false;
        }
    }
}
