using System.Runtime.InteropServices;
using System.Text;

namespace VoiceInput.Core;

/// <summary>
/// v2.4.0 纯 C# P/Invoke 直连随包 native/win-x64/onnxruntime.dll（v1.28.2，零 NuGet、零额外 DLL、零网络）：
/// 通过稳定追加式 OrtApi 虚函数表（ORT_API_VERSION = 17，所有 26 个槽位均已按官方 onnxruntime_c_api.h 逐位核验）
/// 直接加载与运行 SenseVoice model.int8.onnx，获取完整 CTC 逐帧概率矩阵 [1, T+4, 25055]。
/// </summary>
internal static unsafe class OnnxRuntimeNative
{
    private const string OrtDll = "onnxruntime";
    private const uint OrtApiVersion = 17;

    internal const int ORT_LOGGING_LEVEL_ERROR = 3;
    internal const int ORT_ENABLE_ALL = 99;
    internal const int ORT_ARENA_ALLOCATOR = 1;
    internal const int ORT_MEM_TYPE_DEFAULT = 0;

    internal const int ONNX_TENSOR_ELEMENT_DATA_TYPE_FLOAT = 1;
    internal const int ONNX_TENSOR_ELEMENT_DATA_TYPE_INT32 = 6;

    [StructLayout(LayoutKind.Sequential)]
    private struct OrtApiBase
    {
        public delegate* unmanaged[Stdcall]<uint, IntPtr> GetApi;
        public delegate* unmanaged[Stdcall]<IntPtr> GetVersionString;
    }

