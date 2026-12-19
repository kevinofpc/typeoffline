using System.Diagnostics;
using VoiceInput.Text;

namespace VoiceInput.Core;

public enum RecognitionStatus { Ok, NoSpeech, Failed, Cancelled }

/// <summary>
/// 两段识别结果在交界处怎么拼接（模型会在每段末尾补句号，交界处不一定真是句末）：
/// Natural 保留模型给的标点（自然停顿）；Comma 把句号换成逗号（分句之间）；Direct 去掉句号直接相连（词组之间的短停顿或说话中途）。
/// </summary>
public enum JoinKind { Natural, Comma, Direct }

/// <summary>FR-45 / FR-46 / FR-48 / R-05 管线轻度润色运行参数。</summary>
public sealed record PipelinePolishConfig
{
    public bool Enabled { get; init; }
    public int ShortTextThreshold { get; init; } = PolishRouter.DefaultShortTextThreshold;
    public int TimeoutMs { get; init; } = 4000;
    public bool LookupDecoding { get; init; } = true;
    /// <summary>R-05 动态近音候选专词召回注入本地 1.5B 模型开关。</summary>
    public bool DynamicCandidateInjection { get; init; } = true;
}

/// <summary>一次识别的结果与耗时（耗时用于日志与“关于”页，文字不写日志）。</summary>
public sealed record RecognitionResult
{
    public RecognitionStatus Status { get; init; }
    public string RawText { get; init; } = "";
    /// <summary>FR-51 纯规则整理后的未润色原稿（仅留存内存供一键复制或护栏回退）。</summary>
    public string RuleDraftText { get; init; } = "";
    public string FinalText { get; init; } = "";
    public double AudioSeconds { get; init; }
    public double SpeechSeconds { get; init; }
    public int Chunks { get; init; }
    public double VadMs { get; init; }
    public double AsrMs { get; init; }
    /// <summary>M2 松开后轻度润色耗时（毫秒）；不含说话时后台预润色（FR-47）。</summary>
    public double PolishMs { get; init; }
    public double PostMs { get; init; }
    /// <summary>边说边识别时，松开前已经定稿的段数（0 表示整段识别）。</summary>
    public int ChunksWhileSpeaking { get; init; }
    /// <summary>FR-47 长段口述时，松开前已在后台完成轻度润色的段数。</summary>
    public int PolishedChunksWhileSpeaking { get; init; }
    /// <summary>本次识别是否有至少一段实际采纳了本地轻度润色结果。</summary>
    public bool PolishApplied { get; init; }
    /// <summary>本次识别是否触发了护栏或超时熔断回退（FR-48）。</summary>
    public bool PolishFallback { get; init; }
    /// <summary>非文本润色状态标识（如 applied / short_direct / fallback:Timeout，不含任何识别内容）。</summary>
    public string? PolishNote { get; init; }
    public double TotalMs => VadMs + AsrMs + PolishMs + PostMs;
    public IReadOnlyList<HotwordReplacement> Replacements { get; init; } = Array.Empty<HotwordReplacement>();
    /// <summary>v2.2.0 本次检测到的语音段是否全部被主说话人声纹门控拦截（用于浮窗友好提示“未检测到本人语音”）。</summary>
    public bool RejectedBySpeaker { get; init; }
    /// <summary>v2.2.0 被近场门控、声纹锁或 SenseVoice 原生事件拒识拦截的片段数（纯统计，不含文本）。</summary>
    public int FilteredChunks { get; init; }
    public string? Error { get; init; }
}

/// <summary>
/// 处理管线（PRD 6.3 第 3–7 步）：VAD 裁静音/分段 → 定稿识别（带模型热词）→ 轻度润色与护栏（M2，FR-44–FR-49）→ 拼音模糊替换、替换规则 → 规则整理。
/// 线程安全：识别器与润色器各自内部串行；后处理器与润色配置为不可变对象，可随时整体替换。
/// </summary>
public sealed partial class RecognitionPipeline
{
    /// <summary>单次送入本地 0.5B/0.6B 模型的建议最大内容字数（超长段自动按句边界切块，防止 60s 长段触发超时或上下文溢出）。</summary>
    public const int MaxPolishChunkChars = 160;
    /// <summary>v2.3.0 单次送入 ≥1B（如 1.5B）高精度纠错模型的最大内容字数（6 核下 140 字完整整段一次润色约 1.1–1.5s，消除 20–30 秒口述的跨块语义割裂）。</summary>
    public const int MaxLargeModelPolishChunkChars = 140;

