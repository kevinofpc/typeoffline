using SherpaOnnx;
using VoiceInput.Text;

namespace VoiceInput.Core;

/// <summary>单段 ASR 识别的详细结果（含 SenseVoice 原生音频事件、语种、真实声学对数置信度、无语音概率与犹豫字位 Top-3 候选）。</summary>
public readonly record struct RecognitionOutput(
    string Text,
    string Event = "",
    string Lang = "",
    string Emotion = "",
    float? MeanLogProb = null,
    float NoSpeechProb = 0f,
    IReadOnlyList<AcousticTokenAlternative>? HesitantTokens = null);

/// <summary>
/// v2.2.0 / v2.4.0 SenseVoice 原生事件与低置信度噪声幻觉拒识过滤器（纯函数，零外部依赖）：
/// 1) 直接拦截 &lt;|NOSPEECH|&gt;；
/// 2) 对明确的非人声声学事件（&lt;|BGM|&gt;/&lt;|Applause|&gt;/&lt;|Laughter|&gt;/&lt;|Crying|&gt;/&lt;|Sneezing|&gt;/&lt;|Coughing|&gt;），
///    若仅产生极短幻觉字（≤6字）则直接拒识，避免轻音乐下说长句被误伤；
/// 3) v2.4.0 当直连 ONNX CTC 输出极短结果（≤4字）且帧头 P(&lt;|NOSPEECH|&gt;) ≥ 0.35 或真实 MeanLogProb 偏低时，判定为噪声幻觉拒识。
/// </summary>
public static class SenseVoiceRejectionFilter
{
    private static readonly HashSet<string> NonSpeechEvents = new(StringComparer.OrdinalIgnoreCase)
    {
        "<|BGM|>", "<|Applause|>", "<|Laughter|>", "<|Crying|>", "<|Sneezing|>", "<|Coughing|>",
        "BGM", "Applause", "Laughter", "Crying", "Sneezing", "Coughing",
    };

    public static bool ShouldReject(RecognitionOutput output, out string reason, float shortLowConfThreshold = -0.85f, float shortNoSpeechProbThreshold = 0.35f)
    {
        reason = "";
        var text = (output.Text ?? "").Trim();
        if (text.Length == 0) return false;

        var ev = (output.Event ?? "").Trim();
        if (ev.Equals("<|NOSPEECH|>", StringComparison.OrdinalIgnoreCase) ||
            ev.Equals("NOSPEECH", StringComparison.OrdinalIgnoreCase))
        {
            reason = "event_nospeech";
            return true;
        }

        int contentChars = CountContentChars(text);
        if (ev.Length > 0 && NonSpeechEvents.Contains(ev) && contentChars <= 6)
        {
            reason = "event_" + ev.Trim('<', '|', '>').ToLowerInvariant();
            return true;
        }

        if (contentChars <= 4 && output.NoSpeechProb >= shortNoSpeechProbThreshold)
        {
            reason = $"prob_nospeech:{output.NoSpeechProb:F2}";
            return true;
        }

        if (output.MeanLogProb.HasValue && contentChars <= 4 && output.MeanLogProb.Value < shortLowConfThreshold)
        {
            reason = $"low_conf:{output.MeanLogProb.Value:F2}";
            return true;
        }

        return false;
    }

    internal static int CountContentChars(string s)
    {
        int n = 0;
        foreach (char c in s)
        {
            if (char.IsLetterOrDigit(c) || (c >= '\u4E00' && c <= '\u9FFF')) n++;
        }
        return n;
    }
}

/// <summary>
/// FR-09 识别器接口：输入 16kHz float 音频和热词列表，输出文本。
/// 实现必须保证：识别器只创建一次并复用，每次识别新建一个 stream（PRD 6.5）。
/// </summary>
public interface IRecognizer : IDisposable
{
    ModelInfo Model { get; }
    int NumThreads { get; }
    bool SupportsHotwords { get; }
    string Recognize(float[] samples16k, IReadOnlyList<string> hotwords);

