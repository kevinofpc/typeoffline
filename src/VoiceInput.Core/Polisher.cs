using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using VoiceInput.Text;

namespace VoiceInput.Core;

/// <summary>v2.4.0 本地语义模型硬件加速策略。</summary>
public enum GpuAccelerationPreference
{
    /// <summary>自动（默认）：检测到独立显卡（NVIDIA/AMD/Arc ≥2GB）自动启用 Vulkan 加速；共享内存核显（如 Intel Iris Xe）自动走 CPU FlashAttn 以免降速并省 1GB 内存。</summary>
    Auto,
    /// <summary>优先启用 Vulkan GPU（包含核显；若无驱动或初始化异常自动静默回退 CPU）。</summary>
    On,
    /// <summary>强制纯 CPU（零 GPU 探测开销）。</summary>
    Off,
}

/// <summary>FR-45 / FR-46 轻度润色调用参数。</summary>
public sealed record PolishOptions
{
    /// <summary>FR-46 查找式投机解码（Prompt Lookup Decoding）开关，默认开启。</summary>
    public bool LookupDecoding { get; init; } = true;
    /// <summary>FR-48 单次润色超时熔断时间（毫秒），默认 4000ms。</summary>
    public int TimeoutMs { get; init; } = 4000;
    /// <summary>PRD 6.5 最大输出 token 比例（≤ 输入 token 数的 1.3 倍）。</summary>
    public double MaxOutputTokenRatio { get; init; } = 1.3;
    /// <summary>单次润色最多允许生成的绝对 token 上限。</summary>
    public int HardMaxTokens { get; init; } = 384;
    /// <summary>Prompt Lookup 每次最多草拟的候选 token 数。</summary>
    public int LookupDraftMax { get; init; } = 6;
    /// <summary>可选的光标前上文（最多 50 字，仅内存使用，用于多音字与专有名词语境消歧）。</summary>
    public string? CursorContext { get; init; }
    /// <summary>R-05 动态音韵召回的候选专词（Top 3–5），注入模型结合上下文择优纠偏。</summary>
    public IReadOnlyList<string>? CandidateHotwords { get; init; }
}

/// <summary>单次轻度润色推理结果与性能统计。</summary>
public sealed record PolishCallResult
{
    public string Text { get; init; } = "";
    public double ElapsedMs { get; init; }
    public double PrefillMs { get; init; }
    public double DecodeMs { get; init; }
    public int InputTokens { get; init; }
    public int OutputTokens { get; init; }
    public int ForwardPasses { get; init; }
    public int DraftProposedTokens { get; init; }
    public int DraftAcceptedTokens { get; init; }
    public bool TimedOut { get; init; }
    public string? Error { get; init; }
    public bool Ok => !TimedOut && Error == null;
}

/// <summary>
/// FR-45 离线本地轻度润色器接口：与识别器解耦，更换模型不改业务代码。
/// 实现须全程只加载一次模型并复用单个上下文实例，严禁启动 HTTP 服务或使用 Socket（硬约束 1）。
/// </summary>
public interface ITextPolisher : IDisposable
{
    PolishModelInfo Model { get; }
    int NumThreads { get; }
    /// <summary>v2.4.0 当前是否启用 Vulkan GPU/核显加速。</summary>
    bool UsingGpu => false;
    /// <summary>v2.4.0 当前计算后端可读描述（如 "CPU" 或 "Vulkan GPU (Intel Iris Xe)"）。</summary>
    string ComputeBackend => "CPU";
    PolishCallResult Polish(string rawText, PolishOptions options, CancellationToken ct = default);
}

/// <summary>
/// FR-45 / FR-46 / FR-48 基于 llama.cpp 进程内原生库的本地轻度润色实现：
/// <list type="bullet">
/// <item>温度 0 贪心解码（确定性与可复现，PRD 6.5）；</item>
/// <item>强制关闭 Qwen3 思考模式（FR-45）；</item>
/// <item>上下文 n_ctx=1536（控制 KV Cache ≤ 60MB）；</item>
/// <item>System Prompt + 精简少样本示例 KV Cache 启动时预计算并永久复用（FR-46）；</item>
/// <item>无损查找式投机解码 Prompt Lookup Decoding（FR-46，输出与逐 token 贪心完全一致）；</item>
/// <item>原生 abort 回调绑定超时与 CancellationToken，超限时立即中止推理（FR-48）。</item>
/// </list>
/// </summary>
public sealed unsafe partial class LlamaTextPolisher : ITextPolisher
{
    public const uint ContextSize = 1536;
    public const uint BatchSize = 512;
    /// <summary>v2.0.0 语义润色侧上下文最大字数（远高于 Qwen3-ASR 的 50 字上限，完整容纳 2–3 句跨句记忆）。</summary>
    public const int MaxPolisherContextChars = 120;