    [DllImport(OrtDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern OrtApiBase* OrtGetApiBase();

    // 已按官方 onnxruntime_c_api.h 逐位验证并实机通过的 OrtApi 槽位编号
    private static readonly object InitGate = new();
    private static IntPtr* _vtable;
    private static IntPtr _sharedEnv;
    private static string _version = "";

    private static IntPtr* VTable
    {
        get
        {
            EnsureInitialized();
            return _vtable;
        }
    }

    internal static IntPtr SharedEnv
    {
        get
        {
            EnsureInitialized();
            return _sharedEnv;
        }
    }

    internal static string Version
    {
        get
        {
            EnsureInitialized();
            return _version;
        }
    }

    internal static void EnsureInitialized()
    {
        if (_vtable != null && _sharedEnv != IntPtr.Zero) return;
        lock (InitGate)
        {
            if (_vtable != null && _sharedEnv != IntPtr.Zero) return;
            var apiBase = OrtGetApiBase();
            if (apiBase == null) throw new InvalidOperationException("OrtGetApiBase 返回空指针");
            IntPtr verPtr = apiBase->GetVersionString();
            _version = verPtr != IntPtr.Zero ? (Marshal.PtrToStringUTF8(verPtr) ?? "") : "";
            IntPtr apiPtr = apiBase->GetApi(OrtApiVersion);
            if (apiPtr == IntPtr.Zero) throw new InvalidOperationException($"onnxruntime 不支持 OrtApi v{OrtApiVersion}");
            _vtable = (IntPtr*)apiPtr;

            IntPtr env = IntPtr.Zero;
            var logId = Encoding.UTF8.GetBytes("typeoffline_sv\0");
            fixed (byte* pLog = logId)
            {
                var createEnv = (delegate* unmanaged[Stdcall]<int, byte*, IntPtr*, IntPtr>)_vtable[3];
                Check(createEnv(ORT_LOGGING_LEVEL_ERROR, pLog, &env), "CreateEnv");
            }
            _sharedEnv = env;
        }
    }

    internal static void Check(IntPtr status, string opName)
    {
        if (status == IntPtr.Zero) return;
        var getMsg = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr>)_vtable[2];
        var releaseStatus = (delegate* unmanaged[Stdcall]<IntPtr, void>)_vtable[93];
        string msg;
        try
        {
            IntPtr p = getMsg(status);
            msg = p != IntPtr.Zero ? (Marshal.PtrToStringUTF8(p) ?? "unknown") : "unknown";
        }
        finally
        {
            releaseStatus(status);
        }
        throw new InvalidOperationException($"ONNX Runtime {opName} 失败: {msg}");
    }

    internal static IntPtr CreateSessionOptions(int intraOpThreads)
    {
        var vt = VTable;
        IntPtr opts = IntPtr.Zero;
        Check(((delegate* unmanaged[Stdcall]<IntPtr*, IntPtr>)vt[10])(&opts), "CreateSessionOptions");
        try
        {
            Check(((delegate* unmanaged[Stdcall]<IntPtr, int, IntPtr>)vt[23])(opts, ORT_ENABLE_ALL), "SetSessionGraphOptimizationLevel");
            Check(((delegate* unmanaged[Stdcall]<IntPtr, int, IntPtr>)vt[24])(opts, Math.Max(1, intraOpThreads)), "SetIntraOpNumThreads");
            Check(((delegate* unmanaged[Stdcall]<IntPtr, int, IntPtr>)vt[25])(opts, 1), "SetInterOpNumThreads");
            return opts;
        }
        catch
        {
            ReleaseSessionOptions(opts);
            throw;
        }
    }

    internal static IntPtr CreateSession(string modelPath, IntPtr sessionOptions)
    {
        var vt = VTable;
        IntPtr sess = IntPtr.Zero;
        if (OperatingSystem.IsWindows())
        {
            fixed (char* pPath = modelPath)
            {
                var createSession = (delegate* unmanaged[Stdcall]<IntPtr, char*, IntPtr, IntPtr*, IntPtr>)vt[7];
                Check(createSession(SharedEnv, pPath, sessionOptions, &sess), "CreateSession");
            }
        }
        else
        {
            var utf8 = Encoding.UTF8.GetBytes(modelPath + "\0");
            fixed (byte* pPath = utf8)
            {
                var createSession = (delegate* unmanaged[Stdcall]<IntPtr, byte*, IntPtr, IntPtr*, IntPtr>)vt[7];
                Check(createSession(SharedEnv, pPath, sessionOptions, &sess), "CreateSession");
            }
        }
        return sess;
    }

    internal static IntPtr CreateCpuMemoryInfo()
    {
        var vt = VTable;
        IntPtr info = IntPtr.Zero;
        Check(((delegate* unmanaged[Stdcall]<int, int, IntPtr*, IntPtr>)vt[69])(ORT_ARENA_ALLOCATOR, ORT_MEM_TYPE_DEFAULT, &info), "CreateCpuMemoryInfo");
        return info;
    }

    internal static IntPtr GetDefaultAllocator()
    {
        var vt = VTable;
        IntPtr alloc = IntPtr.Zero;
        Check(((delegate* unmanaged[Stdcall]<IntPtr*, IntPtr>)vt[78])(&alloc), "GetAllocatorWithDefaultOptions");
        return alloc;
    }

    internal static string? LookupCustomMetadata(IntPtr session, string key)
    {
        var vt = VTable;
        IntPtr meta = IntPtr.Zero;
        Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, IntPtr>)vt[111])(session, &meta), "SessionGetModelMetadata");
        try
        {
            IntPtr alloc = GetDefaultAllocator();
            var keyBytes = Encoding.UTF8.GetBytes(key + "\0");
            IntPtr valPtr = IntPtr.Zero;
            fixed (byte* pKey = keyBytes)
            {
                var lookup = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, byte*, IntPtr*, IntPtr>)vt[116];
                Check(lookup(meta, alloc, pKey, &valPtr), "ModelMetadataLookupCustomMetadataMap");
            }
            if (valPtr == IntPtr.Zero) return null;
            try
            {
                return Marshal.PtrToStringUTF8(valPtr);
            }
            finally
            {
                var freeFn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr>)vt[76];
                var st = freeFn(alloc, valPtr);
                if (st != IntPtr.Zero) ((delegate* unmanaged[Stdcall]<IntPtr, void>)vt[93])(st);
            }
        }
        finally
        {
            ((delegate* unmanaged[Stdcall]<IntPtr, void>)vt[118])(meta);
        }
    }

    internal static IntPtr CreateTensorWithData(
        IntPtr memInfo,
        void* dataPtr,
        nuint dataByteLen,
        long* shape,
        nuint shapeLen,
        int elementType)
    {
        var vt = VTable;
        IntPtr val = IntPtr.Zero;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, void*, nuint, long*, nuint, int, IntPtr*, IntPtr>)vt[49];
        Check(fn(memInfo, dataPtr, dataByteLen, shape, shapeLen, elementType, &val), "CreateTensorWithDataAsOrtValue");
        return val;
    }

    internal static IntPtr Run(
        IntPtr session,
        byte** inputNames,
        IntPtr* inputs,
        nuint inputCount,
        byte** outputNames,
        nuint outputCount)
    {
        var vt = VTable;
        IntPtr output = IntPtr.Zero;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, byte**, IntPtr*, nuint, byte**, nuint, IntPtr*, IntPtr>)vt[9];
        Check(fn(session, IntPtr.Zero, inputNames, inputs, inputCount, outputNames, outputCount, &output), "Run");
        return output;
    }

    internal static long[] GetTensorShape(IntPtr tensorValue)
    {
        var vt = VTable;
        IntPtr shapeInfo = IntPtr.Zero;
        Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, IntPtr>)vt[65])(tensorValue, &shapeInfo), "GetTensorTypeAndShape");
        try
        {
            nuint dimCount = 0;
            Check(((delegate* unmanaged[Stdcall]<IntPtr, nuint*, IntPtr>)vt[61])(shapeInfo, &dimCount), "GetDimensionsCount");
            var dims = new long[(int)dimCount];
            fixed (long* pDims = dims)
            {
                Check(((delegate* unmanaged[Stdcall]<IntPtr, long*, nuint, IntPtr>)vt[62])(shapeInfo, pDims, dimCount), "GetDimensions");
            }
            return dims;
        }
        finally
        {
            ((delegate* unmanaged[Stdcall]<IntPtr, void>)vt[99])(shapeInfo);
        }
    }

    internal static float* GetTensorFloatData(IntPtr tensorValue)
    {
        var vt = VTable;
        void* ptr = null;
        Check(((delegate* unmanaged[Stdcall]<IntPtr, void**, IntPtr>)vt[51])(tensorValue, &ptr), "GetTensorMutableData");
        return (float*)ptr;
    }

    internal static void ReleaseMemoryInfo(IntPtr p)
    {
        if (p != IntPtr.Zero && _vtable != null) ((delegate* unmanaged[Stdcall]<IntPtr, void>)_vtable[94])(p);
    }

    internal static void ReleaseSession(IntPtr p)
    {
        if (p != IntPtr.Zero && _vtable != null) ((delegate* unmanaged[Stdcall]<IntPtr, void>)_vtable[95])(p);
    }

    internal static void ReleaseValue(IntPtr p)
    {
        if (p != IntPtr.Zero && _vtable != null) ((delegate* unmanaged[Stdcall]<IntPtr, void>)_vtable[96])(p);
    }

    internal static void ReleaseSessionOptions(IntPtr p)
    {
        if (p != IntPtr.Zero && _vtable != null) ((delegate* unmanaged[Stdcall]<IntPtr, void>)_vtable[100])(p);
    }
}