    /// <summary>
    /// 带上下文识别：context 是这段话之前的文字（光标前的已有文字、本次已识别的部分），帮助模型认对人名术语、接上语境。
    /// 不支持上下文的模型忽略它。
    /// </summary>
    string Recognize(float[] samples16k, IReadOnlyList<string> hotwords, string context) => Recognize(samples16k, hotwords);

    /// <summary>v2.2.0 带声学事件与置信度元数据的详细识别接口（默认回落到 Recognize）。</summary>
    RecognitionOutput RecognizeDetailed(float[] samples16k, IReadOnlyList<string> hotwords, string context = "") =>
        new(Recognize(samples16k, hotwords, context));

    /// <summary>带这些热词时，单段音频最长多少秒（受模型上下文长度限制）。默认 20 秒（FR-10）。</summary>
    double MaxChunkSeconds(IReadOnlyList<string> hotwords) => 20.0;

    /// <summary>带热词和上下文时，单段音频最长多少秒。</summary>
    double MaxChunkSeconds(IReadOnlyList<string> hotwords, string context) => MaxChunkSeconds(hotwords);

    /// <summary>模型能否利用上下文。</summary>
    bool SupportsContext => false;
}

/// <summary>sherpa-onnx 离线识别器的公共部分。</summary>
public abstract class SherpaOfflineRecognizerBase : IRecognizer
{
    private readonly OfflineRecognizer _recognizer;
    private readonly object _gate = new();
    private bool _disposed;

    public ModelInfo Model { get; }
    public int NumThreads { get; }
    protected string RequestedLanguage { get; }
    public virtual bool SupportsHotwords => false;
    public virtual bool SupportsContext => false;
    public virtual double MaxChunkSeconds(IReadOnlyList<string> hotwords) => 20.0;
    public virtual double MaxChunkSeconds(IReadOnlyList<string> hotwords, string context) => MaxChunkSeconds(hotwords);

    protected SherpaOfflineRecognizerBase(ModelInfo model, string modelsDir, int numThreads, string language = "zh")
    {
        Model = model;
        NumThreads = numThreads;
        RequestedLanguage = string.IsNullOrWhiteSpace(language) ? "zh" : language.Trim().ToLowerInvariant();
        var dir = model.DirIn(modelsDir);
        if (!model.IsInstalled(modelsDir)) throw new FileNotFoundException($"模型文件不完整: {model.Id}", dir);
        var cfg = new OfflineRecognizerConfig();
        cfg.FeatConfig.SampleRate = 16000;
        cfg.FeatConfig.FeatureDim = 80;
        cfg.ModelConfig.NumThreads = numThreads;  // FR-12
        cfg.ModelConfig.Provider = "cpu";
        cfg.ModelConfig.Debug = 0;
        cfg.DecodingMethod = "greedy_search";
        Configure(ref cfg, dir);
        _recognizer = new OfflineRecognizer(cfg);
    }

    protected abstract void Configure(ref OfflineRecognizerConfig cfg, string dir);

    protected virtual void PrepareStream(OfflineStream stream, IReadOnlyList<string> hotwords) { }
    protected virtual void PrepareStream(OfflineStream stream, IReadOnlyList<string> hotwords, string context) => PrepareStream(stream, hotwords);

    public string Recognize(float[] samples16k, IReadOnlyList<string> hotwords) => Recognize(samples16k, hotwords, "");

    public string Recognize(float[] samples16k, IReadOnlyList<string> hotwords, string context) =>
        RecognizeDetailed(samples16k, hotwords, context).Text;