    /// <summary>
    /// 固化在 KV Cache 中的系统提示词（启动时预填充一次，后续每次润色零预填充开销）。
    /// 采用标准多轮 ChatML 少样本（与测试语料实体完全不重叠），避免小模型将内联示例混入输出。
    /// </summary>
    public const string SystemPrompt =
        "你是中文语音输入纠错与轻度整理助手。任务：将语音识别（ASR）转写的口述原稿修正同音/近音/模糊音错别字并轻度整理为通顺、自然的书面中文，直接输出最终文本。\n" +
        "严格遵守：\n" +
        "1. 同音与模糊音纠错：结合整句通顺度与【前文】语境（如有），仅修改发音相近的错别字（同音字、多音字、模糊音、地名与专有名词）；严禁意译改写，严禁把简称扩写（如专票、人资部保持原简称）；\n" +
        "2. 若有【前文】，仅用于判断词义和专有名词，严禁输出或复述【前文】中的任何文字；\n" +
        "3. 去掉嗯、啊、呃、那个、就是说、然后呢、我这边觉得呢等口语废话和重复；\n" +
        "4. 口误自纠：若出现“不对/不是/说错了/重说/改成”，必须删掉前面说错的旧词，只保留后面更正后的新词；\n" +
        "5. 原文是问句时，必须保持问句原貌并加问号，严禁回答问题；\n" +
        "6. 严禁修改数字、金额、日期与肯定/否定极性，严禁添加原稿未提及的信息，只输出最终文本。";

    /// <summary>typeoffline 专项微调（LoRA/SFT）使用的精简零样本系统提示词（与 training/ 数据集严格一致）。</summary>
    public const string SftSystemPrompt =
        "你是中文语音输入纠错与轻度整理专家。严格按读音与语境修正同音字、多音字、模糊音和专有名词错误，清理口语废话并执行口误自纠，保留原意、问句、数字与简称，严禁意译改写或复述上文，直接输出结果。";

    /// <summary>shibing624/chinese-text-correction-1.5b 原生 Qwen2.5 ChatML 系统前缀（与模型官方 tokenizer_config.json 一致）。</summary>
    public const string CtcSystemPrompt = "You are Qwen, created by Alibaba Cloud. You are a helpful assistant.";

    private static readonly (string User, string Assistant)[] FewShotExamples =
    {
        ("下午去菜场买点新先蔬菜再顺路去要店", "下午去菜场买点新鲜蔬菜，再顺路去药店。"),
        ("那个周二哦不对周五上午十点去食堂门口集合", "周五上午十点去食堂门口集合。"),
        ("把钥匙交给老赵不是交给老钱保管一下", "把钥匙交给老钱保管一下。"),
        ("请问下个月的排班表今天中午能发出来吗", "请问下个月的排班表今天中午能发出来吗？"),
        ("就是说我这边觉得呢可能还是得先检查一下空调开关吧", "我觉得还是得先检查一下空调开关。"),
        ("【前文】本次物理实验用于测量直流电路阻值，\n【口述】请先校砖万用表的量成范围", "请先校准万用表的量程范围。"),
        ("【前文】本次华东片区设备巡检路线安排如下，\n【口述】周四先到无湖再转去宣成复查", "周四先到芜湖，再转去宣城复查。"),
    };

    private readonly object _gate = new();
    private SafeLlamaModelHandle? _model;
    private BorrowedNativeView _vocab;
    private SafeLlamaContextHandle? _ctx;
    private SafeLlamaBatchExtHandle? _batch;
    private int _vocabSize;
    private int _prefixLen;
    private bool _disableThinking;
    private PolishPromptProfile _profile;
    private int[] _userTailTokens = Array.Empty<int>();
    private LlamaNative.GgmlAbortCallback? _abortDelegate;
    private int _abortFlag;
    private bool _usingIntegratedGpu;
    private bool _disposed;

    public PolishModelInfo Model { get; }
    public int NumThreads { get; }
    public bool UsingGpu { get; private set; }
    public string ComputeBackend { get; private set; } = "CPU";
    public string? GpuDeviceDescription { get; private set; }
    public string? SkippedIntegratedGpu { get; private set; }
    public int SystemPromptTokens => _prefixLen;
    public bool ThinkingDisabled => _disableThinking;

    public static GpuAccelerationPreference ParseGpuPreference(string? mode) => (mode ?? "auto").Trim().ToLowerInvariant() switch
    {
        "on" => GpuAccelerationPreference.On,
        "off" => GpuAccelerationPreference.Off,
        _ => GpuAccelerationPreference.Auto,
    };

