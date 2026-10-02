using Silhouette;

namespace DotSpark.Profiler;

/// <summary>
/// ICorProfiler callbacks feeding <see cref="ProfilerState"/>. The GUID is the CLR profiler identity
/// (<c>CORECLR_PROFILER</c>); Silhouette's source generator emits <c>DllGetClassObject</c> for it.
/// </summary>
[Profiler("cf01371d-f5b9-4800-8e8c-c2a42425ec4c")]
internal sealed partial class DotSparkCorProfiler : CorProfilerCallback5Base
{
    // Cache searches are excluded deliberately: they fire on every NGEN lookup and would roughly
    // double the callback volume for a signal the spark model does not consume.
    private const COR_PRF_MONITOR EventMask =
        COR_PRF_MONITOR.COR_PRF_MONITOR_GC
        | COR_PRF_MONITOR.COR_PRF_MONITOR_JIT_COMPILATION
        | COR_PRF_MONITOR.COR_PRF_MONITOR_CLASS_LOADS
        | COR_PRF_MONITOR.COR_PRF_MONITOR_MODULE_LOADS
        | COR_PRF_MONITOR.COR_PRF_MONITOR_ASSEMBLY_LOADS;

    protected override HResult Initialize(int iCorProfilerInfoVersion)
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

    // Inert with the current mask (COR_PRF_MONITOR_CACHE_SEARCHES is not requested); kept so the
    // NGEN-cache signal is available by mask change only.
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
