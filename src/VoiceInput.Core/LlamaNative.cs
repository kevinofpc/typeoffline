using System.Runtime.InteropServices;

namespace VoiceInput.Core;

/// <summary>
/// llama.cpp b12921 纯进程内 C API P/Invoke 封装（MIT 许可，零 NuGet 依赖，零网络/Socket 代码，严守硬约束 1）。
/// 结构体布局严格对应 llama.cpp tag b12921 的 include/llama.h（Windows x64 MSVC ABI）。
/// 仅加载 llama.dll / ggml.dll / ggml-base.dll / ggml-cpu-*.dll / ggml-vulkan.dll / libomp.dll，不包含 ggml-rpc 或 llama-server。
/// </summary>
internal static unsafe class LlamaNative
{
    private const string LlamaDll = "llama";
    private const string GgmlDll = "ggml";
    private const string GgmlBaseDll = "ggml-base";

    internal const int GGML_BACKEND_DEVICE_TYPE_CPU = 0;
    internal const int GGML_BACKEND_DEVICE_TYPE_GPU = 1;
    internal const int GGML_BACKEND_DEVICE_TYPE_IGPU = 2;
    internal const int GGML_BACKEND_DEVICE_TYPE_ACCEL = 3;

    internal const int LLAMA_PROCESS_TYPE_ENCODE = 0;
    internal const int LLAMA_PROCESS_TYPE_DECODE = 1;
    internal const int LLAMA_FLASH_ATTN_TYPE_AUTO = -1;
    internal const int LLAMA_FLASH_ATTN_TYPE_DISABLED = 0;
    internal const int LLAMA_FLASH_ATTN_TYPE_ENABLED = 1;
    internal const int LLAMA_LOAD_MODE_MMAP = 1;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void GgmlLogCallback(int level, IntPtr text, IntPtr userData);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    internal delegate bool GgmlAbortCallback(IntPtr userData);

    /// <summary>对应 include/llama.h 中的 struct llama_model_params（b12921，80 字节）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct LlamaModelParams
    {
        public IntPtr Devices;
        public IntPtr TensorBuftOverrides;
        public int NGpuLayers;
        public int SplitMode;
        public int LoadMode;
        public int LazyMode;
        public int MainGpu;
        public IntPtr TensorSplit;
        public IntPtr ProgressCallback;
        public IntPtr ProgressCallbackUserData;
        public IntPtr KvOverrides;
        public byte VocabOnly;
        public byte CheckTensors;
        public byte UseExtraBufts;
        public byte NoHost;
        public byte NoAlloc;
        public byte LoadMtp;
    }

    /// <summary>对应 include/llama.h 中的 struct llama_context_params（b12921，176 字节）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct LlamaContextParams
    {
        public uint NCtx;
        public uint NBatch;
        public uint NUbatch;
        public uint NSeqMax;
        public uint NRsSeq;
        public uint NOutputsMax;
        public uint NOutputsMaxPerSeq;
        public int NThreads;
        public int NThreadsBatch;

        public int CtxType;
        public int RopeScalingType;
        public int PoolingType;
        public int AttentionType;
        public int FlashAttnType;

        public float RopeFreqBase;
        public float RopeFreqScale;
        public float YarnExtFactor;
        public float YarnAttnFactor;
        public float YarnBetaFast;
        public float YarnBetaSlow;
        public uint YarnOrigCtx;

        public IntPtr CbEval;
        public IntPtr CbEvalUserData;

        public int TypeK;
        public int TypeV;

        public nuint MoeCacheSize;
        public float MoeCacheCpuShare;

        public IntPtr AbortCallback;
        public IntPtr AbortCallbackData;

        public byte Embeddings;
        public byte OffloadKqv;
        public byte NoPerf;
        public byte OpOffload;
        public byte SwaFull;
        public byte KvUnified;

        public IntPtr Samplers;
        public nuint NSamplers;
        public IntPtr CtxOther;
    }