    /// <summary>探测本机是否具备可用 Vulkan GPU 加速后端。</summary>
    public static bool IsVulkanGpuAvailable(out string? deviceDescription, out bool isIntegrated)
    {
        var p = LlamaNative.ProbeGpuDevice();
        deviceDescription = p.Description;
        isIntegrated = p.IsIntegrated;
        return p.Available;
    }

    public LlamaTextPolisher(PolishModelInfo model, string modelsDir, int numThreads, GpuAccelerationPreference gpuPreference = GpuAccelerationPreference.Auto)
        : this(model, modelsDir, numThreads, gpuPreference, gpuLayersOverride: null, flashAttnOverride: null) { }

    internal LlamaTextPolisher(PolishModelInfo model, string modelsDir, int numThreads, GpuAccelerationPreference gpuPreference, int? gpuLayersOverride, int? flashAttnOverride)
    {
        Model = model;
        NumThreads = Math.Max(1, numThreads);
        var path = model.FileIn(modelsDir);
        if (!File.Exists(path)) throw new FileNotFoundException($"轻度润色模型文件不存在: {model.FileName}", path);

        LlamaNative.EnsureInitialized();

        bool tryGpu = false;
        LlamaNative.GpuProbeInfo gpuInfo = default;
        if (gpuPreference != GpuAccelerationPreference.Off)
        {
            gpuInfo = LlamaNative.ProbeGpuDevice();
            if (gpuInfo.Available)
            {
                if (gpuPreference == GpuAccelerationPreference.On)
                {
                    tryGpu = true;
                }
                else if (!gpuInfo.IsIntegrated && gpuInfo.TotalBytes >= 2000UL * 1024 * 1024)
                {
                    // Auto 策略：独立显卡（≥2GB 独立显存）自动启用 Vulkan 加速
                    tryGpu = true;
                }
                else if (gpuInfo.IsIntegrated)
                {
                    // Auto 策略：共享内存核显（如 Intel Iris Xe 无 DP4a 矩阵核）在 1.5B 解码实测慢于 AVX2/AVX-512 CPU 且多占 ~1GB 内存，
                    // 自动保留 CPU FlashAttn 最优通道，避免任何负优化
                    SkippedIntegratedGpu = gpuInfo.Description;
                }
            }
        }

        if (tryGpu)
        {
            try
            {
                InitializeBackend(path, useGpu: true, gpuLayersOverride, flashAttnOverride);
                UsingGpu = true;
                _usingIntegratedGpu = gpuInfo.IsIntegrated;
                GpuDeviceDescription = gpuInfo.Description;
                ComputeBackend = $"Vulkan {(gpuInfo.IsIntegrated ? "核显" : "独显")} ({gpuInfo.Description})";
                return;
            }
            catch (Exception ex)
            {
                Log.Warn($"Vulkan GPU 加速初始化失败，自动静默回退至 CPU {NumThreads} 线程: {ex.GetType().Name}: {ex.Message}");
                CleanupHandles();
            }
        }

        try
        {
            InitializeBackend(path, useGpu: false, gpuLayersOverride: 0, flashAttnOverride);
            UsingGpu = false;
            _usingIntegratedGpu = false;
            GpuDeviceDescription = null;
            ComputeBackend = $"CPU ({NumThreads} 线程 · FlashAttn)";
        }
        catch
        {
            CleanupHandles();
            throw;
        }
    }

