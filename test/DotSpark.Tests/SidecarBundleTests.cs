using System.Runtime.InteropServices;
using DotSpark.Collection;
using DotSpark.Profiler.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DotSpark.Tests;

[TestClass]
public class SidecarBundleTests
{
    [TestMethod]
    public void ProfilerIdentityIsTheGuidTheRuntimeMatches()
    {
        Assert.AreEqual(Guid.Parse(ProfilerIdentity.GuidString), ProfilerIdentity.Guid);
        Assert.AreEqual(
            OperatingSystem.IsWindows() ? ProfilerIdentity.WindowsLibrary : OperatingSystem.IsMacOS() ? ProfilerIdentity.MacLibrary : ProfilerIdentity.UnixLibrary,
            ProfilerIdentity.LibraryFileName);
    }

    [TestMethod]
    public void LocateUsesTheRuntimesOwnIdentifier()
    {
        using var layout = new TempLayout();
        var native = layout.CreateDirectory(Path.Combine("runtimes", RuntimeInformation.RuntimeIdentifier, "native"));
        var library = layout.Write(native, ProfilerIdentity.LibraryFileName);

        // the rid must be the runtime's own: a hand-mapped "linux-x64" misses a linux-musl-x64 host.
        Assert.AreEqual(Path.GetFullPath(library), SidecarAttach.Locate(null, layout.Path, null));
    }

    [TestMethod]
    public void LocatePrefersTheApplicationDirectoryThenTheAssemblyDirectory()
    {
        using var layout = new TempLayout();
        var application = layout.CreateDirectory("app");
        var assembly = layout.CreateDirectory("plugin");
        var flat = layout.Write(application, ProfilerIdentity.LibraryFileName);
        layout.Write(layout.CreateDirectory(Path.Combine("plugin", "runtimes", RuntimeInformation.RuntimeIdentifier, "native")), ProfilerIdentity.LibraryFileName);

        Assert.AreEqual(Path.GetFullPath(flat), SidecarAttach.Locate(null, application, assembly));
    }

    [TestMethod]
    public void LocateFallsBackToTheAssemblyDirectory()
    {
        using var layout = new TempLayout();
        var application = layout.CreateDirectory("host");
        var assembly = layout.CreateDirectory("plugins/DotSpark.Se");
        var library = layout.Write(
            layout.CreateDirectory(Path.Combine("plugins/DotSpark.Se", "runtimes", RuntimeInformation.RuntimeIdentifier, "native")),
            ProfilerIdentity.LibraryFileName);

        // a plugin host runs from a different directory, so the assembly dir is probed; a ".." guess is not enough
        Assert.AreEqual(Path.GetFullPath(library), SidecarAttach.Locate(null, application, assembly));
        Assert.AreEqual(Path.GetFullPath(library), SidecarAttach.Locate(null, null, assembly));
    }

    [TestMethod]
    public void ForeignRidFoldersAreAmbiguousAndNotUsed()
    {
        using var layout = new TempLayout();
        var application = layout.CreateDirectory("app");
        layout.Write(layout.CreateDirectory(Path.Combine("app/runtimes/win-x64/native")), ProfilerIdentity.LibraryFileName);
        layout.Write(layout.CreateDirectory(Path.Combine("app/runtimes/linux-arm64/native")), ProfilerIdentity.LibraryFileName);

        // two foreign rid folders would risk another platform's libc or ISA, so nothing is reported rather than guessed
        Assert.IsNull(SidecarAttach.Locate(null, application, null));

        var native = layout.CreateDirectory(Path.Combine("app/runtimes", RuntimeInformation.RuntimeIdentifier, "native"));
        var expected = layout.Write(native, ProfilerIdentity.LibraryFileName);
        Assert.AreEqual(Path.GetFullPath(expected), SidecarAttach.Locate(null, application, null));
    }

    [TestMethod]
    public void LocateIsNullWhenNoLayoutMatches()
    {
        using var layout = new TempLayout();
        var empty = layout.CreateDirectory("empty");

        Assert.IsNull(SidecarAttach.Locate(null, empty, empty));
        Assert.IsNull(SidecarAttach.Locate(null, null, null));
    }

    [TestMethod]
    public void BundledSidecarIsDiscoverableNextToTheAssemblies()
    {
        var located = SidecarAttach.Locate();
        if (located is null)
        {
            // the bundle comes from the DotSpark.Common build target; absence means no AOT toolchain, a soft failure
            Assert.Inconclusive("sidecar not bundled in this build (publish src/DotSpark.Profiler)");
        }

        Assert.AreEqual(ProfilerIdentity.LibraryFileName, Path.GetFileName(located));
        Assert.IsTrue(new FileInfo(located).Length > 100_000, "a NativeAOT shared library is not a few kilobytes");
        // whichever rid folder the build produced (arch-x64 distro vs linux-x64 portable), the layout is runtimes/<rid>/native
        Assert.IsTrue(located.Contains("runtimes"), located);
        Assert.IsTrue(located.EndsWith(Path.Combine("native", ProfilerIdentity.LibraryFileName)), located);
    }

    [TestMethod]
    public void ExplicitMissingPathThrowsNotFound()
    {
        Assert.IsNull(SidecarAttach.Locate("/definitely/not/a/sidecar.so"));
        try
        {
            SidecarAttach.Attach(Environment.ProcessId, "/definitely/not/a/sidecar.so", "/tmp/x.log");
            Assert.Fail("expected attach to throw");
        }
        catch (FileNotFoundException ex)
        {
            StringAssert.Contains(ex.Message, "not found");
        }
    }

    [TestMethod]
    public void AttachToAnUnknownProcessThrowsWithAReason()
    {
        var library = SidecarAttach.Locate();
        if (library is null)
        {
            Assert.Inconclusive("sidecar not bundled in this build");
        }

        // 0x7FFFFFF0 is not a live process: the attach must throw with a reason
        try
        {
            SidecarAttach.Attach(0x7FFFFFF0, library, Path.Combine(Path.GetTempPath(), "dotspark-attach-test.log"));
            Assert.Fail("expected attach to throw");
        }
        catch (Exception ex)
        {
            Assert.IsFalse(string.IsNullOrWhiteSpace(ex.Message));
        }
    }
}

internal sealed class TempLayout : IDisposable
{
    public TempLayout()
    {
        Path = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "dotspark-locate-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string CreateDirectory(string relative)
    {
        var full = System.IO.Path.Combine(Path, relative);
        Directory.CreateDirectory(full);
        return full;
    }

    public string Write(string directory, string fileName)
    {
        var file = System.IO.Path.Combine(directory, fileName);
        File.WriteAllBytes(file, [0x7f, 0x45, 0x4c, 0x46]);
        return file;
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
