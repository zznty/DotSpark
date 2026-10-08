using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace DotSpark.Profiler.Abstractions;

// Control surface the NativeAOT sidecar publishes. IID is ABI: changing it means an incompatible sidecar. Both sides generate from this interface (vtable layout derived, never hand-written); members are append-only so an older caller's slot indices stay valid.
[GeneratedComInterface(StringMarshalling = StringMarshalling.Utf8)]
[Guid("fd288b03-99a5-40bd-a87c-9f9b8d59f2f4")]
public partial interface IDotSparkProfilerControl
{
    long GetEventCount();

    long GetGcCount();

    long GetJitMethodCount();

    // Path of the text log the sidecar appends to, or empty when not writable.
    string GetLogPath();

    // Snapshot descriptor of the event ring; storage stays owned by the sidecar, readers must not free or mutate it.
    NativeBuffer GetEventBuffer();

    long GetSuspendCount();
}