    private readonly IRecognizer _recognizer;
    private readonly VadSegmenter _vad;
    private volatile TextPostProcessor _post;
    private volatile IReadOnlyList<string> _hotwords;
    private volatile IReadOnlyList<string> _extraCandidates = Array.Empty<string>();
    private volatile IReadOnlyList<string> _sessionEntities = Array.Empty<string>();
    private volatile PhoneticCandidateIndex _candidateIndex = PhoneticCandidateIndex.Empty;
    private volatile ITextPolisher? _polisher;
    private volatile PipelinePolishConfig _polishConfig = new();
    private volatile SpeechDenoiser? _denoiser;
    private volatile SpeakerGuard? _speakerGuard;
    private double _speakerLockThreshold = SpeakerGuard.DefaultThreshold;

    public IRecognizer Recognizer => _recognizer;
    public ITextPolisher? Polisher => _polisher;
    public PipelinePolishConfig PolishConfig => _polishConfig;
    public SpeechDenoiser? Denoiser => _denoiser;
    public SpeakerGuard? SpeakerGuard => _speakerGuard;
    public bool CanPolish => _polisher != null && _polishConfig.Enabled && _post.Options.Cleanup != CleanupLevel.Raw;

    public RecognitionPipeline(IRecognizer recognizer, VadSegmenter vad, TextPostProcessor post,
                               ITextPolisher? polisher = null, PipelinePolishConfig? polishConfig = null)
    {
        _recognizer = recognizer;
        _vad = vad;
        _post = post;
        _hotwords = post.Hotwords;
        _candidateIndex = new PhoneticCandidateIndex(_hotwords);
        _polisher = polisher;
        _polishConfig = polishConfig ?? new PipelinePolishConfig { Enabled = polisher != null };
    }

    /// <summary>热词或整理选项变化后立即生效（FR-24、FR-25）。</summary>
    public void UpdatePostProcessor(TextPostProcessor post)
    {
        _post = post;
        _hotwords = post.Hotwords;
        RebuildCandidateIndex();
    }

    /// <summary>R-04 / R-05 更新额外候选专词池（含 2 字本地记忆词如“司库”，仅用于语义候选召回，不参与无上下文硬替换）。</summary>
    public void UpdateCandidatePool(IEnumerable<string> extraCandidates)
    {
        _extraCandidates = extraCandidates.ToList();
        RebuildCandidateIndex();
    }

    /// <summary>v2.3.0 更新当前活跃应用的纯内存会话实体池（优先级最高，供跨句专词保持一致）。</summary>
    public void UpdateSessionEntities(IEnumerable<string> sessionEntities)
    {
        var next = sessionEntities as IReadOnlyList<string> ?? sessionEntities.ToList();
        var prev = _sessionEntities;
        if (prev.Count == next.Count && prev.SequenceEqual(next, StringComparer.Ordinal)) return;
        _sessionEntities = next;
        RebuildCandidateIndex();
    }

    private void RebuildCandidateIndex()
    {
        var sess = _sessionEntities;
        var hw = _hotwords;
        var extra = _extraCandidates;
        _candidateIndex = new PhoneticCandidateIndex(sess.Concat(hw).Concat(extra));
    }

    /// <summary>更新本地轻度润色器或运行参数（FR-45 / FR-46 / FR-48）。</summary>
    public void UpdatePolisher(ITextPolisher? polisher, PipelinePolishConfig? config = null)
    {
        _polisher = polisher;
        if (config != null) _polishConfig = config;
    }

    /// <summary>v2.2.0 更新神经语音降噪器（GTCRN）。</summary>
    public void UpdateDenoiser(SpeechDenoiser? denoiser) => _denoiser = denoiser;

    /// <summary>v2.2.0 更新本地主说话人声纹门控器与余弦相似度阈值。</summary>
    public void UpdateSpeakerGuard(SpeakerGuard? guard, double threshold = Core.SpeakerGuard.DefaultThreshold)
    {
        _speakerGuard = guard;
        _speakerLockThreshold = Math.Clamp(threshold, 0.25, 0.75);
    }

