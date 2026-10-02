using DotSpark.Profiler.Abstractions;
using Silhouette;

namespace DotSpark.Profiler;

/// <summary>ICorProfiler callbacks feeding <see cref="ProfilerState"/>; the GUID is the CLR profiler identity
/// (<c>CORECLR_PROFILER</c>) and Silhouette's generator emits <c>DllGetClassObject</c> for it.</summary>
[Profiler(ProfilerIdentity.GuidString)]
internal sealed partial class DotSparkCorProfiler : CorProfilerCallback5Base
{
    // Cache searches are excluded deliberately: they fire on every NGEN lookup and would roughly double the callback volume for a signal the spark model does not consume. SUSPENDS is the pause-band source.
    private const COR_PRF_MONITOR EventMask =
        COR_PRF_MONITOR.COR_PRF_MONITOR_GC
        | COR_PRF_MONITOR.COR_PRF_MONITOR_JIT_COMPILATION
        | COR_PRF_MONITOR.COR_PRF_MONITOR_CLASS_LOADS
        | COR_PRF_MONITOR.COR_PRF_MONITOR_MODULE_LOADS
        | COR_PRF_MONITOR.COR_PRF_MONITOR_ASSEMBLY_LOADS
        | COR_PRF_MONITOR.COR_PRF_MONITOR_SUSPENDS;

    protected override HResult Initialize(int iCorProfilerInfoVersion) => Activate(iCorProfilerInfoVersion);

    /// <summary>Runtime attach path (DiagnosticsClient.AttachProfiler): the payload is the log destination as UTF-8 text. Silhouette's base returns E_NOTIMPL here, which the runtime reports as NOT_ATTACHABLE.</summary>
    protected override HResult InitializeForAttach(int iCorProfilerInfoVersion, ReadOnlySpan<byte> clientData)
    {
        if (clientData.Length > 0)
        {
            ProfilerState.Instance.ConfigureForAttach(System.Text.Encoding.UTF8.GetString(clientData).Trim());
        }
        else
        {
            ProfilerState.Instance.ConfigureForAttach(string.Empty);
        }

        return Activate(iCorProfilerInfoVersion);
    }

    protected override HResult ProfilerAttachComplete()
    {
        ProfilerState.Instance.RecordAttachComplete();
        return HResult.S_OK;
    }

    private HResult Activate(int iCorProfilerInfoVersion)
    {
        // SetEventMask2 and the GC/JIT callback set both require the ICorProfilerInfo5 interface.
        if (iCorProfilerInfoVersion < 5 || ICorProfilerInfo5 is null)
        {
            return HResult.E_FAIL;
        }

        HResult result = ICorProfilerInfo5.SetEventMask2(EventMask, COR_PRF_HIGH_MONITOR.COR_PRF_HIGH_MONITOR_NONE);
        if (!result.IsOK)
        {
            return result;
        }

        ProfilerState.Instance.Info = ICorProfilerInfo;
        ProfilerState.Instance.Start();
        return HResult.S_OK;
    }

    protected override HResult GarbageCollectionStarted(Span<bool> generationCollected, COR_PRF_GC_REASON reason)
    {
        int generations = 0;
        for (int i = 0; i < generationCollected.Length; i++)
        {
            if (generationCollected[i])
            {
                generations |= 1 << i;
            }
        }

        ProfilerState.Instance.RecordGcStarted(generations, (int)reason);
        return HResult.S_OK;
    }

    protected override HResult GarbageCollectionFinished()
    {
        ProfilerState.Instance.RecordGcFinished();
        return HResult.S_OK;
    }

    // Suspension callbacks run while the runtime is stopping (SUSPENDS mask): the GC-callback rule applies —
    // no allocation, no lock, no I/O. The reason is recorded numerically and rendered by the flusher.

    protected override HResult RuntimeSuspendStarted(COR_PRF_SUSPEND_REASON suspendReason)
    {
        ProfilerState.Instance.RecordSuspendStarted((int)suspendReason);
        return HResult.S_OK;
    }

    protected override HResult RuntimeSuspendFinished()
    {
        ProfilerState.Instance.RecordSuspendFinished();
        return HResult.S_OK;
    }

    protected override HResult RuntimeSuspendAborted()
    {
        ProfilerState.Instance.RecordSuspendAborted();
        return HResult.S_OK;
    }

    protected override HResult RuntimeResumeStarted()
    {
        ProfilerState.Instance.RecordResumeStarted();
        return HResult.S_OK;
    }

    protected override HResult RuntimeResumeFinished()
    {
        ProfilerState.Instance.RecordResumeFinished();
        return HResult.S_OK;
    }

    protected override HResult JITCompilationFinished(FunctionId functionId, HResult hrStatus, bool fIsSafeToBlock)
    {
        long address = 0;
        long size = 0;
        string? detail = null;

        if (ICorProfilerInfo is { } info)
        {
            HResult<FunctionInfo> function = info.GetFunctionInfo(functionId);
            if (function.Error.IsOK)
            {
                detail = ProfilerState.Instance.DescribeFunction(function.Result);
            }

            HResult<CodeInfo> code = info.GetCodeInfo(functionId);
            if (code.Error.IsOK)
            {
                address = code.Result.Start;
                size = code.Result.Size;
            }
        }

        ProfilerState.Instance.RecordJit(functionId, address, size, detail);
        return HResult.S_OK;
    }

    // Inert under the current mask; kept so the NGEN-cache signal is a mask change away.
    protected override HResult JITCachedFunctionSearchFinished(FunctionId functionId, COR_PRF_JIT_CACHE result)
    {
        ProfilerState.Instance.RecordCachedFunctionSearch(functionId, result);
        return HResult.S_OK;
    }

    protected override HResult ModuleLoadFinished(ModuleId moduleId, HResult hrStatus)
    {
        ProfilerState.Instance.RecordModuleLoad(moduleId, hrStatus);
        return HResult.S_OK;
    }

    protected override HResult ModuleUnloadFinished(ModuleId moduleId, HResult hrStatus)
    {
        ProfilerState.Instance.RecordModuleUnload(moduleId, hrStatus);
        return HResult.S_OK;
    }

    protected override HResult AssemblyLoadFinished(AssemblyId assemblyId, HResult hrStatus)
    {
        ProfilerState.Instance.RecordAssemblyLoad(assemblyId, hrStatus);
        return HResult.S_OK;
    }

    protected override HResult Shutdown()
    {
        ProfilerState.Instance.Stop();
        return HResult.S_OK;
    }
}
