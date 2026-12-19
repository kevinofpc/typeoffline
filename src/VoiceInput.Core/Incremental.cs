using System.Diagnostics;
using VoiceInput.Text;

namespace VoiceInput.Core;

/// <summary>
/// 边说边识别（增量定稿 + v2.3.0 整段无损停顿投机预识别）：
/// <list type="bullet">
/// <item>长口述遇到句间停顿时，后台先定稿前序段并在完整句界预润色（绝不在悬空过渡语处割裂整句）；</item>
/// <item>中短句（1–6 秒）说话末出现 ≥280ms 停顿时，后台在不提交、不切碎的前提下投机预跑完整尾段 ASR 缓存；
/// 若用户随即松手/按停止键且尾段无新语音，直接命中缓存（松手后 ASR = 0ms）；若用户继续说话则无损作废缓存，100% 保留整段语义上下文。</item>
/// </list>
/// 任何异常都不影响最终结果：会话标记为失效，<see cref="Finish"/> 无感退回整段识别。
/// </summary>
public sealed class IncrementalSession : IDisposable
{
    /// <summary>后台检查新音频的间隔（v2.3.0 由 300ms 降至 150ms 以更快捕获句末停顿）。</summary>
    public int PollMs { get; init; } = 150;
    /// <summary>未定稿的音频至少这么长才永久切分定稿：保留 ≥6 秒完整语境，避免句中思考停顿切碎短句。</summary>
    public double MinSegmentSeconds { get; init; } = 6.0;
    /// <summary>说完最后一句后静音达到这么久，视为一句结束，可以定稿。</summary>
    public double TrailingSilenceSeconds { get; init; } = 0.8;
    /// <summary>未定稿部分超过这么长仍没有明显停顿时，改用短停顿（按音量判断）切分，避免松开后剩下一大段。</summary>
    public double ShortPauseAfterSeconds { get; init; } = 12.0;
    /// <summary>短停顿的最短长度。</summary>
    public double MinShortPauseSeconds { get; init; } = 0.15;
    /// <summary>停顿达到这么长视为分句之间（句号换成逗号）；更短的视为词组之间（直接相连）。</summary>
    public double ClausePauseSeconds { get; init; } = 0.35;
    /// <summary>停顿达到这么长视为自然断句（保留模型给的标点）；放宽至 0.70s 防句中思考停顿误加句号。</summary>
    public double NaturalPauseSeconds { get; init; } = 0.70;
    /// <summary>FR-47 / v2.3.0 单次录音超过此时长（12 秒）且停在完整句边界时，后台提前对已定稿前序段执行轻度润色。</summary>
    public double PrePolishAfterSeconds { get; init; } = 12.0;
    /// <summary>FR-47 触发后台预润色的最小句间停顿时长（默认 0.55 秒）。</summary>
    public double MinSentencePauseSeconds { get; init; } = 0.55;
    /// <summary>v2.3.0 启用整段无损停顿投机预识别（生产录音由 AppController 开启：说话末停顿 ≥350ms 后台预跑 ASR，松手直接命中缓存；默认 false 以保持单测严格非重叠调用契约）。</summary>
    public bool EnableSpeculativeTail { get; init; } = false;
    /// <summary>触发投机尾段预识别的最短待识别时长（秒）。</summary>
    public double SpeculativeMinSeconds { get; init; } = 1.0;
    /// <summary>触发投机尾段预识别的末尾静音时长（秒）。</summary>
    public double SpeculativeSilenceSeconds { get; init; } = 0.35;
    /// <summary>v2.3.0 拉取的音频是否已由 <see cref="LiveAudioFrontEndSession"/> 完成实时 60Hz 高通与在线 GTCRN 降噪。</summary>
    public bool AudioAlreadyDenoised { get; init; } = false;

    private sealed class SpeculativeSnapshot
    {
        public required int CommittedAt;
        public required int ReceivedEnd;
        public required JoinKind LeadingJoin;
        public required RecognitionPipeline.RecognizedParts Parts;
    }

    private readonly RecognitionPipeline _pipeline;
    private readonly Func<int, float[]?> _fetch;
    private readonly CancellationTokenSource _stopCts = new();    // Finish 时触发：通知循环结束，不强杀已启动的投机 ASR 以便直接复用
    private readonly CancellationTokenSource _cancelCts = new();  // Cancel / Dispose 时触发：立即取消一切后台工作
    private readonly Thread _thread;

