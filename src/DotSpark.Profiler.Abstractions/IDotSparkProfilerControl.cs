using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace DotSpark.Profiler.Abstractions;

/// <summary>
/// Control surface published by the NativeAOT profiler sidecar. Implemented by the sidecar over its
/// callback state; consumed in-process by <see cref="ProfilerControlHost"/>.
/// </summary>
/// <remarks>
/// IID is ABI: changing it means an incompatible sidecar. Both sides are generated from this
/// interface, so the vtable layout is derived, never hand-written.
/// </remarks>
[GeneratedComInterface(StringMarshalling = StringMarshalling.Utf8)]
[Guid("fd288b03-99a5-40bd-a87c-9f9b8d59f2f4")]
public partial interface IDotSparkProfilerControl
{
    /// <summary>Total number of events written to the ring since process start.</summary>
    long GetEventCount();

    /// <summary>Number of <c>GarbageCollectionStarted</c> callbacks observed.</summary>
    long GetGcCount();

    /// <summary>Number of <c>JITCompilationFinished</c> callbacks observed.</summary>
    long GetJitMethodCount();

    /// <summary>Path of the text log the sidecar appends to, or an empty string if it is not writable.</summary>
    string GetLogPath();

    /// <summary>Snapshot descriptor of the event ring. See <see cref="NativeBuffer"/> for ownership.</summary>
    NativeBuffer GetEventBuffer();
}