    public TextPostProcessor PostProcessor => _post;

    /// <summary>
    /// v1.7.0 G-03 / v2.2.0 音频前级预处理开关（60Hz 高通 + GTCRN 神经降噪 + 分级近场门控）。
    /// 生产环境由 <see cref="AppConfig.AudioPreprocessEnabled"/> 默认开启；单元测试默认关闭以保持样本逐点可定位。
    /// </summary>
    public bool AudioPreprocessEnabled { get; set; } = false;

    /// <summary>v2.2.0 三档拾音抗干扰模式（默认标准办公：静音零误触优先）。</summary>
    public NoiseSuppressionProfile NoiseSuppression { get; set; } = NoiseSuppressionProfile.Office;

    /// <summary>
    /// 本次说话中已识别的文字也作为后续各段的上下文。默认关闭：实测（边说边识别，20 条长段落）字错率 0.69% → 1.07%，
    /// 模型看到前文后偶尔会跳过它认为“已经说过”的内容（漏掉整句）。保留开关供以后用真人录音复测。
    /// </summary>
    public bool UseRunningContext { get; set; } = false;

    /// <param name="context">光标前已有的文字与同应用纯内存会话语境（可为空）。</param>
    /// <param name="onPolishing">实际进入本地 LLM 轻度润色前回调，供浮窗切换“整理中”状态。</param>
    /// <param name="scene">前台应用场景（仅用于智能场景标点与排版适配）。</param>
    /// <param name="alreadyOnlineDenoised">v2.3.0 为 true 表示 audio 已由录音期在线前级完成 60Hz 高通与 GTCRN 降噪，跳过离线重复降噪。</param>
    /// <param name="preDenoiseFloorRms">v2.3.0 录音期在线降噪前测得的真实底噪 P15 RMS（用于精确决定 VAD 阈值）。</param>
    public RecognitionResult Process(
        float[] audio,
        CancellationToken ct = default,
        string context = "",
        Action? onPolishing = null,
        InputScene scene = InputScene.General,
        bool alreadyOnlineDenoised = false,
        float? preDenoiseFloorRms = null)
    {
        try
        {
            var acc = new RecognizedParts();
            if (!RecognizeRange(audio, JoinKind.Natural, acc, ct, context, alreadyOnlineDenoised, preDenoiseFloorRms))
                return new RecognitionResult { Status = RecognitionStatus.Cancelled };
            return Compose(acc, audio.Length, ct, onPolishing, context, scene);
        }
        catch (Exception e)
        {
            Log.Error("识别失败", e); // FR-13：只写异常信息，不含内容
            return new RecognitionResult { Status = RecognitionStatus.Failed, Error = e.Message };
        }
    }

    /// <summary>FR-47 后台已完成轻度润色的前序段。</summary>
    public sealed class PrePolishedSegment
    {
        public string RawSegment { get; init; } = "";
        public string RuleText { get; init; } = "";
        public string FinalText { get; init; } = "";
        public JoinKind Join { get; init; } = JoinKind.Natural;
        public bool Applied { get; init; }
        public bool Fallback { get; init; }
        public string? Note { get; init; }
        public double PolishMs { get; init; }
        public double PostMs { get; init; }
        public List<HotwordReplacement> Replacements { get; init; } = new();
    }

    /// <summary>VAD 和识别的累计结果；整段识别和边说边识别共用。</summary>
    public sealed class RecognizedParts
    {
        public List<string> Texts { get; } = new();
        /// <summary>第 i 段与前一段的拼接方式。</summary>
        public List<JoinKind> Joins { get; } = new();
        /// <summary>v2.4.0 从直连 ONNX SenseVoice CTC Top-3 犹豫字位提取的高可信度声学候选词（供 1.5B 语境消歧）。</summary>
        public List<string> AcousticCandidates { get; } = new();
        /// <summary>FR-47 说话期间在后台已完成轻度润色的前序段（按顺序排列）。</summary>
        public List<PrePolishedSegment> PrePolished { get; } = new();
        /// <summary>Texts 中已经归入 PrePolished 的前序条数。</summary>
        public int PrePolishedTextCount { get; set; }
        public int Chunks { get; set; }
        public int FilteredChunks { get; set; }
        public int SpeakerRejectedChunks { get; set; }
        public double SpeechSeconds { get; set; }
        public double VadMs { get; set; }
        public double AsrMs { get; set; }
        public double BackgroundPolishMs { get; set; }
    }