    // 以下状态只在后台线程里修改；Finish 在线程结束后读取
    private float[] _buf = new float[16000 * 30];   // 已收到的音频（按需扩容）
    private int _receivedSamples;
    private int _committed;              // 已定稿到的样本位置（完整音频坐标）
    private JoinKind _nextJoin = JoinKind.Natural;   // 下一段与本段的拼接方式
    private readonly RecognitionPipeline.RecognizedParts _acc = new();
    private SpeculativeSnapshot? _speculative;
    private int _lastSpeculatedEnd;
    private volatile bool _broken;
    private int _segments;
    private volatile int _polishedSegments;
    private volatile bool _speculativeHit;

    public RecognitionPipeline Pipeline => _pipeline;

    /// <summary>光标前已有的文字（按下快捷键时在后台读取，可能稍后才设置；读不到为空）。</summary>
    public string CursorContext { get => _cursorContext; set => _cursorContext = value ?? ""; }
    private volatile string _cursorContext = "";

    /// <summary>说话过程中已定稿的段数（用于日志）。</summary>
    public int SegmentsWhileSpeaking => _segments;

    /// <summary>FR-47 说话过程中后台已完成预润色的段数。</summary>
    public int PolishedSegmentsWhileSpeaking => _polishedSegments;

    /// <summary>v2.3.0 本次收口是否直接命中了说话末停顿投机预识别缓存（松手后 ASR = 0ms）。</summary>
    public bool SpeculativeAsrHit => _speculativeHit;
    /// <summary>后台停顿投机预识别是否已产出可用缓存（供测试与诊断精确同步，消除固定 Sleep 抖动）。</summary>
    internal bool HasSpeculativeCache => Volatile.Read(ref _speculative) != null;

    /// <summary>已定稿到的秒数（用于测试和日志）。</summary>
    public double CommittedSeconds => _committed / 16000.0;

    /// <summary>v1.7.0 G-02 说话过程中每当有前序段定稿或后台预润色完成时触发，供浮窗实时展示已识别预览文本。</summary>
    public event Action<string>? SegmentCommitted;

    /// <param name="fetch">返回从样本位置 from 开始到当前的新音频；录音已结束或已换成下一次录音时返回 null。</param>
    public IncrementalSession(RecognitionPipeline pipeline, Func<int, float[]?> fetch)
    {
        _pipeline = pipeline;
        _fetch = fetch;
        _thread = new Thread(Loop) { IsBackground = true, Name = "IncrementalAsr", Priority = ThreadPriority.BelowNormal };
    }

    public void Start() => _thread.Start();

    private void Loop()
    {
        var stopCt = _stopCts.Token;
        var cancelCt = _cancelCts.Token;
        try
        {
            while (!stopCt.IsCancellationRequested && !cancelCt.IsCancellationRequested)
            {
                if (stopCt.WaitHandle.WaitOne(PollMs)) break;
                if (cancelCt.IsCancellationRequested) break;
                var fresh = _fetch(_receivedSamples);
                if (fresh == null) break;
                if (fresh.Length > 0)
                {
                    Append(fresh);
                    // 一旦用户继续发出有效语音，立即作废旧投机缓存，完整保留整句上下文
                    if (_speculative != null && AudioUtil.Rms(fresh) > 0.012f)
                        _speculative = null;
                }

                bool committedAny = false;
                while (!stopCt.IsCancellationRequested && !cancelCt.IsCancellationRequested && TryCommitOne(stopCt, cancelCt))
                {
                    committedAny = true;
                }

                if (!committedAny && EnableSpeculativeTail && !stopCt.IsCancellationRequested && !cancelCt.IsCancellationRequested)
                {
                    TrySpeculativeTail(cancelCt);
                }
            }
        }
        catch (Exception e)
        {
            _broken = true;
            Log.Warn($"边说边识别出错，松开后改为整段识别: {e.GetType().Name}");
        }
    }

