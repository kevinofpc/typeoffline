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
public sealed class RecognitionPipeline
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

    /// <summary>
    /// FR-47 长段口述流水线后台预润色：将 acc 中尚未润色的已定稿前序段合并并执行轻度润色。
    /// 若中途收到取消信号（用户刚好松开快捷键），不提交 PrePolishedTextCount，交由松开后的 Compose 统一处理，保证不丢字不乱序。
    /// </summary>
    public bool PrePolishPending(RecognizedParts acc, CancellationToken ct, string context = "")
    {
        if (!CanPolish || ct.IsCancellationRequested || acc.Texts.Count <= acc.PrePolishedTextCount) return false;
        int start = acc.PrePolishedTextCount;
        int count = acc.Texts.Count - start;
        var sliceTexts = acc.Texts.GetRange(start, count);
        var sliceJoins = acc.Joins.GetRange(start, count);
        var leading = start == 0 ? JoinKind.Natural : sliceJoins[0];
        sliceJoins[0] = JoinKind.Natural;
        var segRaw = ChineseScript.ToSimplified(JoinSegments(sliceTexts, sliceJoins));
        if (string.IsNullOrWhiteSpace(segRaw))
        {
            acc.PrePolishedTextCount = acc.Texts.Count;
            return false;
        }
        // v1.7.0 G-01：后台预润色延迟执行最终分段与标点收口，待整段拼接完成后在 Compose 统一收口，防止跨段标点/分段不一致
        var seg = PolishSegmentInternal(segRaw, ct, onPolishing: null, context, deferFinalFormat: true, InputScene.General, acc.AcousticCandidates, out bool cancelled);
        if (cancelled || ct.IsCancellationRequested) return false;
        acc.PrePolished.Add(new PrePolishedSegment
        {
            RawSegment = segRaw,
            RuleText = seg.RuleText,
            FinalText = seg.FinalText,
            Join = leading,
            Applied = seg.Applied,
            Fallback = seg.Fallback,
            Note = seg.Note,
            PolishMs = seg.PolishMs,
            PostMs = seg.PostMs,
            Replacements = seg.Replacements,
        });
        acc.PrePolishedTextCount = acc.Texts.Count;
        acc.BackgroundPolishMs += seg.PolishMs;
        return true;
    }

    /// <summary>拼接各段并做轻度润色、热词替换和文本整理（PRD 6.3 第 5–7 步），生成最终结果。</summary>
    public RecognitionResult Compose(RecognizedParts acc, int audioSamples, CancellationToken ct = default, Action? onPolishing = null, string context = "", InputScene scene = InputScene.General)
    {
        if (acc.Chunks == 0 || acc.Texts.Count == 0)
            return new RecognitionResult
            {
                Status = RecognitionStatus.NoSpeech,
                AudioSeconds = audioSamples / 16000.0,
                VadMs = acc.VadMs,
                AsrMs = acc.AsrMs,
                RejectedBySpeaker = acc.SpeakerRejectedChunks > 0 && acc.Texts.Count == 0,
                FilteredChunks = acc.FilteredChunks,
            };
        // Qwen3-ASR 偶尔输出繁体字：统一转成简体（不改动本来就是简体的字）
        var raw = ChineseScript.ToSimplified(JoinSegments(acc.Texts, acc.Joins));
        var post = _post;
        var polisher = _polisher;
        var pcfg = _polishConfig;

        // 情况 A：未开启轻度润色且没有后台预润色段 → 纯规则直出（零额外开销）
        if (acc.PrePolished.Count == 0 && (polisher == null || !pcfg.Enabled || post.Options.Cleanup == CleanupLevel.Raw))
        {
            var sw = Stopwatch.StartNew();
            var reps = new List<HotwordReplacement>();
            var core = post.ProcessCore(raw, reps);
            if (post.Options.Cleanup != CleanupLevel.Raw)
                core = ContextualConfusableResolver.Resolve(core, context);
            var final = post.FinalizeFormatting(core, scene);
            string note = polisher == null || !pcfg.Enabled ? "disabled" : "raw_mode";
            return new RecognitionResult
            {
                Status = final.Length == 0 ? RecognitionStatus.NoSpeech : RecognitionStatus.Ok,
                RawText = raw,
                RuleDraftText = final,
                FinalText = final,
                AudioSeconds = audioSamples / 16000.0,
                SpeechSeconds = acc.SpeechSeconds,
                Chunks = acc.Chunks,
                VadMs = acc.VadMs,
                AsrMs = acc.AsrMs,
                PostMs = sw.Elapsed.TotalMilliseconds,
                PolishNote = note,
                Replacements = reps,
            };
        }

        // 情况 B：无后台预润色，直接对整段做分流 + 轻度润色 + FR-48 护栏 + FR-49 后置热词整理 + 统一版式收口
        if (acc.PrePolished.Count == 0)
        {
            var seg = PolishSegmentInternal(raw, ct, onPolishing, context, deferFinalFormat: false, scene, acc.AcousticCandidates, out _);
            return new RecognitionResult
            {
                Status = seg.FinalText.Length == 0 ? RecognitionStatus.NoSpeech : RecognitionStatus.Ok,
                RawText = raw,
                RuleDraftText = seg.RuleText,
                FinalText = seg.FinalText,
                AudioSeconds = audioSamples / 16000.0,
                SpeechSeconds = acc.SpeechSeconds,
                Chunks = acc.Chunks,
                VadMs = acc.VadMs,
                AsrMs = acc.AsrMs,
                PolishMs = seg.PolishMs,
                PostMs = seg.PostMs,
                PolishApplied = seg.Applied,
                PolishFallback = seg.Fallback,
                PolishNote = seg.Note,
                Replacements = seg.Replacements,
            };
        }

        // 情况 C（FR-47）：前序段已在说话时完成后台预润色，松开后只处理尾段并按原顺序拼接，最后统一执行分段与场景化标点收口（v1.7.0 / v2.0.0）
        var finalParts = new List<string>(acc.PrePolished.Count + 1);
        var finalJoins = new List<JoinKind>(acc.PrePolished.Count + 1);
        var allReps = new List<HotwordReplacement>();
        bool anyApplied = false;
        bool anyFallback = false;
        string? lastNote = null;
        double tailPolishMs = 0;
        double tailPostMs = 0;

        foreach (var pre in acc.PrePolished)
        {
            if (pre.FinalText.Length > 0)
            {
                finalParts.Add(pre.FinalText);
                finalJoins.Add(pre.Join);
            }
            allReps.AddRange(pre.Replacements);
            anyApplied |= pre.Applied;
            anyFallback |= pre.Fallback;
            if (!string.IsNullOrEmpty(pre.Note)) lastNote = pre.Note;
        }

        if (acc.PrePolishedTextCount < acc.Texts.Count)
        {
            int start = acc.PrePolishedTextCount;
            int count = acc.Texts.Count - start;
            var tailTexts = acc.Texts.GetRange(start, count);
            var tailJoins = acc.Joins.GetRange(start, count);
            var tailLead = tailJoins[0];
            tailJoins[0] = JoinKind.Natural;
            var tailRaw = ChineseScript.ToSimplified(JoinSegments(tailTexts, tailJoins));
            if (!string.IsNullOrWhiteSpace(tailRaw))
            {
                var tailSeg = PolishSegmentInternal(tailRaw, ct, onPolishing, context, deferFinalFormat: true, scene, acc.AcousticCandidates, out _);
                if (tailSeg.FinalText.Length > 0)
                {
                    finalParts.Add(tailSeg.FinalText);
                    finalJoins.Add(tailLead);
                }
                allReps.AddRange(tailSeg.Replacements);
                anyApplied |= tailSeg.Applied;
                anyFallback |= tailSeg.Fallback;
                if (!string.IsNullOrEmpty(tailSeg.Note)) lastNote = tailSeg.Note;
                tailPolishMs += tailSeg.PolishMs;
                tailPostMs += tailSeg.PostMs;
            }
        }

        var swRule = Stopwatch.StartNew();
        var fullRuleDraft = post.Process(raw, scene: scene);
        var composedFinal = post.FinalizeFormatting(JoinSegments(finalParts, finalJoins), scene);
        tailPostMs += swRule.Elapsed.TotalMilliseconds;

        return new RecognitionResult
        {
            Status = composedFinal.Length == 0 ? RecognitionStatus.NoSpeech : RecognitionStatus.Ok,
            RawText = raw,
            RuleDraftText = fullRuleDraft,
            FinalText = composedFinal,
            AudioSeconds = audioSamples / 16000.0,
            SpeechSeconds = acc.SpeechSeconds,
            Chunks = acc.Chunks,
            VadMs = acc.VadMs,
            AsrMs = acc.AsrMs,
            PolishMs = tailPolishMs,
            PostMs = tailPostMs,
            PolishedChunksWhileSpeaking = acc.PrePolished.Count,
            PolishApplied = anyApplied,
            PolishFallback = anyFallback,
            PolishNote = anyFallback ? (lastNote ?? "fallback") : anyApplied ? "applied" : (lastNote ?? "short_direct"),
            Replacements = allReps,
        };
    }

    private sealed record SegmentPolishOutcome(
        string RuleText,
        string FinalText,
        bool Applied,
        bool Fallback,
        string Note,
        double PolishMs,
        double PostMs,
        List<HotwordReplacement> Replacements);

    /// <summary>
    /// 对单段原文执行：FR-46 分流 → FR-45 本地轻度润色 → FR-48 护栏校验 → FR-49 热词/规则/数字核心整理 → 二次护栏校验（含 G-01 热词精准锚定回写）→ 统一版式收口。
    /// </summary>
    private SegmentPolishOutcome PolishSegmentInternal(
        string segRaw,
        CancellationToken ct,
        Action? onPolishing,
        string context,
        bool deferFinalFormat,
        InputScene scene,
        IReadOnlyList<string>? acousticCandidates,
        out bool cancelled)
    {
        cancelled = false;
        var post = _post;
        var polisher = _polisher;
        var pcfg = _polishConfig;
        var hotwords = _hotwords;

        // v2.0.0 先修复明显的停顿错断句号，使分流判断与 1.5B 看到更连贯的语意结构
        var repairedRaw = post.Options.Cleanup == CleanupLevel.Raw ? segRaw : SemanticPunctuationRepair.Repair(segRaw);

        var swPost = Stopwatch.StartNew();
        var ruleReps = new List<HotwordReplacement>();
        var rawRuleCore = post.ProcessCore(repairedRaw, ruleReps);
        bool ruleConfusableResolved = false;
        var ruleCore = post.Options.Cleanup == CleanupLevel.Raw
            ? rawRuleCore
            : ContextualConfusableResolver.Resolve(rawRuleCore, context, out ruleConfusableResolved);
        var rawRuleFinal = deferFinalFormat ? rawRuleCore : post.FinalizeFormatting(rawRuleCore, scene);
        var ruleFinal = deferFinalFormat ? ruleCore : post.FinalizeFormatting(ruleCore, scene);
        double rulePostMs = swPost.Elapsed.TotalMilliseconds;

        if (polisher == null || !pcfg.Enabled)
            return new(rawRuleFinal, ruleFinal, false, false, "disabled", 0, rulePostMs, ruleReps);

        bool hasContext = !string.IsNullOrWhiteSpace(context);
        bool hasAcousticCands = acousticCandidates is { Count: > 0 };
        bool hasRecalled = pcfg.DynamicCandidateInjection &&
                           PolishRouter.CountContentChars(repairedRaw) <= Math.Max(0, pcfg.ShortTextThreshold) &&
                           (hasAcousticCands || _candidateIndex.Recall(post.ApplyLexiconOnly(repairedRaw), maxCandidates: 5).Count > 0);
        var route = PolishRouter.Decide(repairedRaw, post.Options.Cleanup, pcfg.ShortTextThreshold, hasContext, hasRecalled);
        if (!route.ShouldPolish)
            return new(rawRuleFinal, ruleFinal, ruleConfusableResolved, false, ruleConfusableResolved ? "short_context_resolved" : route.Reason, 0, rulePostMs, ruleReps);

        // v2.0.0 极短句语境消歧快捷通道：当 ≤ 阈值字数且已通过语境易混词消歧精准修正（无口误自纠/密集口头禅）时，
        // 无需再耗费 150–900ms 调用 1.5B，0 延迟直接返回高质量消歧结果并保留原规则稿供撤销。
        if (ruleConfusableResolved && route.Reason is "short_context_disambig" or "short_candidate_disambig")
            return new(rawRuleFinal, ruleFinal, true, false, "short_context_resolved", 0, rulePostMs, ruleReps);

        // 真正需要调用本地 LLM 时才通知上层切换“整理中”状态
        onPolishing?.Invoke();

        int maxChunk = polisher.Model.IsLargeModel ? MaxLargeModelPolishChunkChars : MaxPolishChunkChars;
        var pieces = SplitForPolish(repairedRaw, maxChunk);
        var pOpts = new PolishOptions
        {
            LookupDecoding = pcfg.LookupDecoding,
            TimeoutMs = pcfg.TimeoutMs,
            CursorContext = context,
        };
        var preGuardOpts = new PolishGuardOptions { CheckHotwords = false };

        var outPieces = new List<string>(pieces.Count);
        var allReps = new List<HotwordReplacement>();
        double totalPolishMs = 0;
        double totalPostMs = rulePostMs;
        bool anyApplied = false;
        bool anyFallback = false;
        string? lastReject = null;

        foreach (var piece in pieces)
        {
            if (ct.IsCancellationRequested)
            {
                cancelled = true;
                return new(ruleFinal, ruleFinal, false, false, "cancelled", totalPolishMs, totalPostMs, ruleReps);
            }

            // 切块后的极短尾片若也不满足润色分流，直接走核心规则整理
            var subRoute = pieces.Count == 1 ? route : PolishRouter.Decide(piece, post.Options.Cleanup, pcfg.ShortTextThreshold);
            if (!subRoute.ShouldPolish)
            {
                var swSub = Stopwatch.StartNew();
                var subReps = new List<HotwordReplacement>();
                outPieces.Add(post.ProcessCore(piece, subReps));
                allReps.AddRange(subReps);
                totalPostMs += swSub.Elapsed.TotalMilliseconds;
                continue;
            }

            var pieceRuleReps = pieces.Count == 1 ? ruleReps : new List<HotwordReplacement>();
            var pieceRuleCore = pieces.Count == 1 ? ruleCore : post.ProcessCore(piece, pieceRuleReps);

            // R-03/FR-49 前置词库纠偏（仅做热词与替换规则，保留口语与自纠词给 LLM）：避免未知专词（如“丝库/私募国资监管平台”）在进 LLM 前被改偏为其他常见词
            var preLexReps = new List<HotwordReplacement>();
            var polishInput = post.ApplyLexiconOnly(piece, preLexReps);

            // R-05 / v2.4.0：融合“直连 ONNX 声学 Top-3 犹豫候选”与“音韵倒排词库召回 Top-5”，注入本地纠错模型择优消歧
            var pieceOpts = pOpts;
            if (pcfg.DynamicCandidateInjection)
            {
                var merged = new List<string>(5);
                if (acousticCandidates is { Count: > 0 })
                {
                    foreach (var ac in acousticCandidates)
                    {
                        if (merged.Count >= 5) break;
                        if (!string.IsNullOrWhiteSpace(ac) && !merged.Contains(ac, StringComparer.Ordinal))
                            merged.Add(ac);
                    }
                }
                if (merged.Count < 5)
                {
                    var recalled = _candidateIndex.Recall(polishInput, maxCandidates: 5 - merged.Count);
                    foreach (var rc in recalled)
                    {
                        if (merged.Count >= 5) break;
                        if (!merged.Contains(rc, StringComparer.Ordinal))
                            merged.Add(rc);
                    }
                }
                if (merged.Count > 0)
                    pieceOpts = pOpts with { CandidateHotwords = merged };
            }

            PolishCallResult call;
            try
            {
                call = polisher.Polish(polishInput, pieceOpts, ct);
            }
            catch (Exception e)
            {
                Log.Warn($"轻度润色调用异常，已回退规则版: {e.GetType().Name}");
                outPieces.Add(pieceRuleCore);
                allReps.AddRange(pieceRuleReps);
                anyFallback = true;
                lastReject = PolishRejectReason.Error.ToString();
                continue;
            }

            if (ct.IsCancellationRequested)
            {
                cancelled = true;
                return new(ruleFinal, ruleFinal, false, false, "cancelled", totalPolishMs + call.ElapsedMs, totalPostMs, ruleReps);
            }

            totalPolishMs += call.ElapsedMs;

            if (!call.Ok)
            {
                var reason = call.TimedOut ? PolishRejectReason.Timeout.ToString() : PolishRejectReason.Error.ToString();
                // FR-42 / FR-48：仅记事件与原因，绝不记录识别文字
                Log.Warn($"轻度润色回退规则版: reason={reason} elapsed={call.ElapsedMs:F0}ms");
                outPieces.Add(pieceRuleCore);
                allReps.AddRange(pieceRuleReps);
                anyFallback = true;
                lastReject = reason;
                continue;
            }

            // FR-48 第一段护栏（后置热词前先拦截空输出、模板泄漏、元回复前缀、问句误答、长度异常、数字幻觉与极性翻转）
            var swGuard = Stopwatch.StartNew();
            var candText = call.Text;
            if (pieceOpts.CandidateHotwords is { Count: > 0 } && candText.Contains("可能涉及专词", StringComparison.Ordinal))
            {
                var hintEcho = $"可能涉及专词：{string.Join("、", pieceOpts.CandidateHotwords)}";
                candText = StripEchoedContext(candText, hintEcho, polishInput);
            }
            var g1 = PolishGuardrail.Validate(polishInput, candText, hotwords, preGuardOpts);
            if (!g1.Accepted)
            {
                totalPostMs += swGuard.Elapsed.TotalMilliseconds;
                Log.Warn($"轻度润色护栏回退: reason={g1.Reason}");
                outPieces.Add(pieceRuleCore);
                allReps.AddRange(pieceRuleReps);
                anyFallback = true;
                lastReject = g1.Reason.ToString();
                continue;
            }

            // FR-49 热词模糊替换、强制替换规则与核心规则整理（暂不剥离标点或插换行，保证 g2 问句与跨段一致性校验准确）
            var polishReps = new List<HotwordReplacement>(preLexReps);
            var processedCore = post.ProcessCore(g1.Text, polishReps);
            if (post.Options.Cleanup != CleanupLevel.Raw)
                processedCore = ContextualConfusableResolver.Resolve(processedCore, context);

            // FR-48 + FR-49 最终护栏（含热词完整性与自纠尾段数字/热词强保护）
            var g2 = PolishGuardrail.Validate(polishInput, processedCore, hotwords);
            if (!g2.Accepted && g2.Reason == PolishRejectReason.HotwordAltered)
            {
                // v1.7.0 G-01：热词微偏时尝试精准锚定回写并复检完整护栏，保留 1.5B 已完成的去口语废话与自然标点整理
                var repaired = PolishGuardrail.TryRepairAlteredHotwords(polishInput, processedCore, hotwords);
                if (repaired != null)
                {
                    var repairReps = new List<HotwordReplacement>(polishReps);
                    var repairedCore = post.ProcessCore(repaired, repairReps);
                    var g3 = PolishGuardrail.Validate(polishInput, repairedCore, hotwords);
                    if (g3.Accepted)
                    {
                        processedCore = repairedCore;
                        polishReps = repairReps;
                        g2 = g3;
                        Log.Info("轻度润色热词精准锚定回写成功");
                    }
                }
            }
            totalPostMs += swGuard.Elapsed.TotalMilliseconds;
            if (!g2.Accepted)
            {
                Log.Warn($"轻度润色后置护栏回退: reason={g2.Reason}");
                outPieces.Add(pieceRuleCore);
                allReps.AddRange(pieceRuleReps);
                anyFallback = true;
                lastReject = g2.Reason.ToString();
                continue;
            }

            outPieces.Add(processedCore);
            allReps.AddRange(polishReps);
            anyApplied = true;
        }

        string joinedCore = pieces.Count == 1 ? outPieces[0] : JoinSegments(outPieces);
        string finalOut = deferFinalFormat ? joinedCore : post.FinalizeFormatting(joinedCore, scene);
        string note = anyFallback
            ? (anyApplied ? $"partial_fallback:{lastReject}" : $"fallback:{lastReject}")
            : anyApplied ? "applied" : route.Reason;
        return new(ruleFinal, finalOut, anyApplied, anyFallback, note, totalPolishMs, totalPostMs, allReps);
    }

    /// <summary>超长段按句末/分句标点切分为不超过 maxChars 个有效字的小块，保证不超时、不丢字、不乱序。</summary>
    public static List<string> SplitForPolish(string text, int maxChars = MaxPolishChunkChars)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(text)) return result;
        if (PolishRouter.CountContentChars(text) <= maxChars)
        {
            result.Add(text);
            return result;
        }

        int start = 0;
        int n = text.Length;
        while (start < n)
        {
            while (start < n && char.IsWhiteSpace(text[start])) start++;
            if (start >= n) break;

            int content = 0;
            int lastSentenceBreak = -1;
            int lastClauseBreak = -1;
            int i = start;
            while (i < n)
            {
                char ch = text[i];
                if (CharUtil.IsCjk(ch) || CharUtil.IsLatinOrDigit(ch)) content++;
                if (ch is '。' or '！' or '？' or '!' or '?' or '；' or ';' or '\n') lastSentenceBreak = i + 1;
                else if (ch is '，' or ',') lastClauseBreak = i + 1;
                i++;
                if (content >= maxChars) break;
            }

            if (i >= n)
            {
                var tail = text[start..].Trim();
                if (tail.Length > 0) result.Add(tail);
                break;
            }

            int cut = lastSentenceBreak > start ? lastSentenceBreak
                    : lastClauseBreak > start ? lastClauseBreak
                    : i;
            var chunk = text[start..cut].Trim();
            if (chunk.Length > 0) result.Add(chunk);
            start = cut;
        }
        return result;
    }

    /// <summary>
    /// 防止模型把上下文原样复述出来：识别结果以上下文末尾的一段（≥ 6 字）开头时去掉这一段。
    /// （大模型偶尔会“接着上文往下写”，把系统提示里的文字带进输出，表现为文字重复。）
    /// </summary>
    public static string StripEchoedContext(string text, string context) => StripEchoedContext(text, context, null);

    /// <summary>
    /// 增强版上文回显剥离：先做精确后缀匹配；若提供 <paramref name="rawHint"/> 且输出以近似复述的上下文开头
    /// （如丢掉上文末尾一两个字，或 CTC 模型将上文与口述拼在一起输出），则结合 <paramref name="rawHint"/> 锚点精准切掉上文前缀。
    /// </summary>
    public static string StripEchoedContext(string text, string context, string? rawHint)
    {
        if (text.Length == 0 || string.IsNullOrEmpty(context)) return text;
        static string Norm(string x) => new string(x.Where(ch => !CharUtil.IsPunct(ch) && !char.IsWhiteSpace(ch)).ToArray());
        var ctx = Norm(SessionContextMemory.TrimContext(context, LlamaTextPolisher.MaxPolisherContextChars));
        if (ctx.Length < 6) return text;
        // 1. 找出 text 开头与 ctx 某个后缀完全相同的最长部分（忽略标点和空白）
        int best = 0;
        for (int len = Math.Min(ctx.Length, LlamaTextPolisher.MaxPolisherContextChars); len >= 6; len--)
        {
            var suffix = ctx[^len..];
            int i = 0, matched = 0;
            while (i < text.Length && matched < suffix.Length)
            {
                char ch = text[i];
                if (CharUtil.IsPunct(ch) || char.IsWhiteSpace(ch)) { i++; continue; }
                if (ch != suffix[matched]) break;
                matched++; i++;
            }
            if (matched == suffix.Length) { best = i; break; }
        }
        if (best > 0)
        {
            while (best < text.Length && (CharUtil.IsPunct(text[best]) || char.IsWhiteSpace(text[best]))) best++;
            return text[best..];
        }

        // 2. 模糊前缀回显剥离（仅在提供 rawHint 且明确检测到 text 以 ctx 开头时启用）
        if (string.IsNullOrEmpty(rawHint)) return text;
        var rawNorm = Norm(rawHint);
        if (rawNorm.Length < 3) return text;

        var outNormChars = new List<char>(text.Length);
        var outIdxMap = new List<int>(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            if (CharUtil.IsPunct(ch) || char.IsWhiteSpace(ch)) continue;
            outNormChars.Add(ch);
            outIdxMap.Add(i);
        }
        if (outNormChars.Count <= 6) return text;

        // 2a. 确认输出头部确实复述了上文（前至多 24 字 LCS 命中率 ≥ 60% 且至少 6 字）
        int probeCtx = Math.Min(ctx.Length, 24);
        int probeOut = Math.Min(outNormChars.Count, probeCtx + 4);
        int lcs = LcsLength(ctx.AsSpan(0, probeCtx), outNormChars, probeOut);
        if (lcs < 6 || lcs * 10 < probeCtx * 6) return text;

        // 2b. 在 ctx 结束位置附近寻找与 rawNorm 头部（允许首部少 0–2 字）最吻合的切点
        int minPos = Math.Max(4, ctx.Length - 8);
        int maxPos = Math.Min(outNormChars.Count - 1, ctx.Length + 6);
        int bestPos = -1;
        int bestScore = int.MinValue;
        for (int pos = minPos; pos <= maxPos; pos++)
        {
            for (int rawOff = 0; rawOff <= 2 && rawOff < rawNorm.Length; rawOff++)
            {
                int win = Math.Min(6, Math.Min(rawNorm.Length - rawOff, outNormChars.Count - pos));
                if (win < 2) continue;
                int pts = 0;
                for (int k = 0; k < win; k++)
                {
                    char oc = outNormChars[pos + k];
                    char rc = rawNorm[rawOff + k];
                    if (oc == rc) pts += 3;
                    else if (PolishGuardrail.ArePhoneticallyPlausible(oc, rc)) pts += 2;
                }
                int minPts = Math.Min(win, 3) * 2;
                if (pts < minPts) continue;
                int score = pts * 10 - rawOff * 15 - Math.Abs(pos - ctx.Length);
                if (score > bestScore)
                {
                    bestScore = score;
                    bestPos = pos;
                }
            }
        }
        if (bestPos < 0) return text;

        int cut = outIdxMap[bestPos];
        while (cut < text.Length && (CharUtil.IsPunct(text[cut]) || char.IsWhiteSpace(text[cut]))) cut++;
        return text[cut..];
    }

    private static int LcsLength(ReadOnlySpan<char> a, List<char> b, int bLen)
    {
        int n = a.Length, m = bLen;
        var prev = new int[m + 1];
        var curr = new int[m + 1];
        for (int i = 1; i <= n; i++)
        {
            for (int j = 1; j <= m; j++)
                curr[j] = a[i - 1] == b[j - 1] ? prev[j - 1] + 1 : Math.Max(prev[j], curr[j - 1]);
            (prev, curr) = (curr, prev);
        }
        return prev[m];
    }

    /// <summary>拼接各段识别结果：上一段末尾没有标点时补一个逗号（中文）或空格（英文）。</summary>
    public static string JoinSegments(IReadOnlyList<string> parts) => JoinSegments(parts, (IReadOnlyList<JoinKind>?)null);

    /// <summary>
    /// forcedCut[i] 为 true 表示第 i 段开头是强制切点（说话中途切开，不是自然停顿）：
    /// 模型会在每段末尾补句号，这里把前一段末尾的句号/问号换成逗号，避免“严格。控制”这类断句。
    /// </summary>
    public static string JoinSegments(IReadOnlyList<string> parts, IReadOnlyList<bool>? forcedCut) =>
        JoinSegments(parts, forcedCut?.Select(f => f ? JoinKind.Comma : JoinKind.Natural).ToList());

    public static string JoinSegments(IReadOnlyList<string> parts, IReadOnlyList<JoinKind>? joins)
    {
        if (parts.Count == 0) return "";
        var sb = new System.Text.StringBuilder(parts[0]);
        for (int i = 1; i < parts.Count; i++)
        {
            var p = parts[i];
            if (p.Length == 0) continue;
            var kind = joins != null && i < joins.Count ? joins[i] : JoinKind.Natural;
            // v2.0.0 语义边界纠偏：即使物理停顿较长，前段以悬空介词结尾或后段以续接连词开头时自动取消硬句号
            if (kind == JoinKind.Natural && sb.Length > 0 && sb[^1] == '。')
            {
                int downgrade = SemanticPunctuationRepair.SuggestBoundaryDowngrade(sb.ToString(), p);
                if (downgrade == 2) kind = JoinKind.Direct;
                else if (downgrade == 1) kind = JoinKind.Comma;
            }
            if (kind == JoinKind.Direct)
            {
                // 词组之间的短停顿：去掉模型补的句号直接相连（问号、感叹号保留）
                while (sb.Length > 0 && (sb[^1] is '。' or '.' || char.IsWhiteSpace(sb[^1]))) sb.Length--;
                if (sb.Length > 0 && CharUtil.IsLatinOrDigit(sb[^1]) && CharUtil.IsLatinOrDigit(p[0])) sb.Append(' ');
                sb.Append(p);
                continue;
            }
            if (kind == JoinKind.Comma)
            {
                while (sb.Length > 0 && (sb[^1] is '。' or '.' or '！' or '？' || char.IsWhiteSpace(sb[^1]))) sb.Length--;
                if (sb.Length > 0 && !CharUtil.IsPunct(sb[^1]))
                    sb.Append(CharUtil.IsLatinOrDigit(sb[^1]) && CharUtil.IsLatinOrDigit(p[0]) ? " " : "，");
                sb.Append(p);
                continue;
            }
            char last = sb.Length > 0 ? sb[^1] : '。';
            if (!CharUtil.IsPunct(last) && !char.IsWhiteSpace(last))
                sb.Append(CharUtil.IsLatinOrDigit(last) && CharUtil.IsLatinOrDigit(p[0]) ? " " : "，");
            sb.Append(p);
        }
        return sb.ToString();
    }
}