    // ---------------- ggml 后端插件加载与设备查询 ----------------
    [DllImport(GgmlDll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void ggml_backend_load_all();

    [DllImport(GgmlDll, CallingConvention = CallingConvention.Cdecl, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    internal static extern void ggml_backend_load_all_from_path([MarshalAs(UnmanagedType.LPUTF8Str)] string dirPath);

    [DllImport(GgmlDll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern nuint ggml_backend_dev_count();

    [DllImport(GgmlDll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr ggml_backend_dev_get(nuint index);

    [DllImport(GgmlBaseDll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr ggml_backend_dev_name(IntPtr device);

    [DllImport(GgmlBaseDll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr ggml_backend_dev_description(IntPtr device);

    [DllImport(GgmlBaseDll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int ggml_backend_dev_type(IntPtr device);

    [DllImport(GgmlBaseDll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void ggml_backend_dev_memory(IntPtr device, out nuint free, out nuint total);

    // ---------------- llama 全局与日志 ----------------
    [DllImport(LlamaDll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void llama_backend_init();

    [DllImport(LlamaDll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void llama_backend_free();

    [DllImport(LlamaDll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    internal static extern bool llama_supports_gpu_offload();

    [DllImport(LlamaDll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr llama_version();

    [DllImport(LlamaDll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void llama_log_set(IntPtr logCallback, IntPtr userData);

    // ---------------- 默认参数与模型/上下文生命周期 ----------------
    [DllImport(LlamaDll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern LlamaModelParams llama_model_default_params();

    [DllImport(LlamaDll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern LlamaContextParams llama_context_default_params();

    [DllImport(LlamaDll, CallingConvention = CallingConvention.Cdecl, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    internal static extern IntPtr llama_model_load_from_file(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string pathModel,
        LlamaModelParams @params);

    [DllImport(LlamaDll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void llama_model_free(IntPtr model);

    [DllImport(LlamaDll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr llama_init_from_model(IntPtr model, LlamaContextParams @params);

    [DllImport(LlamaDll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void llama_free(IntPtr ctx);

    [DllImport(LlamaDll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr llama_model_get_vocab(IntPtr model);

    [DllImport(LlamaDll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int llama_model_desc(IntPtr model, byte* buf, nuint bufSize);

    [DllImport(LlamaDll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern uint llama_n_ctx(IntPtr ctx);

    [DllImport(LlamaDll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void llama_set_abort_callback(IntPtr ctx, IntPtr abortCallback, IntPtr abortCallbackData);

    // ---------------- KV Cache / Memory 管理 ----------------
    [DllImport(LlamaDll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr llama_get_memory(IntPtr ctx);

    [DllImport(LlamaDll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void llama_memory_clear(IntPtr mem, [MarshalAs(UnmanagedType.I1)] bool data);

    [DllImport(LlamaDll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    internal static extern bool llama_memory_seq_rm(IntPtr mem, int seqId, int p0, int p1);

    // ---------------- 扩展批处理与推理 ----------------
    [DllImport(LlamaDll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr llama_batch_ext_init(IntPtr ctx);

    [DllImport(LlamaDll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void llama_batch_ext_free(IntPtr batch);

    [DllImport(LlamaDll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void llama_batch_ext_clear(IntPtr batch);

    [DllImport(LlamaDll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int llama_batch_ext_add_token(IntPtr batch, int seqId, int token);

    [DllImport(LlamaDll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    internal static extern bool llama_batch_ext_set_pos(IntPtr batch, int idx, int* pos);

    [DllImport(LlamaDll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    internal static extern bool llama_batch_ext_set_output_logits(IntPtr batch, int idx, [MarshalAs(UnmanagedType.I1)] bool value);

    [DllImport(LlamaDll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int llama_process(IntPtr ctx, int type, IntPtr batch);

    [DllImport(LlamaDll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern float* llama_get_logits_ith(IntPtr ctx, int i);

    // ---------------- 词表与分词 ----------------
    [DllImport(LlamaDll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int llama_vocab_n_tokens(IntPtr vocab);

    [DllImport(LlamaDll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    internal static extern bool llama_vocab_is_eog(IntPtr vocab, int token);

    [DllImport(LlamaDll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int llama_tokenize(
        IntPtr vocab,
        byte* text,
        int textLen,
        int* tokens,
        int nTokensMax,
        [MarshalAs(UnmanagedType.I1)] bool addSpecial,
        [MarshalAs(UnmanagedType.I1)] bool parseSpecial);

    [DllImport(LlamaDll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int llama_token_to_piece(
        IntPtr vocab,
        int token,
        byte* buf,
        int length,
        int lstrip,
        [MarshalAs(UnmanagedType.I1)] bool special);

    // ---------------- 进程级单次初始化与 Vulkan GPU 安全探测 ----------------
    private static readonly object InitGate = new();
    private static bool _initialized;
    private static GgmlLogCallback? _logDelegate; // 防止被 GC 回收
    private static GpuProbeInfo? _cachedGpuProbe;

    internal readonly record struct GpuProbeInfo(
        bool Available,
        string? Name,
        string? Description,
        bool IsIntegrated,
        ulong FreeBytes,
        ulong TotalBytes);

    internal static void EnsureInitialized()
    {
        lock (InitGate)
        {
            if (_initialized) return;
            NativeLibraryLoader.EnsureInitialized();
            NativeLibraryLoader.PreloadLlamaDependencies();
            // 安装静默日志回调（仅把原生错误写入诊断日志，严禁输出识别内容）
            _logDelegate = OnNativeLog;
            llama_log_set(Marshal.GetFunctionPointerForDelegate(_logDelegate), IntPtr.Zero);
            var nativeDir = NativeLibraryLoader.NativeDir;
            try
            {
                ggml_backend_load_all_from_path(nativeDir);
            }
            catch
            {
                ggml_backend_load_all();
            }
            llama_backend_init();
            _initialized = true;
        }
    }

    /// <summary>
    /// v2.4.0 安全探测本机是否具备可用 Vulkan GPU/核显加速后端（零网络、零崩溃、支持无显卡 VM/远程桌面静默降级）。
    /// </summary>
    internal static GpuProbeInfo ProbeGpuDevice()
    {
        lock (InitGate)
        {
            if (_cachedGpuProbe is { } cached) return cached;
        }

        var probe = new GpuProbeInfo(false, null, null, false, 0, 0);
        try
        {
            // 1. 先检查原生引擎目录存在 ggml-vulkan.dll 且系统具备 vulkan-1.dll 运行时（避免无驱动老机器触发无效加载）
            var vkPlugin = Path.Combine(NativeLibraryLoader.NativeDir, "ggml-vulkan.dll");
            if (!File.Exists(vkPlugin))
                return CacheProbe(probe);

            if (!NativeLibrary.TryLoad("vulkan-1.dll", out var vkLib))
                return CacheProbe(probe);
            NativeLibrary.Free(vkLib);

            EnsureInitialized();
            if (!llama_supports_gpu_offload())
                return CacheProbe(probe);

            // 2. 枚举 ggml 已注册设备，优先选择独显（GPU），其次核显（IGPU），排除过小显存（< 1.2GB）设备
            nuint count = ggml_backend_dev_count();
            GpuProbeInfo? best = null;
            for (nuint i = 0; i < count; i++)
            {
                var dev = ggml_backend_dev_get(i);
                if (dev == IntPtr.Zero) continue;
                int devType = ggml_backend_dev_type(dev);
                if (devType != GGML_BACKEND_DEVICE_TYPE_GPU && devType != GGML_BACKEND_DEVICE_TYPE_IGPU)
                    continue;

                string name = Marshal.PtrToStringUTF8(ggml_backend_dev_name(dev)) ?? "Vulkan";
                string desc = Marshal.PtrToStringUTF8(ggml_backend_dev_description(dev)) ?? name;
                ggml_backend_dev_memory(dev, out nuint freeMem, out nuint totalMem);
                // Qwen2.5-1.5B Q4_K_M + KV Cache 至少需要 ~1.25 GB 可用设备内存
                if ((ulong)totalMem < 1200UL * 1024 * 1024) continue;
                var candidate = new GpuProbeInfo(
                    Available: true,
                    Name: name,
                    Description: desc,
                    IsIntegrated: devType == GGML_BACKEND_DEVICE_TYPE_IGPU,
                    FreeBytes: (ulong)freeMem,
                    TotalBytes: (ulong)totalMem);

                if (best == null || (!candidate.IsIntegrated && best.Value.IsIntegrated) ||
                    (candidate.IsIntegrated == best.Value.IsIntegrated && candidate.TotalBytes > best.Value.TotalBytes))
                {
                    best = candidate;
                }
            }
            if (best != null) probe = best.Value;
        }
        catch (Exception ex)
        {
            Log.Warn($"[Vulkan] GPU 设备探测异常，静默保持 CPU: {ex.GetType().Name}: {ex.Message}");
        }

        return CacheProbe(probe);

        static GpuProbeInfo CacheProbe(GpuProbeInfo p)
        {
            lock (InitGate) { _cachedGpuProbe = p; }
            return p;
        }
    }

    private static void OnNativeLog(int level, IntPtr text, IntPtr userData)
    {
        // ggml_log_level: 2=INFO, 3=WARN, 4=ERROR, 5=CONT（加载进度点）；仅记录真正的 ERROR 且截断，避免刷屏与潜在信息泄漏
        if (level == 4 && text != IntPtr.Zero)
        {
            var msg = Marshal.PtrToStringUTF8(text)?.Trim();
            if (!string.IsNullOrEmpty(msg) && msg != "." && msg.Length < 300)
                Log.Warn($"[llama.cpp] {msg}");
        }
    }
}