    /// <summary>
    /// v2.3.0 整段无损停顿投机预识别：
    /// 当未定稿尾段 ≥1.0s 且末尾已出现 ≥280ms 安静停顿时，在后台独立缓冲里提前跑完 SenseVoice ASR，
    /// 不修改 _committed / _acc，绝不切碎整句；松手时若无新语音直接 0ms 命中。
    /// </summary>
    private void TrySpeculativeTail(CancellationToken cancelCt)
    {
        int pending = _receivedSamples - _committed;
        int minSpec = (int)(SpeculativeMinSeconds * 16000);
        int silSamples = Math.Max(1600, (int)(SpeculativeSilenceSeconds * 16000));
        int max = (int)(_pipeline.MaxChunkSeconds * 16000);
        if (pending < Math.Max(minSpec, silSamples + 6400) || pending > max) return;
        if (_speculative != null && _speculative.CommittedAt == _committed) return;
        if (_receivedSamples - _lastSpeculatedEnd < 3200) return;

        var bodySpan = _buf.AsSpan(_committed, pending - silSamples);
        var tailSpan = _buf.AsSpan(_receivedSamples - silSamples, silSamples);
        float bodyRms = AudioUtil.Rms(bodySpan);
        float tailRms = AudioUtil.Rms(tailSpan);
        if (bodyRms < 0.012f) return;
        if (tailRms > MathF.Max(0.0085f, bodyRms * 0.24f)) return;

        int snapEnd = _receivedSamples;
        var region = Range(_committed, snapEnd);
        var specAcc = new RecognitionPipeline.RecognizedParts();
        if (!_pipeline.RecognizeRange(region, _nextJoin, specAcc, cancelCt, _cursorContext, AudioAlreadyDenoised))
            return;

        _lastSpeculatedEnd = snapEnd;
        if (specAcc.Chunks > 0 && specAcc.Texts.Count > 0)
        {
            _speculative = new SpeculativeSnapshot
            {
                CommittedAt = _committed,
                ReceivedEnd = snapEnd,
                LeadingJoin = _nextJoin,
                Parts = specAcc,
            };
        }
    }

    /// <summary>在未定稿的音频里找一个可以定稿的位置并识别这一段。找到并识别了返回 true。</summary>
    private bool TryCommitOne(CancellationToken stopCt, CancellationToken cancelCt)
    {
        int pending = _receivedSamples - _committed;
        int minSeg = (int)(MinSegmentSeconds * 16000);
        if (pending < minSeg) return false;

        var region = Range(_committed, _receivedSamples);
        int cut = FindCommitPoint(region, out var join, out bool isSentencePause);
        if (cut <= 0) return false;

        var seg = region.AsSpan(0, cut).ToArray();
        if (!_pipeline.RecognizeRange(seg, _nextJoin, _acc, cancelCt, _cursorContext, AudioAlreadyDenoised)) return false;
        _committed += cut;
        _nextJoin = join;
        _segments++;
        _speculative = null;
        _lastSpeculatedEnd = _committed;
        EmitPreviewSnapshot();

        // FR-47 / v2.3.0 整句边界保护：仅当总时长 ≥12 秒、遇到真正句间停顿、累积字数足够且前段不以悬空过渡语收尾时，
        // 才在后台预润色前序段，杜绝“接下来。/第二点就是。”这类半句孤立润色。
        if (!stopCt.IsCancellationRequested && !cancelCt.IsCancellationRequested && _pipeline.CanPolish && isSentencePause &&
            _receivedSamples >= (int)(PrePolishAfterSeconds * 16000) &&
            _acc.Texts.Count > _acc.PrePolishedTextCount &&
            ShouldPrePolishPending())
        {
            if (_pipeline.PrePolishPending(_acc, stopCt, _cursorContext))
            {
                _polishedSegments = _acc.PrePolished.Count;
                EmitPreviewSnapshot();
            }
        }
        return true;
    }

    private bool ShouldPrePolishPending()
    {
        int start = _acc.PrePolishedTextCount;
        int count = _acc.Texts.Count - start;
        if (count <= 0) return false;
        int totalChars = 0;
        for (int i = start; i < _acc.Texts.Count; i++)
            totalChars += PolishRouter.CountContentChars(_acc.Texts[i]);
        if (totalChars < 16) return false;
        var lastText = _acc.Texts[^1];
        return !SemanticPunctuationRepair.EndsWithDanglingOpener(lastText);
    }