    /// <summary>当前热词下单段音频的最长秒数（取 VAD 上限和模型上下文上限中较小的；按上下文取满计算）。</summary>
    public double MaxChunkSeconds => ChunkLimit(CurrentHotwords);

    private static readonly string FullContext = new('字', Qwen3AsrRecognizer.MaxContextChars);

    private double ChunkLimit(IReadOnlyList<string> hotwords) =>
        Math.Min(_vad.MaxChunkSeconds, _recognizer.MaxChunkSeconds(hotwords, _recognizer.SupportsContext ? FullContext : ""));

    /// <summary>某一段的上下文：光标前文字 + 本次已识别的文字（由识别器截取最后若干字）。</summary>
    private string ContextFor(string baseContext, RecognizedParts acc)
    {
        if (!_recognizer.SupportsContext) return "";
        if (!UseRunningContext || acc.Texts.Count == 0) return baseContext ?? "";
        return (baseContext ?? "") + JoinSegments(acc.Texts, acc.Joins);
    }

    private IReadOnlyList<string> CurrentHotwords => _recognizer.SupportsHotwords ? _hotwords : Array.Empty<string>();

    public VadSegmenter Vad => _vad;

    /// <summary>当前管线能否利用光标前上下文（Qwen3-ASR 识别侧或本地轻度润色 LLM 侧任一支持即开启）。</summary>
    public bool SupportsContext => _recognizer.SupportsContext || CanPolish;

