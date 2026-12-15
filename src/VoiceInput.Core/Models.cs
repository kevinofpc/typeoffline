namespace VoiceInput.Core;

public enum ModelKind { Qwen3Asr, SenseVoice, Paraformer, ZipformerCtc, FunAsrNano, StreamingZipformer, StreamingParaformer }

/// <summary>模型描述（PRD 6.4）。</summary>
public sealed record ModelInfo(
    string Id,
    string DisplayName,
    ModelKind Kind,
    string DirName,
    string[] RequiredFiles,
    string License,
    bool LicenseConfirmed,
    bool SupportsHotwords,
    bool Streaming)
{
    public string DirIn(string modelsDir) => Path.Combine(modelsDir, DirName);

    public bool IsInstalled(string modelsDir) =>
        RequiredFiles.All(f => File.Exists(Path.Combine(modelsDir, DirName, f)) || Directory.Exists(Path.Combine(modelsDir, DirName, f)));
}

/// <summary>已知模型列表。换模型只改这里或配置，不改识别代码（FR-09）。</summary>
public static class ModelCatalog
{
    public const string VadFile = "silero_vad.onnx";
    public const string DenoiserFile = "gtcrn_simple.onnx";
    public const string SpeakerModelFile = "3dspeaker_speech_campplus_sv_zh-cn_16k-common.onnx";

    public static readonly ModelInfo Qwen3 = new(
        "qwen3-asr-0.6b", "Qwen3-ASR 0.6B（准确）", ModelKind.Qwen3Asr,
        "sherpa-onnx-qwen3-asr-0.6B-int8-2026-03-25",
        new[] { "conv_frontend.onnx", "encoder.int8.onnx", "decoder.int8.onnx", "tokenizer" },
        "Apache-2.0", true, true, false);

    public static readonly ModelInfo SenseVoice = new(
        "sensevoice-small", "SenseVoice Small（快速）", ModelKind.SenseVoice,
        "sherpa-onnx-sense-voice-zh-en-ja-ko-yue-2024-07-17",
        new[] { "model.int8.onnx", "tokens.txt" },
        "FunASR 模型协议（已确认允许商用）", true, false, false);

    public static readonly ModelInfo ParaformerZh = new(
        "paraformer-zh", "Paraformer 中文大杯（语感增强）", ModelKind.Paraformer,
        "sherpa-onnx-paraformer-zh-2023-09-14",
        new[] { "model.int8.onnx", "tokens.txt" },
        "Apache-2.0 / FunASR 模型协议（已确认允许商用）", true, false, false);

    public static readonly ModelInfo SenseVoice2025 = new(
        "sensevoice-small-2025", "SenseVoice Small 2025-09（快速，对比）", ModelKind.SenseVoice,
        "sherpa-onnx-sense-voice-zh-en-ja-ko-yue-int8-2025-09-09",
        new[] { "model.int8.onnx", "tokens.txt" },
        "FunASR 模型协议（已确认允许商用）", true, false, false);

    public static readonly ModelInfo ZipformerCtc = new(
        "zipformer-ctc-zh", "Zipformer CTC 中文（备选）", ModelKind.ZipformerCtc,
        "sherpa-onnx-zipformer-ctc-zh-int8-2025-07-03",
        new[] { "model.int8.onnx", "tokens.txt" },
        "icefall（Apache-2.0，训练数据许可需核对）", false, false, false);

    public static readonly ModelInfo FunAsrNano = new(
        "funasr-nano", "Fun-ASR-Nano（准确率参照，仅基准测试）", ModelKind.FunAsrNano,
        "sherpa-onnx-funasr-nano-int8-2025-12-30",
        new[] { "encoder_adaptor.int8.onnx", "llm.int8.onnx", "embedding.int8.onnx", "Qwen3-0.6B" },
        "说法不一，不进安装包", false, false, false);

    public static readonly ModelInfo StreamingZipformer = new(
        "streaming-zipformer-zh", "流式 Zipformer 中文（预览）", ModelKind.StreamingZipformer,
        "sherpa-onnx-streaming-zipformer-zh-int8-2025-06-30",
        new[] { "encoder.int8.onnx", "decoder.onnx", "joiner.int8.onnx", "tokens.txt" },
        "icefall（需核对）", false, false, true);

    public static readonly ModelInfo StreamingParaformer = new(
        "streaming-paraformer-bilingual", "流式 Paraformer 中英（预览）", ModelKind.StreamingParaformer,
        "sherpa-onnx-streaming-paraformer-bilingual-zh-en",
        new[] { "encoder.int8.onnx", "decoder.int8.onnx", "tokens.txt" },
        "FunASR 模型协议（商用待确认）", false, false, true);