    private void EmitPreviewSnapshot()
    {
        var handler = SegmentCommitted;
        if (handler == null || _acc.Texts.Count == 0) return;
        try
        {
            var parts = new List<string>(_acc.PrePolished.Count + Math.Max(0, _acc.Texts.Count - _acc.PrePolishedTextCount));
            var joins = new List<JoinKind>(parts.Capacity);
            foreach (var pre in _acc.PrePolished)
            {
                if (pre.FinalText.Length > 0) { parts.Add(pre.FinalText); joins.Add(pre.Join); }
            }
            for (int i = _acc.PrePolishedTextCount; i < _acc.Texts.Count; i++)
            {
                var raw = Text.ChineseScript.ToSimplified(_acc.Texts[i]);
                var clean = _pipeline.PostProcessor.ApplyLexiconOnly(raw);
                if (clean.Length > 0)
                {
                    parts.Add(clean);
                    joins.Add(i < _acc.Joins.Count ? _acc.Joins[i] : JoinKind.Natural);
                }
            }
            var preview = RecognitionPipeline.JoinSegments(parts, joins);
            if (!string.IsNullOrWhiteSpace(preview)) handler(preview);
        }
        catch (Exception ex) { Log.Debug($"Incremental preview handler skipped: {ex.GetType().Name}"); }
    }

    internal int FindCommitPoint(float[] region, out JoinKind join) =>
        FindCommitPoint(region, out join, out _);

    /// <summary>
    /// 在 region（从已定稿位置到当前）里找定稿点：
    /// 1) 优先在停顿处切：取最靠后的、前面已有足够语音且不超过分段上限的停顿，切在停顿中间；
    ///    最后一句后面的静音达到 TrailingSilenceSeconds 也算停顿。
    /// 2) 未定稿部分较长仍没有明显停顿：在最长的短停顿处切，按停顿长短决定拼接方式。
    /// 3) 一直没有停顿且已超过分段上限：在上限前最安静的位置切开，直接相连。
    /// 返回切点（相对 region 的样本数），0 表示暂不定稿；join 是下一段与本段的拼接方式；isSentencePause 表示切点处停顿是否 ≥ 550ms（FR-47）。
    /// </summary>
    internal int FindCommitPoint(float[] region, out JoinKind join, out bool isSentencePause)
    {
        join = JoinKind.Natural;
        isSentencePause = false;
        int minSeg = (int)(MinSegmentSeconds * 16000);
        int max = (int)(_pipeline.MaxChunkSeconds * 16000);
        int minSentPause = (int)(MinSentencePauseSeconds * 16000);
        // Vad.Detect 返回的区间前后各加了 PaddingSeconds（默认 0.25s），还原真实句间静音需补回双向/单向 padding
        int vadPad = (int)(_pipeline.Vad.PaddingSeconds * 16000);
        AudioPreprocessor.PreprocessStats preStats = default;
        float[] vadRegion = region;
        float? vadThreshold = null;
        float? vadMinSpeech = null;
        var mode = _pipeline.NoiseSuppression;
        if (_pipeline.AudioPreprocessEnabled)
        {
            preStats = AudioPreprocessor.ProcessWithStats(region, mode, AudioAlreadyDenoised ? null : _pipeline.Denoiser, AudioAlreadyDenoised);
            vadRegion = preStats.Output;
            (vadThreshold, vadMinSpeech) = mode switch
            {
                NoiseSuppressionProfile.Quiet => (preStats.IsNoisy ? 0.55f : 0.45f, (float?)null),
                NoiseSuppressionProfile.Strong => (preStats.IsNoisy ? 0.72f : 0.66f, 0.22f),
                _ => (preStats.IsNoisy ? 0.62f : 0.54f, (float?)null),
            };
        }
        var spans = _pipeline.Vad.Detect(vadRegion, vadThreshold, vadMinSpeech);
        if (_pipeline.AudioPreprocessEnabled && mode == NoiseSuppressionProfile.Quiet && spans.Count == 0 && preStats.HasQuietSpeechCandidate)
        {
            var boosted = AudioPreprocessor.BoostForQuietFallback(vadRegion, preStats);
            spans = _pipeline.Vad.Detect(boosted, thresholdOverride: 0.28f, minSpeechOverride: 0.10f);
        }
        int best = 0;
        int bestTrueGap = 0;
        for (int i = 0; i + 1 < spans.Count; i++)
        {
            int gapStart = spans[i].End, gapEnd = spans[i + 1].Start;
            int mid = (gapStart + gapEnd) / 2;
            if (gapStart >= minSeg && mid <= max)
            {
                best = mid;
                bestTrueGap = (gapEnd - gapStart) + 2 * vadPad;
            }
        }
        if (spans.Count > 0)
        {
            int lastEnd = spans[^1].End;
            int trail = (int)(TrailingSilenceSeconds * 16000);
            if (lastEnd >= minSeg && lastEnd <= max && region.Length - lastEnd >= trail && lastEnd >= best)
            {
                best = lastEnd;
                bestTrueGap = (region.Length - lastEnd) + vadPad;
            }
        }
        else if (region.Length >= max && !preStats.HasQuietSpeechCandidate)
        {
            return region.Length;
        }
        if (best > 0)
        {
            isSentencePause = bestTrueGap >= minSentPause;
            return best;
        }
        if (region.Length >= (int)(ShortPauseAfterSeconds * 16000))
        {
            var pause = LongestPause(region, minSeg, Math.Min(max, region.Length - 4800));
            if (pause.Length >= (int)(MinShortPauseSeconds * 16000))
            {
                join = pause.Length >= (int)(NaturalPauseSeconds * 16000) ? JoinKind.Natural
                     : pause.Length >= (int)(ClausePauseSeconds * 16000) ? JoinKind.Comma
                     : JoinKind.Direct;
                isSentencePause = pause.Length >= minSentPause;
                return pause.Start + pause.Length / 2;
            }
        }
        if (region.Length > max)
        {
            join = JoinKind.Direct;
            int search = Math.Min(max / 2, (int)(_pipeline.Vad.CutSearchSeconds * 16000));
            return VadSegmenter.QuietestPoint(region, max - search, max);
        }
        return 0;
    }

