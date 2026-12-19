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
public sealed unsafe class LlamaTextPolisher : ITextPolisher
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

    public PolishCallResult Polish(string rawText, PolishOptions options, CancellationToken ct = default)
    {
        var swTotal = Stopwatch.StartNew();
        if (string.IsNullOrWhiteSpace(rawText))
            return new PolishCallResult { Text = "", ElapsedMs = 0 };

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            Volatile.Write(ref _abortFlag, 0);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (options.TimeoutMs > 0) timeoutCts.CancelAfter(options.TimeoutMs);
            using var reg = timeoutCts.Token.Register(() => Volatile.Write(ref _abortFlag, 1));

            try
            {
                // 1. 清空用户区与输出区 KV Cache，完整复用 [0, _prefixLen) 的 System Prompt KV Cache（FR-46）
                var mem = LlamaNative.llama_get_memory(_ctx!.RawHandle);
                LlamaNative.llama_memory_seq_rm(mem, 0, _prefixLen, -1);

                // 2. 分词用户原稿（可选带光标前文语境），并组装 [ctxPrefixTokens + rawTokens + assistantHeaderTokens]
                var swPrefill = Stopwatch.StartNew();
                var rawTrimmed = rawText.Trim();
                var rawTokens = Tokenize(rawTrimmed, addSpecial: false, parseSpecial: false);
                if (rawTokens.Length == 0)
                    return new PolishCallResult { Text = rawTrimmed, ElapsedMs = swTotal.Elapsed.TotalMilliseconds };

                // v2.0.0 经验保护：1.5B SFT 训练语料带 <ctx> 时原稿最小长度为 12 字；
                // 实测原稿 ≤ 5 个有效字时注入 <ctx> 易被长上文淹没并复述上文，极短句由 ContextualConfusableResolver 零延迟精准消歧。
                bool allowSftContext = _profile != PolishPromptProfile.AsrCorrectorSft ||
                                       PolishRouter.CountContentChars(rawTrimmed) >= 6;
                var trimmedCtx = allowSftContext
                    ? SessionContextMemory.TrimContext(options.CursorContext, MaxPolisherContextChars)
                    : "";
                var candList = allowSftContext && options.CandidateHotwords is { Count: > 0 }
                    ? options.CandidateHotwords.Where(w => !string.IsNullOrWhiteSpace(w)).Distinct(StringComparer.Ordinal).Take(5).ToList()
                    : null;
                var candHint = candList is { Count: > 0 } ? $"可能涉及专词：{string.Join("、", candList)}" : "";
                var combinedCtx = (trimmedCtx.Length > 0, candHint.Length > 0) switch
                {
                    (true, true) => $"{trimmedCtx}；{candHint}",
                    (true, false) => trimmedCtx,
                    (false, true) => candHint,
                    _ => "",
                };

                int[] ctxPrefixTokens;
                int[] lookupSourceTokens;
                int expectedOutBasisTokens;
                if (combinedCtx.Length > 0)
                {
                    if (_profile == PolishPromptProfile.ChineseTextCorrection)
                    {
                        // CTC 纠错模型按自然连续中文训练：仅拼接纯文本上文，输出后再精准剥离上文前缀
                        if (trimmedCtx.Length > 0)
                        {
                            ctxPrefixTokens = Tokenize(trimmedCtx, addSpecial: false, parseSpecial: false);
                            lookupSourceTokens = new int[ctxPrefixTokens.Length + rawTokens.Length];
                            Array.Copy(ctxPrefixTokens, 0, lookupSourceTokens, 0, ctxPrefixTokens.Length);
                            Array.Copy(rawTokens, 0, lookupSourceTokens, ctxPrefixTokens.Length, rawTokens.Length);
                            expectedOutBasisTokens = lookupSourceTokens.Length;
                        }
                        else
                        {
                            ctxPrefixTokens = Array.Empty<int>();
                            lookupSourceTokens = rawTokens;
                            expectedOutBasisTokens = rawTokens.Length;
                        }
                    }
                    else if (_profile == PolishPromptProfile.AsrCorrectorSft)
                    {
                        // SFT 模型已专项训练 <ctx>...</ctx> 语境理解与零复述，直接复用该通道注入光标前文与 R-05 候选专词
                        ctxPrefixTokens = Tokenize($"<ctx>{combinedCtx}</ctx>\n", addSpecial: false, parseSpecial: false);
                        lookupSourceTokens = rawTokens;
                        expectedOutBasisTokens = rawTokens.Length;
                    }
                    else
                    {
                        ctxPrefixTokens = Tokenize($"【前文】{combinedCtx}\n【口述】", addSpecial: false, parseSpecial: false);
                        lookupSourceTokens = rawTokens;
                        expectedOutBasisTokens = rawTokens.Length;
                    }
                }
                else
                {
                    ctxPrefixTokens = Array.Empty<int>();
                    lookupSourceTokens = rawTokens;
                    expectedOutBasisTokens = rawTokens.Length;
                }

                int available = (int)ContextSize - _prefixLen - ctxPrefixTokens.Length - _userTailTokens.Length - 16;
                if (available <= 16)
                    return new PolishCallResult { Error = "上下文空间不足", ElapsedMs = swTotal.Elapsed.TotalMilliseconds };

                // 单段若极端过长，保护上下文不越界
                int maxRawAllowed = Math.Max(32, available / 2);
                if (rawTokens.Length > maxRawAllowed)
                    return new PolishCallResult { Error = "输入超长，跳过润色", ElapsedMs = swTotal.Elapsed.TotalMilliseconds };

                var promptTokens = new int[ctxPrefixTokens.Length + rawTokens.Length + _userTailTokens.Length];
                if (ctxPrefixTokens.Length > 0)
                    Array.Copy(ctxPrefixTokens, 0, promptTokens, 0, ctxPrefixTokens.Length);
                Array.Copy(rawTokens, 0, promptTokens, ctxPrefixTokens.Length, rawTokens.Length);
                Array.Copy(_userTailTokens, 0, promptTokens, ctxPrefixTokens.Length + rawTokens.Length, _userTailTokens.Length);

                int rc = EvalTokens(promptTokens, startPos: _prefixLen, allLogits: false);
                double prefillMs = swPrefill.Elapsed.TotalMilliseconds;
                if (rc == 2 || timeoutCts.IsCancellationRequested)
                    return MakeTimeout(swTotal, prefillMs, 0, rawTokens.Length, 0, 1);
                if (rc != 0)
                    return new PolishCallResult { Error = $"prefill 失败: rc={rc}", ElapsedMs = swTotal.Elapsed.TotalMilliseconds, InputTokens = rawTokens.Length };

                int curPos = _prefixLen + promptTokens.Length;
                // PRD 6.5: 限制 max_tokens ≤ 预期输出基准 token 数的 1.3 倍（短句保留最小标点余量，不超过剩余上下文）
                int maxNewTokens = (int)Math.Floor(expectedOutBasisTokens * options.MaxOutputTokenRatio) + 6;
                maxNewTokens = Math.Clamp(maxNewTokens, 16, Math.Min(options.HardMaxTokens, (int)ContextSize - curPos - 2));

                // 3. 贪心解码（温度 0），支持 FR-46 查找式投机解码（Prompt Lookup Decoding）
                var swDecode = Stopwatch.StartNew();
                var generated = new List<int>(maxNewTokens);
                int forwardPasses = 1; // prefill 算 1 次
                int draftProposed = 0;
                int draftAccepted = 0;
                int lookupCursor = 0;

                int nextTok = ArgMaxLogits(-1);
                while (generated.Count < maxNewTokens)
                {
                    if (timeoutCts.IsCancellationRequested)
                        return MakeTimeout(swTotal, prefillMs, swDecode.Elapsed.TotalMilliseconds, rawTokens.Length, generated.Count, forwardPasses);

                    if (LlamaNative.llama_vocab_is_eog(_vocab.RawHandle, nextTok)) break;
                    generated.Add(nextTok);
                    if (generated.Count >= maxNewTokens) break;

                    // 查找式投机草稿（Prompt Lookup Decoding）：从原文 token 序列匹配后续 n-gram
                    // 注意：共享内存核显强制开启 Vulkan 时多 token 验证走非 DP4a GEMM 会严重拖慢，自动关闭 Lookup 保持单 token mmv 通路
                    bool allowLookup = options.LookupDecoding && !_usingIntegratedGpu;
                    int[] draft = allowLookup
                        ? FindLookupDraft(lookupSourceTokens, generated, ref lookupCursor, Math.Min(options.LookupDraftMax, maxNewTokens - generated.Count - 1))
                        : Array.Empty<int>();

                    if (draft.Length == 0)
                    {
                        // 单 token 解码
                        int stepRc = EvalSingleToken(nextTok, curPos);
                        forwardPasses++;
                        if (stepRc == 2 || timeoutCts.IsCancellationRequested)
                            return MakeTimeout(swTotal, prefillMs, swDecode.Elapsed.TotalMilliseconds, rawTokens.Length, generated.Count, forwardPasses);
                        if (stepRc != 0)
                            return new PolishCallResult { Error = $"decode 失败: rc={stepRc}", ElapsedMs = swTotal.Elapsed.TotalMilliseconds };
                        curPos++;
                        nextTok = ArgMaxLogits(-1);
                    }
                    else
                    {
                        // 一次前向评估 [nextTok, draft[0], ..., draft[k-1]] 并验证每个位置的贪心预测（数学上 100% 无损）
                        draftProposed += draft.Length;
                        int batchLen = 1 + draft.Length;
                        IntPtr batchPtr = _batch!.RawHandle;
                        IntPtr ctxPtr = _ctx!.RawHandle;
                        LlamaNative.llama_batch_ext_clear(batchPtr);
                        int p0 = curPos;
                        int i0 = LlamaNative.llama_batch_ext_add_token(batchPtr, 0, nextTok);
                        LlamaNative.llama_batch_ext_set_pos(batchPtr, i0, &p0);
                        LlamaNative.llama_batch_ext_set_output_logits(batchPtr, i0, true);
                        for (int k = 0; k < draft.Length; k++)
                        {
                            int pk = curPos + 1 + k;
                            int ik = LlamaNative.llama_batch_ext_add_token(batchPtr, 0, draft[k]);
                            LlamaNative.llama_batch_ext_set_pos(batchPtr, ik, &pk);
                            LlamaNative.llama_batch_ext_set_output_logits(batchPtr, ik, true);
                        }

                        int stepRc = LlamaNative.llama_process(ctxPtr, LlamaNative.LLAMA_PROCESS_TYPE_DECODE, batchPtr);
                        forwardPasses++;
                        if (stepRc == 2 || timeoutCts.IsCancellationRequested)
                            return MakeTimeout(swTotal, prefillMs, swDecode.Elapsed.TotalMilliseconds, rawTokens.Length, generated.Count, forwardPasses);
                        if (stepRc != 0)
                            return new PolishCallResult { Error = $"lookup decode 失败: rc={stepRc}", ElapsedMs = swTotal.Elapsed.TotalMilliseconds };

                        // 逐位验证草稿：第 0 位预测对应 draft[0]，第 m 位预测对应 draft[m]
                        int accepted = 0;
                        int correctedTok = -1;
                        bool hitEog = false;
                        for (int k = 0; k < draft.Length; k++)
                        {
                            int pred = ArgMaxLogits(k);
                            if (pred == draft[k])
                            {
                                if (LlamaNative.llama_vocab_is_eog(_vocab.RawHandle, pred))
                                {
                                    hitEog = true;
                                    break;
                                }
                                generated.Add(pred);
                                accepted++;
                                draftAccepted++;
                            }
                            else
                            {
                                correctedTok = pred;
                                break;
                            }
                        }

                        if (hitEog)
                        {
                            // 回滚多余草稿的 KV，结束生成
                            LlamaNative.llama_memory_seq_rm(mem, 0, curPos + 1 + accepted, -1);
                            break;
                        }

                        if (accepted == draft.Length)
                        {
                            // 全部草稿命中！再取最后一个位置预测出的额外 token（单步最多推进 K+1 个 token）
                            curPos += batchLen;
                            nextTok = ArgMaxLogits(draft.Length);
                        }
                        else
                        {
                            // 仅保留已接受的 [curPos .. curPos + accepted]，回滚未命中的草稿 KV
                            int keepEnd = curPos + 1 + accepted;
                            LlamaNative.llama_memory_seq_rm(mem, 0, keepEnd, -1);
                            curPos = keepEnd;
                            nextTok = correctedTok;
                        }
                    }
                }

                double decodeMs = swDecode.Elapsed.TotalMilliseconds;
                string output = Detokenize(generated).Trim();
                // 某些场景下模型可能在首尾残留换行或回显【口述】标签，清理干净
                output = output.Replace("\r\n", " ").Replace('\n', ' ').Trim();
                if (output.StartsWith("【口述】", StringComparison.Ordinal)) output = output[4..].TrimStart();
                if (combinedCtx.Length > 0) output = RecognitionPipeline.StripEchoedContext(output, combinedCtx, rawTrimmed);
                if (trimmedCtx.Length > 0 && trimmedCtx != combinedCtx) output = RecognitionPipeline.StripEchoedContext(output, trimmedCtx, rawTrimmed);

                // v2.1.1 兜底防回退：若 SFT v1 对 6–11 字中等短句复述了长 <ctx> 导致剥离后为空，在剩余超时充足时自动无 <ctx> 重试一次
                if (output.Length == 0 && combinedCtx.Length > 0 && !timeoutCts.IsCancellationRequested &&
                    (options.TimeoutMs <= 0 || swTotal.ElapsedMilliseconds < options.TimeoutMs / 2))
                {
                    return PolishNoContextRetry(rawTrimmed, options, swTotal, ct);
                }

                return new PolishCallResult
                {
                    Text = output,
                    ElapsedMs = swTotal.Elapsed.TotalMilliseconds,
                    PrefillMs = prefillMs,
                    DecodeMs = decodeMs,
                    InputTokens = rawTokens.Length,
                    OutputTokens = generated.Count,
                    ForwardPasses = forwardPasses,
                    DraftProposedTokens = draftProposed,
                    DraftAcceptedTokens = draftAccepted,
                    TimedOut = false,
                };
            }
            catch (OperationCanceledException)
            {
                return MakeTimeout(swTotal, 0, 0, 0, 0, 0);
            }
            catch (Exception e)
            {
                Log.Warn($"本地轻度润色异常: {e.GetType().Name}");
                return new PolishCallResult
                {
                    Error = e.Message,
                    ElapsedMs = swTotal.Elapsed.TotalMilliseconds,
                };
            }
            finally
            {
                Volatile.Write(ref _abortFlag, 0);
            }
        }
    }

    private PolishCallResult PolishNoContextRetry(string rawTrimmed, PolishOptions options, Stopwatch swTotal, CancellationToken ct)
    {
        int remainMs = options.TimeoutMs > 0 ? Math.Max(400, options.TimeoutMs - (int)swTotal.ElapsedMilliseconds) : 0;
        var retry = Polish(rawTrimmed, options with { CursorContext = null, CandidateHotwords = null, TimeoutMs = remainMs }, ct);
        return retry with { ElapsedMs = swTotal.Elapsed.TotalMilliseconds };
    }

    private static PolishCallResult MakeTimeout(Stopwatch sw, double prefillMs, double decodeMs, int inTok, int outTok, int passes) => new()
    {
        TimedOut = true,
        ElapsedMs = sw.Elapsed.TotalMilliseconds,
        PrefillMs = prefillMs,
        DecodeMs = decodeMs,
        InputTokens = inTok,
        OutputTokens = outTok,
        ForwardPasses = passes,
    };

    /// <summary>
    /// 查找式投机草稿（Prompt Lookup Decoding）：
    /// 用已生成序列末尾的 n-gram（优先 3-gram → 2-gram → 1-gram）在原文 token 序列中检索匹配位置，
    /// 优先选择游标附近（顺序推进）的匹配，返回紧随其后的最多 maxDraft 个 token 作为候选草稿。
    /// </summary>
    internal static int[] FindLookupDraft(int[] rawTokens, List<int> generated, ref int cursor, int maxDraft)
    {
        if (maxDraft <= 0 || rawTokens.Length < 2 || generated.Count == 0) return Array.Empty<int>();
        int maxN = Math.Min(3, generated.Count);
        for (int n = maxN; n >= 1; n--)
        {
            // 先从 cursor 往后找（顺序复写时命中率最高），找不到再从头找
            int hit = SearchNgram(rawTokens, generated, n, Math.Max(0, cursor - n), rawTokens.Length - n);
            if (hit < 0 && cursor > n)
                hit = SearchNgram(rawTokens, generated, n, 0, Math.Min(cursor - n, rawTokens.Length - n));
            if (hit >= 0)
            {
                int start = hit + n;
                int take = Math.Min(maxDraft, rawTokens.Length - start);
                if (take <= 0) continue;
                cursor = start;
                var draft = new int[take];
                Array.Copy(rawTokens, start, draft, 0, take);
                return draft;
            }
        }
        return Array.Empty<int>();
    }

    private static int SearchNgram(int[] raw, List<int> gen, int n, int from, int toExclusive)
    {
        int genStart = gen.Count - n;
        int lastTok = gen[^1];
        for (int i = from; i < toExclusive; i++)
        {
            if (raw[i + n - 1] != lastTok) continue;
            bool match = true;
            for (int k = 0; k < n - 1; k++)
            {
                if (raw[i + k] != gen[genStart + k]) { match = false; break; }
            }
            if (match) return i;
        }
        return -1;
    }

    private int EvalTokens(int[] tokens, int startPos, bool allLogits)
    {
        IntPtr batchPtr = _batch!.RawHandle;
        IntPtr ctxPtr = _ctx!.RawHandle;
        int offset = 0;
        while (offset < tokens.Length)
        {
            int chunk = Math.Min((int)BatchSize, tokens.Length - offset);
            LlamaNative.llama_batch_ext_clear(batchPtr);
            for (int i = 0; i < chunk; i++)
            {
                int pos = startPos + offset + i;
                int idx = LlamaNative.llama_batch_ext_add_token(batchPtr, 0, tokens[offset + i]);
                LlamaNative.llama_batch_ext_set_pos(batchPtr, idx, &pos);
                bool needLogit = allLogits || (offset + i == tokens.Length - 1);
                if (needLogit) LlamaNative.llama_batch_ext_set_output_logits(batchPtr, idx, true);
            }
            int rc = LlamaNative.llama_process(ctxPtr, LlamaNative.LLAMA_PROCESS_TYPE_DECODE, batchPtr);
            if (rc != 0) return rc;
            offset += chunk;
        }
        return 0;
    }

    private int EvalSingleToken(int token, int pos)
    {
        IntPtr batchPtr = _batch!.RawHandle;
        IntPtr ctxPtr = _ctx!.RawHandle;
        LlamaNative.llama_batch_ext_clear(batchPtr);
        int idx = LlamaNative.llama_batch_ext_add_token(batchPtr, 0, token);
        LlamaNative.llama_batch_ext_set_pos(batchPtr, idx, &pos);
        LlamaNative.llama_batch_ext_set_output_logits(batchPtr, idx, true);
        return LlamaNative.llama_process(ctxPtr, LlamaNative.LLAMA_PROCESS_TYPE_DECODE, batchPtr);
    }

    private int ArgMaxLogits(int idx)
    {
        float* logits = LlamaNative.llama_get_logits_ith(_ctx!.RawHandle, idx);
        if (logits == null) throw new InvalidOperationException($"无法读取 logits[{idx}]");
        return ArgMaxSpan(new ReadOnlySpan<float>(logits, _vocabSize));
    }

    /// <summary>v2.3.0 SIMD 向量化 ArgMax（AVX2 一次比较 8 个 float，严格保持与标量版一致的最小下标平局规则）。</summary>
    internal static int ArgMaxSpan(ReadOnlySpan<float> values)
    {
        int n = values.Length;
        if (n <= 0) return 0;

        float bestVal = values[0];
        int i = 0;

        if (Vector.IsHardwareAccelerated && n >= Vector<float>.Count * 4)
        {
            int stride = Vector<float>.Count;
            var vMax0 = new Vector<float>(values.Slice(0, stride));
            var vMax1 = new Vector<float>(values.Slice(stride, stride));
            var vMax2 = new Vector<float>(values.Slice(stride * 2, stride));
            var vMax3 = new Vector<float>(values.Slice(stride * 3, stride));
            i = stride * 4;
            int limit = n - stride * 4;
            while (i <= limit)
            {
                vMax0 = Vector.Max(vMax0, new Vector<float>(values.Slice(i, stride)));
                vMax1 = Vector.Max(vMax1, new Vector<float>(values.Slice(i + stride, stride)));
                vMax2 = Vector.Max(vMax2, new Vector<float>(values.Slice(i + stride * 2, stride)));
                vMax3 = Vector.Max(vMax3, new Vector<float>(values.Slice(i + stride * 3, stride)));
                i += stride * 4;
            }
            var vMax = Vector.Max(Vector.Max(vMax0, vMax1), Vector.Max(vMax2, vMax3));
            while (i <= n - stride)
            {
                vMax = Vector.Max(vMax, new Vector<float>(values.Slice(i, stride)));
                i += stride;
            }
            bestVal = vMax[0];
            for (int k = 1; k < stride; k++)
                if (vMax[k] > bestVal) bestVal = vMax[k];
            for (; i < n; i++)
                if (values[i] > bestVal) bestVal = values[i];

            if (float.IsFinite(bestVal))
            {
                var target = new Vector<float>(bestVal);
                int j = 0;
                int vLimit = n - stride;
                while (j <= vLimit)
                {
                    if (Vector.EqualsAny(new Vector<float>(values.Slice(j, stride)), target))
                    {
                        for (int k = 0; k < stride; k++)
                            if (values[j + k] == bestVal) return j + k;
                    }
                    j += stride;
                }
                for (; j < n; j++)
                    if (values[j] == bestVal) return j;
            }
        }

        // 标量兜底（含短切片或异常 NaN 防御）
        int bestId = 0;
        bestVal = values[0];
        for (int k = 1; k < n; k++)
        {
            float v = values[k];
            if (v > bestVal) { bestVal = v; bestId = k; }
        }
        return bestId;
    }

    private int[] Tokenize(string text, bool addSpecial, bool parseSpecial)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length == 0) return Array.Empty<int>();
        fixed (byte* pText = bytes)
        {
            int cap = bytes.Length + 16;
            var buf = new int[cap];
            fixed (int* pTok = buf)
            {
                int n = LlamaNative.llama_tokenize(_vocab.RawHandle, pText, bytes.Length, pTok, cap, addSpecial, parseSpecial);
                if (n < 0)
                {
                    cap = -n + 4;
                    buf = new int[cap];
                    fixed (int* pTok2 = buf)
                        n = LlamaNative.llama_tokenize(_vocab.RawHandle, pText, bytes.Length, pTok2, cap, addSpecial, parseSpecial);
                }
                if (n <= 0) return Array.Empty<int>();
                var res = new int[n];
                Array.Copy(buf, res, n);
                return res;
            }
        }
    }

    private string Detokenize(List<int> tokens)
    {
        if (tokens.Count == 0) return "";
        using var ms = new MemoryStream(tokens.Count * 4);
        var pieceBuf = new byte[256];
        foreach (var tok in tokens)
        {
            int n;
            fixed (byte* p = pieceBuf)
                n = LlamaNative.llama_token_to_piece(_vocab.RawHandle, tok, p, pieceBuf.Length, 0, special: false);
            if (n < 0)
            {
                var bigger = new byte[-n + 4];
                fixed (byte* p = bigger)
                    n = LlamaNative.llama_token_to_piece(_vocab.RawHandle, tok, p, bigger.Length, 0, special: false);
                if (n > 0) ms.Write(bigger, 0, n);
            }
            else if (n > 0)
            {
                ms.Write(pieceBuf, 0, n);
            }
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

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