    public static readonly IReadOnlyList<ModelInfo> Offline = new[] { Qwen3, SenseVoice, ParaformerZh, SenseVoice2025, ZipformerCtc, FunAsrNano };
    public static readonly IReadOnlyList<ModelInfo> Preview = new[] { StreamingZipformer, StreamingParaformer };
    public static IEnumerable<ModelInfo> All => Offline.Concat(Preview);

    public static ModelInfo? Find(string id) => All.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>可在产品中使用的定稿模型（不含仅基准用的参照模型）。</summary>
    public static IEnumerable<ModelInfo> ProductOffline => Offline.Where(m => m.Kind != ModelKind.FunAsrNano);

    public static IEnumerable<ModelInfo> Installed(string modelsDir, IEnumerable<ModelInfo> from) => from.Where(m => m.IsInstalled(modelsDir));

    public static string VadPath(string modelsDir) => Path.Combine(modelsDir, VadFile);
    public static string DenoiserPath(string modelsDir) => Path.Combine(modelsDir, DenoiserFile);
    public static string SpeakerModelPath(string modelsDir) => Path.Combine(modelsDir, SpeakerModelFile);
    public static bool HasDenoiser(string modelsDir) => !string.IsNullOrEmpty(modelsDir) && File.Exists(DenoiserPath(modelsDir));
    public static bool HasSpeakerModel(string modelsDir) => !string.IsNullOrEmpty(modelsDir) && File.Exists(SpeakerModelPath(modelsDir));
}

/// <summary>轻度润色 / 纠错 GGUF 模型对应的提示词协议。</summary>
public enum PolishPromptProfile
{
    /// <summary>通用指令微调基座（如 Qwen2.5-0.5B/1.5B-Instruct、Qwen3-0.6B），使用系统规则 + 少样本示例。</summary>
    GeneralInstruct,
    /// <summary>中文文本纠错专项微调模型（如 shibing624/chinese-text-correction-1.5b），使用原生“文本纠错：\n”短模板。</summary>
    ChineseTextCorrection,
    /// <summary>typeoffline 语音输入专项 LoRA/SFT 微调模型（*asr-correct* / *typeoffline-polish*），零样本精简指令 + &lt;ctx&gt; 上文协议。</summary>
    AsrCorrectorSft,
}

/// <summary>FR-45 离线本地轻度润色 GGUF 模型描述（PRD 6.4）。</summary>
public sealed record PolishModelInfo(
    string Id,
    string DisplayName,
    string FileName,
    string License,
    bool LicenseConfirmed,
    bool DisableThinking,
    PolishPromptProfile PromptProfile = PolishPromptProfile.GeneralInstruct)
{
    public const string SubDir = "polish";

    public string FileIn(string modelsDir)
    {
        var inSub = Path.Combine(modelsDir, SubDir, FileName);
        if (File.Exists(inSub)) return inSub;
        var inRoot = Path.Combine(modelsDir, FileName);
        if (File.Exists(inRoot)) return inRoot;
        return Path.IsPathRooted(FileName) ? FileName : inSub;
    }

    public bool IsInstalled(string modelsDir) => File.Exists(FileIn(modelsDir));

    /// <summary>是否为 ≥1B 参数量的高精度大模型（用于自动调整长段切块长度，避免单块超时）。</summary>
    public bool IsLargeModel =>
        Id.Contains("1.5b", StringComparison.OrdinalIgnoreCase) ||
        Id.Contains("1.7b", StringComparison.OrdinalIgnoreCase) ||
        Id.Contains("3b", StringComparison.OrdinalIgnoreCase) ||
        FileName.Contains("1.5b", StringComparison.OrdinalIgnoreCase) ||
        FileName.Contains("1.7b", StringComparison.OrdinalIgnoreCase) ||
        FileName.Contains("3b", StringComparison.OrdinalIgnoreCase);
}

/// <summary>已知离线本地轻度润色候选模型（PRD 6.4，均为 Apache-2.0，支持任意自定义/微调 GGUF）。</summary>
public static class PolishModelCatalog
{
    public static readonly PolishModelInfo AsrCorrector_15B = new(
        "qwen2.5-1.5b-asr-correct-q4_k_m", "Qwen2.5-1.5B 语音专精纠错 SFT (Q4_K_M)",
        "qwen2.5-1.5b-asr-correct-q4_k_m.gguf", "Apache-2.0", true, DisableThinking: false,
        PolishPromptProfile.AsrCorrectorSft);

