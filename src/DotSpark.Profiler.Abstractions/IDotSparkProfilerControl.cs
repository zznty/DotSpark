using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace DotSpark.Profiler.Abstractions;

/// <summary>Control surface the NativeAOT profiler sidecar publishes, consumed in-process by
/// <see cref="ProfilerControlHost"/>.</summary>
/// <remarks>The IID is ABI: changing it means an incompatible sidecar. Both sides are generated from this
/// interface (the vtable layout is derived, never hand-written), and members are append-only so an older caller's
/// slot indices stay valid.</remarks>
[GeneratedComInterface(StringMarshalling = StringMarshalling.Utf8)]
[Guid("fd288b03-99a5-40bd-a87c-9f9b8d59f2f4")]
public partial interface IDotSparkProfilerControl
{
    long GetEventCount();

    long GetGcCount();

    long GetJitMethodCount();

    /// <summary>Path of the text log the sidecar appends to, or an empty string if it is not writable.</summary>
    string GetLogPath();

    /// <summary>Snapshot descriptor of the event ring. See <see cref="NativeBuffer"/> for ownership.</summary>
    NativeBuffer GetEventBuffer();

    /// <summary>Number of <c>RuntimeSuspendStarted</c> callbacks observed (GC and non-GC suspensions).</summary>
    long GetSuspendCount();
}