    /// <summary>
    /// 在 [from, to) 内找最长的低音量段（10ms 一帧）。门限取本段音量的 10% 分位（底噪）和 90% 分位（语音）之间靠近底噪的位置。
    /// </summary>
    public static (int Start, int Length) LongestPause(float[] region, int from, int to)
    {
        const int frame = 160;
        if (to - from < frame * 10) return (0, 0);
        int nAll = region.Length / frame;
        var energy = new double[nAll];
        for (int f = 0; f < nAll; f++)
        {
            double e = 0;
            for (int k = f * frame; k < (f + 1) * frame; k++) e += region[k] * region[k];
            energy[f] = Math.Log10(e / frame + 1e-10);
        }
        var sorted = (double[])energy.Clone();
        Array.Sort(sorted);
        double floor = sorted[(int)(nAll * 0.1)], speech = sorted[(int)(nAll * 0.9)];
        if (speech - floor < 1.0) floor = sorted[(int)(nAll * 0.01)];
        if (speech - floor < 1.0) return (0, 0);
        double th = floor + 0.25 * (speech - floor);
        int bestStart = 0, bestLen = 0, runStart = -1;
        int f0 = from / frame, f1 = Math.Min(nAll, to / frame);
        for (int f = f0; f <= f1; f++)
        {
            bool quiet = f < f1 && energy[f] < th;
            if (quiet && runStart < 0) runStart = f;
            if (!quiet && runStart >= 0)
            {
                int len = f - runStart;
                if (len >= bestLen) { bestLen = len; bestStart = runStart; }
                runStart = -1;
            }
        }
        return (bestStart * frame, bestLen * frame);
    }

    private void Append(float[] fresh)
    {
        if (_receivedSamples + fresh.Length > _buf.Length)
            Array.Resize(ref _buf, Math.Max(_buf.Length * 2, _receivedSamples + fresh.Length));
        Array.Copy(fresh, 0, _buf, _receivedSamples, fresh.Length);
        _receivedSamples += fresh.Length;
    }

    private float[] Range(int from, int to) => _buf.AsSpan(from, to - from).ToArray();