    private void InitializeBackend(string path, bool useGpu, int? gpuLayersOverride = null, int? flashAttnOverride = null)
    {
        var mparams = LlamaNative.llama_model_default_params();
        // v2.4.0：启用 Vulkan 时全层卸载至核显/独显（NGpuLayers=99），否则纯 CPU（NGpuLayers=0）
        mparams.NGpuLayers = useGpu ? (gpuLayersOverride ?? 99) : 0;
        mparams.LoadMode = LlamaNative.LLAMA_LOAD_MODE_MMAP;

        IntPtr rawModel = LlamaNative.llama_model_load_from_file(path, mparams);
        if (rawModel == IntPtr.Zero) throw new InvalidOperationException($"无法加载 GGUF 润色模型: {path}");
        _model = new SafeLlamaModelHandle(rawModel);

        _vocab = new BorrowedNativeView(LlamaNative.llama_model_get_vocab(_model.RawHandle));
        _vocabSize = LlamaNative.llama_vocab_n_tokens(_vocab.RawHandle);

        var cparams = LlamaNative.llama_context_default_params();
        cparams.NCtx = ContextSize;
        cparams.NBatch = BatchSize;
        cparams.NUbatch = BatchSize;
        cparams.NSeqMax = 1;
        cparams.NThreads = NumThreads;
        cparams.NThreadsBatch = NumThreads;
        cparams.FlashAttnType = flashAttnOverride ?? LlamaNative.LLAMA_FLASH_ATTN_TYPE_ENABLED;
        cparams.OffloadKqv = useGpu ? (byte)1 : (byte)0;
        cparams.OpOffload = useGpu ? (byte)1 : (byte)0;
        cparams.NoPerf = 1;

        IntPtr rawCtx = LlamaNative.llama_init_from_model(_model.RawHandle, cparams);
        if (rawCtx == IntPtr.Zero) throw new InvalidOperationException("创建 llama_context 失败");
        _ctx = new SafeLlamaContextHandle(rawCtx);

        IntPtr rawBatch = LlamaNative.llama_batch_ext_init(_ctx.RawHandle);
        if (rawBatch == IntPtr.Zero) throw new InvalidOperationException("创建 llama_batch_ext 失败");
        _batch = new SafeLlamaBatchExtHandle(rawBatch);

        _abortDelegate = OnAbortCheck;
        LlamaNative.llama_set_abort_callback(_ctx.RawHandle, Marshal.GetFunctionPointerForDelegate(_abortDelegate), IntPtr.Zero);

        _disableThinking = Model.DisableThinking || DetectQwen3Thinking(Model.FileName);
        _profile = Model.PromptProfile != PolishPromptProfile.GeneralInstruct
            ? Model.PromptProfile
            : PolishModelCatalog.DetectPromptProfile(Model.FileName);

        // 按模型协议预计算并缓存固定 System Prompt KV Cache（FR-46）
        var prefixSb = new StringBuilder();
        if (_profile == PolishPromptProfile.ChineseTextCorrection)
        {
            prefixSb.Append("<|im_start|>system\n").Append(CtcSystemPrompt).Append("<|im_end|>\n");
            prefixSb.Append("<|im_start|>user\n文本纠错：\n");
        }
        else if (_profile == PolishPromptProfile.AsrCorrectorSft)
        {
            prefixSb.Append("<|im_start|>system\n").Append(SftSystemPrompt).Append("<|im_end|>\n");
            prefixSb.Append("<|im_start|>user\n");
        }
        else
        {
            prefixSb.Append("<|im_start|>system\n").Append(SystemPrompt).Append("<|im_end|>\n");
            foreach (var (u, a) in FewShotExamples)
            {
                prefixSb.Append("<|im_start|>user\n").Append(u).Append("<|im_end|>\n");
                prefixSb.Append("<|im_start|>assistant\n");
                if (_disableThinking) prefixSb.Append("<think>\n\n</think>\n\n");
                prefixSb.Append(a).Append("<|im_end|>\n");
            }
            prefixSb.Append("<|im_start|>user\n");
        }
        string sysPrefix = prefixSb.ToString();
        var sysTokens = Tokenize(sysPrefix, addSpecial: true, parseSpecial: true);
        if (sysTokens.Length == 0 || sysTokens.Length > ContextSize - 256)
            throw new InvalidOperationException($"System Prompt token 数异常: {sysTokens.Length}");

        int rc = EvalTokens(sysTokens, startPos: 0, allLogits: false);
        if (rc != 0) throw new InvalidOperationException($"System Prompt KV Cache 预填充失败: rc={rc}");
        _prefixLen = sysTokens.Length;

        // 用户消息后的固定模板后缀：Qwen3 显式注入空 <think>\n\n</think>\n\n 强制关闭思考模式（FR-45 / PRD 6.5）
        string tail = _disableThinking
            ? "<|im_end|>\n<|im_start|>assistant\n<think>\n\n</think>\n\n"
            : "<|im_end|>\n<|im_start|>assistant\n";
        _userTailTokens = Tokenize(tail, addSpecial: false, parseSpecial: true);
    }

    private bool DetectQwen3Thinking(string fileName)
    {
        if (fileName.Contains("qwen3", StringComparison.OrdinalIgnoreCase)) return true;
        // 也可通过分词器是否把 "<think>" 识别为单个特殊 token 来自动判定
        var toks = Tokenize("<think>", addSpecial: false, parseSpecial: true);
        return toks.Length == 1;
    }

    private bool OnAbortCheck(IntPtr _) => Volatile.Read(ref _abortFlag) != 0;

    private void CleanupHandles()
    {
        // 严格按依赖逆序释放：batch -> ctx -> model
        _batch?.Dispose();
        _batch = null;
        _ctx?.Dispose();
        _ctx = null;
        _model?.Dispose();
        _model = null;
        _vocab = BorrowedNativeView.Zero;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            Volatile.Write(ref _abortFlag, 1);
            CleanupHandles();
        }
        GC.SuppressFinalize(this);
    }
}