    public RecognitionOutput RecognizeDetailed(float[] samples16k, IReadOnlyList<string> hotwords, string context = "")
    {
        if (samples16k.Length == 0) return new("");
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using var stream = _recognizer.CreateStream();
            PrepareStream(stream, hotwords, context ?? "");
            stream.AcceptWaveform(16000, samples16k);
            _recognizer.Decode(stream);
            var res = stream.Result;
            float? meanLp = null;
            var lps = res.YsLogProbs;
            if (lps != null && lps.Length > 0)
            {
                double sum = 0;
                int valid = 0;
                for (int i = 0; i < lps.Length; i++)
                {
                    if (float.IsFinite(lps[i])) { sum += lps[i]; valid++; }
                }
                if (valid > 0) meanLp = (float)(sum / valid);
            }
            return new((res.Text ?? "").Trim(), res.Event ?? "", res.Lang ?? "", res.Emotion ?? "", meanLp);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _recognizer.Dispose();
        }
        GC.SuppressFinalize(this);
    }
}

/// <summary>Qwen3-ASR（FR-09、FR-22）。热词通过 per-stream 的 hotwords 选项传入（英文逗号分隔，UTF-8）。</summary>
public sealed class Qwen3AsrRecognizer : SherpaOfflineRecognizerBase
{
    /// <summary>每段最多生成的 token 数。20 秒中文约 100 字，留余量；max_total_len 默认 512 已覆盖提示 + 音频。</summary>
    public const int MaxNewTokens = 200;

    /// <summary>传给模型的热词上限，避免提示过长影响速度与 max_total_len。</summary>
    public const int MaxHotwordsChars = 360;

    /// <summary>
    /// 模型上下文总长 512 token，由“提示 + 热词 + 音频 + 输出文字”共享，超出时 sherpa-onnx 会静默截断输出（丢掉句尾）。
    /// 音频约 13 token/秒，中文输出按 5 token/秒预留；热词按 0.45 token/字估算（实测 367 字 ≈ 131 token）。
    /// </summary>
    public const int ContextTokens = 512;
    public const int PromptOverheadTokens = 40;
    public const double TokensPerSecond = 13.0 + 5.0;

    public static int EstimateHotwordTokens(string formatted) => (int)Math.Ceiling(formatted.Length * 0.45);

    public override double MaxChunkSeconds(IReadOnlyList<string> hotwords) => MaxChunkSeconds(hotwords, "");

    public override double MaxChunkSeconds(IReadOnlyList<string> hotwords, string context)
    {
        int h = EstimateHotwordTokens(FormatHotwords(hotwords)) + EstimateContextTokens(TrimContext(context));
        double sec = (ContextTokens - PromptOverheadTokens - h) / TokensPerSecond;
        return Math.Clamp(Math.Floor(sec), 8.0, 20.0);
    }

    /// <summary>上下文最多取最后这么多字（模型上下文总长只有 512 token，不能挤占音频和输出）。</summary>
    public const int MaxContextChars = 50;

    /// <summary>连贯文字按 0.75 token/字估算（比热词表保守，热词多是常见词组）。</summary>
    public static int EstimateContextTokens(string context) => (int)Math.Ceiling(context.Length * 0.75);

    public override bool SupportsContext => true;

    /// <summary>
    /// 只保留最后 MaxContextChars 个字，并尽量从一个完整的句子或分句开头截取；
    /// 英文逗号换成中文逗号（sherpa-onnx 会把英文逗号当作热词分隔符换成空格）；合并空白。
    /// </summary>
    public static string TrimContext(string? context)
    {
        if (string.IsNullOrWhiteSpace(context)) return "";
        var t = System.Text.RegularExpressions.Regex.Replace(context, @"\s+", " ").Trim().Replace(",", "，");
        if (t.Length <= MaxContextChars) return t;
        t = t[^MaxContextChars..];
        // 从第一个句读之后开始，避免半个词开头（只在前一半里找，找不到就保留原样）
        int cut = t.IndexOfAny("。！？；，、.!?;".ToCharArray());
        if (cut >= 0 && cut < MaxContextChars / 2 && cut + 1 < t.Length) t = t[(cut + 1)..];
        return t.Trim();
    }

    /// <summary>系统提示的内容：热词表在前，上下文在后（sherpa-onnx 把英文逗号换成空格后整体放进系统提示）。</summary>
    public static string FormatPrompt(IReadOnlyList<string> hotwords, string? context)
    {
        var h = FormatHotwords(hotwords);
        var c = TrimContext(context);
        if (c.Length == 0) return h;
        return h.Length == 0 ? c : h + "," + c;
    }