    /// <summary>
    /// 松开后调用：停止后台识别（等待在途段/投机预识别完成），命中投机缓存则跳过尾段 ASR 直接整段润色上屏。
    /// </summary>
    public RecognitionResult Finish(
        float[] fullAudio,
        CancellationToken ct = default,
        Action? onPolishing = null,
        InputScene scene = InputScene.General,
        bool alreadyOnlineDenoised = false,
        float? preDenoiseFloorRms = null)
    {
        var sw = Stopwatch.StartNew();
        _stopCts.Cancel();
        if (_thread.IsAlive) _thread.Join();
        double waitMs = sw.Elapsed.TotalMilliseconds;

        bool sourceMismatch = alreadyOnlineDenoised != AudioAlreadyDenoised;
        if (_broken || sourceMismatch || _committed > fullAudio.Length || !PrefixMatches(fullAudio))
        {
            if (!_broken && !sourceMismatch) Log.Warn("边说边识别的音频与完整录音不一致，改为整段识别");
            return _pipeline.Process(fullAudio, ct, _cursorContext, onPolishing, scene, alreadyOnlineDenoised, preDenoiseFloorRms);
        }
        try
        {
            double asrBefore = _acc.AsrMs, vadBefore = _acc.VadMs;
            bool usedSpeculative = false;

            // v2.3.0 优先命中说话末停顿投机预识别缓存：确认新增尾段无新语音（≤0.6s 且 RMS ≤ 0.012）直接免跑 ASR
            if (_speculative != null && _speculative.CommittedAt == _committed && _speculative.ReceivedEnd <= fullAudio.Length)
            {
                int extraLen = fullAudio.Length - _speculative.ReceivedEnd;
                bool extraQuiet = extraLen == 0 ||
                                  (extraLen <= 9600 && AudioUtil.Rms(fullAudio.AsSpan(_speculative.ReceivedEnd, extraLen)) <= 0.012f);
                if (extraQuiet)
                {
                    MergeParts(_acc, _speculative.Parts);
                    usedSpeculative = true;
                    _speculativeHit = true;
                }
            }

            if (!usedSpeculative)
            {
                var tail = fullAudio.AsSpan(_committed).ToArray();
                if (!_pipeline.RecognizeRange(tail, _nextJoin, _acc, ct, _cursorContext, alreadyOnlineDenoised, preDenoiseFloorRms))
                    return new RecognitionResult { Status = RecognitionStatus.Cancelled };
            }

            var r = _pipeline.Compose(_acc, fullAudio.Length, ct, onPolishing, _cursorContext, scene);
            return r with
            {
                VadMs = usedSpeculative ? 0 : _acc.VadMs - vadBefore,
                AsrMs = waitMs + (usedSpeculative ? 0 : (_acc.AsrMs - asrBefore)),
                ChunksWhileSpeaking = _segments + (usedSpeculative ? 1 : 0),
            };
        }
        catch (Exception e)
        {
            Log.Error("识别失败", e);
            return new RecognitionResult { Status = RecognitionStatus.Failed, Error = e.Message };
        }
    }

    private static void MergeParts(RecognitionPipeline.RecognizedParts dst, RecognitionPipeline.RecognizedParts src)
    {
        dst.Texts.AddRange(src.Texts);
        dst.Joins.AddRange(src.Joins);
        foreach (var c in src.AcousticCandidates)
        {
            if (dst.AcousticCandidates.Count >= 6) break;
            if (!dst.AcousticCandidates.Contains(c, StringComparer.Ordinal))
                dst.AcousticCandidates.Add(c);
        }
        dst.Chunks += src.Chunks;
        dst.FilteredChunks += src.FilteredChunks;
        dst.SpeakerRejectedChunks += src.SpeakerRejectedChunks;
        dst.SpeechSeconds += src.SpeechSeconds;
        dst.VadMs += src.VadMs;
        dst.AsrMs += src.AsrMs;
    }

    /// <summary>抽查已收到的音频与完整录音是否一致（防止缓冲区被意外清空或换成了别的录音）。</summary>
    private bool PrefixMatches(float[] full)
    {
        if (_receivedSamples > full.Length) return false;
        for (int i = 0; i < _receivedSamples; i += 997)
            if (full[i] != _buf[i]) return false;
        return _receivedSamples == 0 || full[_receivedSamples - 1] == _buf[_receivedSamples - 1];
    }

    /// <summary>取消（Esc、换模型、程序退出）：停止后台识别并丢弃结果。</summary>
    public void Cancel()
    {
        _stopCts.Cancel();
        _cancelCts.Cancel();
    }

    public void Dispose()
    {
        _stopCts.Cancel();
        _cancelCts.Cancel();
        if (_thread.IsAlive && Thread.CurrentThread != _thread) _thread.Join(2000);
        _stopCts.Dispose();
        _cancelCts.Dispose();
    }
}