    /// <summary>
    /// 识别一段音频（3–4 步）：VAD 裁静音、切成不超过上限的段，逐段识别，结果追加到 acc。
    /// leading：这段音频开头与上一段的拼接方式（边说边识别时由切点决定；整段识别为 Natural）。
    /// 返回 false 表示被取消。
    /// </summary>
    public bool RecognizeRange(
        float[] audio,
        JoinKind leading,
        RecognizedParts acc,
        CancellationToken ct = default,
        string context = "",
        bool alreadyOnlineDenoised = false,
        float? preDenoiseFloorRms = null)
    {
        var sw = Stopwatch.StartNew();
        // v2.2.0 / v2.3.0 分级音频前级（在线 GTCRN 已降噪时零重复计算，直接复用结果；否则自动执行离线前级）
        float[] workAudio;
        float? vadThreshold = null;
        float? vadMinSpeech = null;
        var mode = NoiseSuppression;
        AudioPreprocessor.PreprocessStats preStats = default;
        if (AudioPreprocessEnabled)
        {
            preStats = AudioPreprocessor.ProcessWithStats(audio, mode, _denoiser, alreadyOnlineDenoised, preDenoiseFloorRms);
            workAudio = preStats.Output;
            (vadThreshold, vadMinSpeech) = mode switch
            {
                NoiseSuppressionProfile.Quiet => (preStats.IsNoisy ? 0.55f : 0.45f, (float?)null),
                NoiseSuppressionProfile.Strong => (preStats.IsNoisy ? 0.72f : 0.66f, 0.22f),
                _ => (preStats.IsNoisy ? 0.62f : 0.54f, (float?)null),
            };
        }
        else
        {
            workAudio = audio;
        }

        // 3. VAD 裁掉首尾静音，长音频切成不超过 20 秒的段（FR-07、FR-10）
        var hotwords = CurrentHotwords;
        var spans = _vad.Detect(workAudio, vadThreshold, vadMinSpeech);

        // 轻声兜底二次召回：v2.2.0 严格仅在「安静环境（高灵敏）」模式且确实为低底噪房间时启用，彻底杜绝嘈杂办公静默误触
        if (AudioPreprocessEnabled && mode == NoiseSuppressionProfile.Quiet && spans.Count == 0 && preStats.HasQuietSpeechCandidate && !ct.IsCancellationRequested)
        {
            var boosted = AudioPreprocessor.BoostForQuietFallback(workAudio, preStats);
            var quietSpans = _vad.Detect(boosted, thresholdOverride: 0.28f, minSpeechOverride: 0.10f);
            if (quietSpans.Count > 0)
            {
                workAudio = boosted;
                spans = quietSpans;
            }
        }

        // 每段时长受模型上下文限制（热词越多，单段越短），超长时在停顿处切开
        var chunks = _vad.MakeChunks(spans, workAudio, ChunkLimit(hotwords));
        acc.VadMs += sw.Elapsed.TotalMilliseconds;
        if (ct.IsCancellationRequested) return false;

        // 4. 定稿识别：近场能量门控 → 本机 CAM++ 声纹门控（若开启）→ ASR 识别 → SenseVoice 原生事件/低置信拒识
        sw.Restart();
        bool first = true;
        var speakerGuard = _speakerGuard;
        bool speakerActive = speakerGuard?.IsActive == true;
        float calibratedRms = speakerActive ? speakerGuard!.CalibratedSpeechRms : 0f;
        float minNearFieldP93 = !AudioPreprocessEnabled || mode == NoiseSuppressionProfile.Quiet
            ? 0f
            : mode == NoiseSuppressionProfile.Strong
                ? MathF.Max(0.032f, calibratedRms > 0.04f ? calibratedRms * 0.26f : 0f)
                : MathF.Max(0.018f, calibratedRms > 0.04f ? calibratedRms * 0.16f : 0f);
        float minNearFieldMean = !AudioPreprocessEnabled || mode == NoiseSuppressionProfile.Quiet
            ? 0f
            : mode == NoiseSuppressionProfile.Strong ? 0.015f : 0.0085f;

        foreach (var c in chunks)
        {
            if (ct.IsCancellationRequested) return false;
            var slice = VadSegmenter.Slice(workAudio, c.Span);

            // 防线 2：办公/强抗干扰模式近场双能量门控（P93 峰值 + 均方根双重校验），直接拦掉 3–4 米外远场同事闲聊
            if (minNearFieldP93 > 0f)
            {
                float chunkP93 = AudioPreprocessor.MeasureActiveSpeechRms(slice);
                float chunkMean = AudioUtil.Rms(slice);
                if (chunkP93 < minNearFieldP93 || chunkMean < minNearFieldMean)
                {
                    acc.FilteredChunks++;
                    Log.Info($"远场低能量语音已过滤: p93={chunkP93:F4}(min={minNearFieldP93:F4}) mean={chunkMean:F4}(min={minNearFieldMean:F4}) mode={mode}");
                    continue;
                }
            }

            // 防线 3：本机 CAM++ 主说话人声纹门控（默认关闭，用户按需 5 秒建档后启用）
            if (speakerActive)
            {
                var sv = speakerGuard!.Verify(slice, (float)_speakerLockThreshold);
                if (!sv.Accepted)
                {
                    acc.FilteredChunks++;
                    acc.SpeakerRejectedChunks++;
                    Log.Info($"非本人声纹语音已拦截: sim={sv.Similarity:F2} < thresh={sv.EffectiveThreshold:F2}");
                    continue;
                }
            }

            var ctx = ContextFor(context, acc);
            var detailed = _recognizer.RecognizeDetailed(slice, hotwords, ctx);
            if (AudioPreprocessEnabled && SenseVoiceRejectionFilter.ShouldReject(detailed, out var rejectReason))
            {
                acc.FilteredChunks++;
                Log.Info($"原生声学事件/低置信拒识: reason={rejectReason}");
                continue;
            }

            var t = StripEchoedContext(detailed.Text, ctx);
            if (t.Length > 0 && detailed.HesitantTokens is { Count: > 0 })
            {
                var (rescued, acCands) = AcousticCandidateResolver.Resolve(t, detailed.HesitantTokens, _hotwords, _sessionEntities);
                t = rescued;
                foreach (var cand in acCands)
                {
                    if (acc.AcousticCandidates.Count >= 6) break;
                    if (!acc.AcousticCandidates.Contains(cand, StringComparer.Ordinal))
                        acc.AcousticCandidates.Add(cand);
                }
            }
            acc.Chunks++;
            acc.SpeechSeconds += c.Span.Seconds;
            if (t.Length > 0)
            {
                acc.Texts.Add(t);
                var kind = c.ForcedCut ? JoinKind.Comma : JoinKind.Natural;
                acc.Joins.Add(first && leading != JoinKind.Natural ? leading : kind);
            }
            first = false;
        }
        acc.AsrMs += sw.Elapsed.TotalMilliseconds;
        return true;
    }
}