    public override bool SupportsHotwords => true;

    public Qwen3AsrRecognizer(string modelsDir, int numThreads, ModelInfo? model = null, string language = "zh")
        : base(model ?? ModelCatalog.Qwen3, modelsDir, numThreads, language)
    {
        Language = string.Equals(language, "auto", StringComparison.OrdinalIgnoreCase) ? "" : "Chinese";
    }

    protected override void Configure(ref OfflineRecognizerConfig cfg, string dir)
    {
        var q = new OfflineQwen3AsrModelConfig
        {
            ConvFrontend = Path.Combine(dir, "conv_frontend.onnx"),
            Encoder = Path.Combine(dir, "encoder.int8.onnx"),
            Decoder = Path.Combine(dir, "decoder.int8.onnx"),
            Tokenizer = Path.Combine(dir, "tokenizer"),
            MaxNewTokens = MaxNewTokens,
            // 温度等采样参数保持默认，保证结果稳定（PRD 6.5）
            Hotwords = "",
        };
        cfg.ModelConfig.Qwen3Asr = q;
    }

    /// <summary>识别语言。指定为 Chinese 可避免模型把普通话误判成粤语/日语，也省去语言检测的 token；中英混说不受影响。</summary>
    public string Language { get; set; } = "Chinese";

    protected override void PrepareStream(OfflineStream stream, IReadOnlyList<string> hotwords) => PrepareStream(stream, hotwords, "");

    protected override void PrepareStream(OfflineStream stream, IReadOnlyList<string> hotwords, string context)
    {
        var s = FormatPrompt(hotwords, context);
        if (s.Length > 0) stream.SetOption("hotwords", s);
        if (!string.IsNullOrEmpty(Language)) stream.SetOption("language", Language);
    }

    /// <summary>FR-22 英文逗号分隔；去掉词内的逗号；超过上限的截断（企业词库在前，优先保留）。</summary>
    public static string FormatHotwords(IReadOnlyList<string> hotwords)
    {
        if (hotwords == null || hotwords.Count == 0) return "";
        var parts = new List<string>();
        int len = 0;
        foreach (var h in hotwords)
        {
            var w = h.Replace(",", " ").Replace("，", " ").Trim();
            if (w.Length == 0) continue;
            if (len + w.Length + 1 > MaxHotwordsChars) break;
            parts.Add(w);
            len += w.Length + 1;
        }
        return string.Join(",", parts);
    }
}

/// <summary>SenseVoice（FR-09、FR-16：use_itn = true）。v1.7.0 G-01 默认语言 zh（中英混说兼容，防极短普通话误判粤/日/韩语）；可配置 auto 多语种检测。</summary>
public sealed class SenseVoiceRecognizer : SherpaOfflineRecognizerBase
{
    public string Language => RequestedLanguage == "auto" ? "auto" : "zh";

    public SenseVoiceRecognizer(string modelsDir, int numThreads, ModelInfo? model = null, string language = "zh")
        : base(model ?? ModelCatalog.SenseVoice, modelsDir, numThreads, language) { }

    protected override void Configure(ref OfflineRecognizerConfig cfg, string dir)
    {
        cfg.ModelConfig.Tokens = Path.Combine(dir, "tokens.txt");
        var sv = new OfflineSenseVoiceModelConfig
        {
            Model = Path.Combine(dir, "model.int8.onnx"),
            Language = RequestedLanguage == "auto" ? "auto" : "zh",
            UseInverseTextNormalization = 1,
        };
        cfg.ModelConfig.SenseVoice = sv;
    }
}

/// <summary>Paraformer-zh（FunASR 离线中文大杯，自带 CIF 语义解码器，语感优于纯 CTC）。</summary>
public sealed class ParaformerRecognizer : SherpaOfflineRecognizerBase
{
    public ParaformerRecognizer(string modelsDir, int numThreads, ModelInfo? model = null)
        : base(model ?? ModelCatalog.ParaformerZh, modelsDir, numThreads) { }