    public static readonly PolishModelInfo ChineseTextCorrection_15B = new(
        "chinese-text-correction-1.5b-q4_k_m", "Chinese-Text-Correction 1.5B 中文纠错专精 (Q4_K_M)",
        "chinese-text-correction-1.5b.Q4_K_M.gguf", "Apache-2.0", true, DisableThinking: false,
        PolishPromptProfile.ChineseTextCorrection);

    public static readonly PolishModelInfo Qwen25_05B = new(
        "qwen2.5-0.5b-instruct-q4_k_m", "Qwen2.5-0.5B-Instruct (Q4_K_M)",
        "qwen2.5-0.5b-instruct-q4_k_m.gguf", "Apache-2.0", true, DisableThinking: false,
        PolishPromptProfile.GeneralInstruct);

    public static readonly PolishModelInfo Qwen25_15B = new(
        "qwen2.5-1.5b-instruct-q4_k_m", "Qwen2.5-1.5B-Instruct 强纠错 (Q4_K_M)",
        "qwen2.5-1.5b-instruct-q4_k_m.gguf", "Apache-2.0", true, DisableThinking: false,
        PolishPromptProfile.GeneralInstruct);

    public static readonly PolishModelInfo Qwen3_06B = new(
        "qwen3-0.6b-q4_k_m", "Qwen3-0.6B 关思考 (Q4_K_M)",
        "Qwen3-0.6B-Q4_K_M.gguf", "Apache-2.0", true, DisableThinking: true,
        PolishPromptProfile.GeneralInstruct);

    public static readonly IReadOnlyList<PolishModelInfo> Known = new[]
    {
        AsrCorrector_15B, ChineseTextCorrection_15B, Qwen25_05B, Qwen25_15B, Qwen3_06B,
    };

    public static PolishPromptProfile DetectPromptProfile(string fileNameOrId)
    {
        if (fileNameOrId.Contains("asr-correct", StringComparison.OrdinalIgnoreCase) ||
            fileNameOrId.Contains("typeoffline-polish", StringComparison.OrdinalIgnoreCase))
            return PolishPromptProfile.AsrCorrectorSft;
        if (fileNameOrId.Contains("chinese-text-correction", StringComparison.OrdinalIgnoreCase))
            return PolishPromptProfile.ChineseTextCorrection;
        return PolishPromptProfile.GeneralInstruct;
    }

    public static PolishModelInfo? Find(string idOrFile) =>
        Known.FirstOrDefault(m =>
            string.Equals(m.Id, idOrFile, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(m.FileName, idOrFile, StringComparison.OrdinalIgnoreCase));

    /// <summary>发现目录中全部已安装的 GGUF 润色模型（含管理员或研发放入的专项微调 GGUF）。</summary>
    public static List<PolishModelInfo> Installed(string modelsDir)
    {
        var list = new List<PolishModelInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in Known)
        {
            if (m.IsInstalled(modelsDir) && seen.Add(m.FileName)) list.Add(m);
        }
        var sub = Path.Combine(modelsDir, PolishModelInfo.SubDir);
        if (Directory.Exists(sub))
        {
            foreach (var f in Directory.GetFiles(sub, "*.gguf").OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            {
                var name = Path.GetFileName(f);
                if (!seen.Add(name)) continue;
                var id = Path.GetFileNameWithoutExtension(name).ToLowerInvariant();
                bool isQwen3 = name.Contains("qwen3", StringComparison.OrdinalIgnoreCase);
                list.Add(new PolishModelInfo(id, name, name, "自定义/微调", true, isQwen3, DetectPromptProfile(name)));
            }
        }
        return list;
    }

    public static PolishModelInfo? Resolve(string modelsDir, string idOrFile)
    {
        if (string.IsNullOrWhiteSpace(idOrFile) || string.Equals(idOrFile, "auto", StringComparison.OrdinalIgnoreCase))
            return Installed(modelsDir).FirstOrDefault();
        var known = Find(idOrFile);
        if (known != null && known.IsInstalled(modelsDir)) return known;
        var all = Installed(modelsDir);
        var match = all.FirstOrDefault(m =>
            string.Equals(m.Id, idOrFile, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(m.FileName, idOrFile, StringComparison.OrdinalIgnoreCase));
        if (match != null) return match;
        if (File.Exists(idOrFile))
        {
            var name = Path.GetFileName(idOrFile);
            return new PolishModelInfo(Path.GetFileNameWithoutExtension(name), name, idOrFile, "自定义/微调", true,
                name.Contains("qwen3", StringComparison.OrdinalIgnoreCase), DetectPromptProfile(name));
        }
        return null;
    }
}