    protected override void Configure(ref OfflineRecognizerConfig cfg, string dir)
    {
        cfg.ModelConfig.Tokens = Path.Combine(dir, "tokens.txt");
        cfg.ModelConfig.Paraformer = new OfflineParaformerModelConfig
        {
            Model = Path.Combine(dir, "model.int8.onnx"),
        };
    }
}

/// <summary>Zipformer CTC 中文（FR-09）。不支持热词。</summary>
public sealed class ZipformerCtcRecognizer : SherpaOfflineRecognizerBase
{
    public ZipformerCtcRecognizer(string modelsDir, int numThreads, ModelInfo? model = null)
        : base(model ?? ModelCatalog.ZipformerCtc, modelsDir, numThreads) { }

    protected override void Configure(ref OfflineRecognizerConfig cfg, string dir)
    {
        cfg.ModelConfig.Tokens = Path.Combine(dir, "tokens.txt");
        var z = new OfflineZipformerCtcModelConfig { Model = Path.Combine(dir, "model.int8.onnx") };
        cfg.ModelConfig.ZipformerCtc = z;
    }
}

/// <summary>Fun-ASR-Nano：只在基准测试里作准确率参照，不进安装包。</summary>
public sealed class FunAsrNanoRecognizer : SherpaOfflineRecognizerBase
{
    public override bool SupportsHotwords => true;

    public FunAsrNanoRecognizer(string modelsDir, int numThreads)
        : base(ModelCatalog.FunAsrNano, modelsDir, numThreads) { }

    protected override void Configure(ref OfflineRecognizerConfig cfg, string dir)
    {
        var f = new OfflineFunAsrNanoModelConfig
        {
            EncoderAdaptor = Path.Combine(dir, "encoder_adaptor.int8.onnx"),
            LLM = Path.Combine(dir, "llm.int8.onnx"),
            Embedding = Path.Combine(dir, "embedding.int8.onnx"),
            Tokenizer = Path.Combine(dir, "Qwen3-0.6B"),
        };
        cfg.ModelConfig.FunAsrNano = f;
    }

    protected override void PrepareStream(OfflineStream stream, IReadOnlyList<string> hotwords)
    {
        var s = Qwen3AsrRecognizer.FormatHotwords(hotwords);
        if (s.Length > 0) stream.SetOption("hotwords", s);
    }
}

/// <summary>按配置创建识别器（FR-09：换模型不改代码；v2.4.0 SenseVoice 优先直连 ONNX 获取真实 CTC 置信度与 Top-3 候选，异常自动回落 sherpa-onnx）。</summary>
public static class RecognizerFactory
{
    public static IRecognizer Create(ModelInfo model, string modelsDir, int numThreads, string language = "zh") => model.Kind switch
    {
        ModelKind.Qwen3Asr => new Qwen3AsrRecognizer(modelsDir, numThreads, model, language),
        ModelKind.SenseVoice => CreateSenseVoice(model, modelsDir, numThreads, language),
        ModelKind.Paraformer => new ParaformerRecognizer(modelsDir, numThreads, model),
        ModelKind.ZipformerCtc => new ZipformerCtcRecognizer(modelsDir, numThreads, model),
        ModelKind.FunAsrNano => new FunAsrNanoRecognizer(modelsDir, numThreads),
        _ => throw new NotSupportedException("不是定稿识别模型: " + model.Id),
    };

    private static IRecognizer CreateSenseVoice(ModelInfo model, string modelsDir, int numThreads, string language)
    {
        try
        {
            return new DirectSenseVoiceRecognizer(modelsDir, numThreads, model, language);
        }
        catch (Exception ex)
        {
            Log.Warn($"直连 ONNX SenseVoice 初始化失败，无感回落 sherpa-onnx: {ex.GetType().Name}: {ex.Message}");
            return new SenseVoiceRecognizer(modelsDir, numThreads, model, language);
        }
    }
}
