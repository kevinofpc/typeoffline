using System.Diagnostics;
using VoiceInput.Text;

namespace VoiceInput.Core;

/// <summary>前台焦点目标快照（平台无关，供流式五重安全锁判断）。</summary>
public readonly record struct StreamingTargetSnapshot(
    nint WindowHandle,
    uint ProcessId,
    string? ProcessName,
    bool HasInputFocus,
    bool IsElevated,
    bool AnyModifierHeld);

/// <summary>流式上屏与安全锁所需的平台交互抽象（与 Win32/WPF 解耦，便于全链路仿真测试）。</summary>
public interface IStreamingInputSink
{
    StreamingTargetSnapshot GetCurrentTarget();
    bool UserIntervened { get; }
    void ResetUserIntervention();
    (bool Readable, string Text) ReadCaretBefore(int maxChars, int timeoutMs);
    bool EmitDelta(string text, StreamingTargetSnapshot target);
    bool ApplyCorrection(int backspaceCount, string appendText, StreamingTargetSnapshot target);
}

/// <summary>一次免按流式上屏会话结束后的汇总结果。</summary>
public sealed record StreamingSessionResult
{
    public RecognitionStatus Status { get; init; } = RecognitionStatus.NoSpeech;
    public EffectiveStreamingTrack TrackUsed { get; init; }
    public string RawText { get; init; } = "";
    public string RuleDraftText { get; init; } = "";
    public string FinalText { get; init; } = "";
    /// <summary>若中途因切窗/失焦冻结实时写入，这里保存尚未写入输入框的尾段文本供上层兜底粘贴或复制。</summary>
    public string UnemittedRemainder { get; init; } = "";
    public bool AnyEmittedLive { get; init; }
    public int SegmentsCommitted { get; init; }
    public int Track1DeltasEmitted { get; init; }
    public int CorrectionsApplied { get; init; }
    public int CorrectionsSkippedBySafety { get; init; }
    public double AudioSeconds { get; init; }
    public double AsrMs { get; init; }
    public double PolishMs { get; init; }
}

/// <summary>
/// v2.1.0 流式实时上屏会话协调器（统一封装方案一「意群分段零回删直出」与方案二「双轨流式初稿 + 五重安全锁静默二修」）：
/// <list type="bullet">
/// <item>单会话串行写线程模型：第一轨出字与第二轨 LCP 二修严格串行，彻底杜绝句二覆盖句一或乱序退格；</item>
/// <item>第二轨每完成一小句校准，自动写入纯内存 <see cref="SessionContextMemory"/>，实现长文口述跨段语境接力；</item>
/// <item>五重安全锁任一不通过即拒发 Backspace，遇 Excel/终端/远程桌面自动降级为方案一零回删模式。</item>
/// </list>
/// </summary>
public sealed class StreamingLiveSession : IDisposable
{
    public int PollMs { get; init; } = 100;
    public double DualMinUtteranceSeconds { get; init; } = 2.0;
    // Silero VAD 闭合片段时自身已吃掉 ~0.23s 静音，因此 0.60s 阈值对应约 0.83s 真实停顿（过滤 0.5–0.6s 思考气口）
    public double DualPauseCommitSeconds { get; init; } = 0.60;
    public double DualLongBreathSeconds { get; init; } = 9.0;
    public double SegmentMinPhraseSeconds { get; init; } = 2.0;
    // 0.55s 阈值对应约 0.78s 真实停顿（过滤短思考停顿，同时在 0.8s 句末停顿处果断上屏）
    public double SegmentPauseCommitSeconds { get; init; } = 0.55;
    public double SegmentLongBreathSeconds { get; init; } = 8.0;
    public double HardMaxSegmentSeconds { get; init; } = 15.0;

    private readonly RecognitionPipeline _pipeline;
    private readonly StreamingPreview? _streamingPreview;
    private readonly IStreamingInputSink _sink;
    private readonly Func<int, float[]?> _fetch;
    private readonly SessionContextMemory? _sessionMemory;
    private readonly StreamingTargetSnapshot _anchorTarget;
    private readonly InputScene _scene;
    private readonly PunctuationMode _punctMode;
    private readonly bool _enableContext;
    private readonly EffectiveStreamingTrack _track;
    private readonly PhraseStabilizer _stabilizer = new();
    private readonly StreamingAudioGuard _audioGuard = new();
    private OnlineSpeechDenoiserSession? _onlineDenoiser;

    private readonly CancellationTokenSource _cts = new();
    private readonly Thread _thread;
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    // 以下状态全部仅在单写线程内读写（Finish 先 Join 线程后再读取），零锁竞争
    private float[] _buf = new float[16000 * 30];
    private int _receivedSamples;
    private int _previewFedSamples;
    private int _utteranceStartSample;
    private long _lastPreviewDecodeMs;
    private long _lastVadCheckMs;
    private bool _noisyLogged;
    private string _initialUiaContext = "";
    private string _currentSentenceEmitted = "";
    private string _totalCommittedText = "";
    private readonly List<string> _rawParts = new();
    private readonly List<string> _ruleParts = new();
    private readonly List<string> _finalParts = new();
    private bool _liveFrozen;
    private bool _anyEmittedLive;
    private int _segmentsCommitted;
    private int _track1Deltas;
    private int _correctionsApplied;
    private int _correctionsSkipped;
    private double _totalAsrMs;
    private double _totalPolishMs;
    private volatile bool _disposed;

    public EffectiveStreamingTrack Track => _track;
    public RecognitionPipeline Pipeline => _pipeline;
    public bool AnyEmittedLive => _anyEmittedLive;

    /// <summary>设置录音起录时异步读到的初始光标前文。</summary>
    public string InitialContext
    {
        get => Volatile.Read(ref _initialUiaContext);
        set => Volatile.Write(ref _initialUiaContext, value ?? "");
    }

    public StreamingLiveSession(
        RecognitionPipeline pipeline,
        StreamingPreview? streamingPreview,
        IStreamingInputSink sink,
        Func<int, float[]?> fetch,
        StreamingTargetSnapshot anchorTarget,
        EffectiveStreamingTrack track,
        PunctuationMode punctMode,
        InputScene scene,
        SessionContextMemory? sessionMemory = null,
        bool enableContext = true)
    {
        _pipeline = pipeline;
        // v2.2.0 开启主说话人声纹锁时，禁止未做声纹核验的第一轨直接吐字，自动降级为方案一（每句先经声纹核验再上屏）
        bool blockUnverifiedTrack1 = pipeline.SpeakerGuard?.IsActive == true;
        _streamingPreview = (track == EffectiveStreamingTrack.DualTrack && !blockUnverifiedTrack1) ? streamingPreview : null;
        _sink = sink;
        _fetch = fetch;
        _anchorTarget = anchorTarget;
        _track = _streamingPreview != null ? track : (track == EffectiveStreamingTrack.DualTrack ? EffectiveStreamingTrack.SegmentDirect : track);
        _punctMode = punctMode;
        _scene = scene;
        _sessionMemory = sessionMemory;
        _enableContext = enableContext;
        if (_track == EffectiveStreamingTrack.DualTrack && pipeline.Denoiser != null && pipeline.NoiseSuppression != NoiseSuppressionProfile.Quiet)
            _onlineDenoiser = pipeline.Denoiser.TryCreateOnlineSession();
        _thread = new Thread(Loop) { IsBackground = true, Name = "StreamingLive", Priority = ThreadPriority.BelowNormal };
    }

    public void Start()
    {
        _streamingPreview?.Begin();
        _stabilizer.Reset();
        _sink.ResetUserIntervention();
        _thread.Start();
    }

    private void Loop()
    {
        var ct = _cts.Token;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (ct.WaitHandle.WaitOne(PollMs)) break;
                var fresh = _fetch(_receivedSamples);
                if (fresh == null) break;
                if (fresh.Length > 0) AppendSamples(fresh);

                if (_liveFrozen) continue;

                // 若前台窗口已经切换，立即冻结实时写入，防止把文字打到别的软件里
                var cur = _sink.GetCurrentTarget();
                if (!IsSameTargetWindow(cur))
                {
                    _liveFrozen = true;
                    Log.Info("流式上屏检测到前台窗口切换，已冻结实时写入");
                    continue;
                }

                if (_track == EffectiveStreamingTrack.DualTrack)
                    TickDualTrack(cur, ct);
                else if (_track == EffectiveStreamingTrack.SegmentDirect)
                    TickSegmentDirect(cur, ct);
            }
        }
        catch (OperationCanceledException) { /* 正常取消退出 */ }
        catch (Exception e)
        {
            Log.Warn($"流式上屏后台循环异常，已安全冻结实时写入: {e.GetType().Name}");
            _liveFrozen = true;
        }
    }

    private void TickDualTrack(StreamingTargetSnapshot cur, CancellationToken ct)
    {
        long nowMs = _clock.ElapsedMilliseconds;
        bool endpointHit = false;

        // 1) 第一轨（v2.1.1 带实时 60Hz 高通 + 底噪自适应静默门控）：
        //    安静环境每 ~180–200ms 经高通滤除工频后喂给流式模型；高底噪环境自动静默第一轨并拉长抗噪窗口，防止裸奔脏字与破坏 STFT 降噪。
        int unpreviewed = _receivedSamples - _previewFedSamples;
        if (_streamingPreview != null && (unpreviewed >= 2880 || (unpreviewed > 0 && nowMs - _lastPreviewDecodeMs >= 180)))
        {
            var rawChunk = _buf.AsSpan(_previewFedSamples, unpreviewed).ToArray();
            _previewFedSamples = _receivedSamples;
            _lastPreviewDecodeMs = nowMs;

            var filteredChunk = _audioGuard.ProcessChunk(rawChunk, out float chunkPeakRms);
            if (_audioGuard.IsNoisyEnvironment)
            {
                if (!_noisyLogged)
                {
                    _noisyLogged = true;
                    Log.Info($"流式上屏检测到高底噪环境(floor={_audioGuard.NoiseFloorRms:F4})，已自动静默第一轨并启用抗噪长窗分段");
                }
            }
            else
            {
                // 纯静音门控：未起句且本帧无有效语音动态时不喂空底噪，避免第一轨闲时乱吐字
                bool hasActivity = _currentSentenceEmitted.Length > 0 ||
                                   chunkPeakRms >= MathF.Max(0.004f, _audioGuard.NoiseFloorRms * 2.0f);
                if (hasActivity)
                {
                    var track1Audio = _onlineDenoiser != null ? _onlineDenoiser.ProcessChunk(filteredChunk) : filteredChunk;
                    if (track1Audio.Length > 0)
                    {
                        var (hyp, isEp) = _streamingPreview.AcceptUtterance(track1Audio);
                        endpointHit = isEp;

                        var delta = _stabilizer.Feed(hyp, nowMs, forceFlush: isEp);
                        if (delta.Length > 0)
                            TryEmitTrack1Delta(delta, cur);
                    }
                }
            }
        }

        // 2) 第二轨触发检查：高底噪环境自动切换为抗噪长窗参数，保留足够噪声参照帧供 AudioPreprocessor STFT 频谱降噪
        bool noisy = _audioGuard.IsNoisyEnvironment;
        double minSec = noisy ? Math.Max(6.0, DualMinUtteranceSeconds) : DualMinUtteranceSeconds;
        double pauseSec = noisy ? Math.Max(1.20, DualPauseCommitSeconds) : DualPauseCommitSeconds;
        double longBreathSec = noisy ? Math.Max(10.0, DualLongBreathSeconds) : DualLongBreathSeconds;

        int pending = _receivedSamples - _utteranceStartSample;
        int minDualSamples = (int)(minSec * 16000);
        if (pending < minDualSamples) return;

        int cutRelative = 0;
        if (!noisy && endpointHit && _currentSentenceEmitted.Length > 0)
        {
            cutRelative = pending;
        }
        else if (nowMs - _lastVadCheckMs >= 250)
        {
            _lastVadCheckMs = nowMs;
            // v2.1.1 防双写硬不变量：当第一轨已向输入框输出初稿时，禁止切在 _previewFedSamples 之前（杜绝孤立第一轨文本导致整句重复双写）
            bool requireEndAligned = _currentSentenceEmitted.Length > 0;
            cutRelative = FindUtteranceCut(
                _buf.AsSpan(_utteranceStartSample, pending).ToArray(),
                minSeconds: minSec,
                pauseSeconds: pauseSec,
                longBreathSeconds: longBreathSec,
                requireEndAligned: requireEndAligned);
        }

        if (cutRelative > 0 && !ct.IsCancellationRequested)
        {
            int cutAbs = _utteranceStartSample + cutRelative;
            if (_currentSentenceEmitted.Length > 0 && cutAbs < _previewFedSamples)
                return;
            CommitCalibratedSegment(cutAbs, isFinalFlush: false, ct);
        }
    }

    private void TickSegmentDirect(StreamingTargetSnapshot cur, CancellationToken ct)
    {
        long nowMs = _clock.ElapsedMilliseconds;
        // 同步追踪环境底噪电平，高底噪时拉长窗口保护 STFT 降噪谱估计
        int unmonitored = _receivedSamples - _previewFedSamples;
        if (unmonitored >= 2880)
        {
            _audioGuard.ProcessChunk(_buf.AsSpan(_previewFedSamples, unmonitored).ToArray(), out _);
            _previewFedSamples = _receivedSamples;
        }

        if (nowMs - _lastVadCheckMs < 250) return;
        _lastVadCheckMs = nowMs;

        bool noisy = _audioGuard.IsNoisyEnvironment;
        double minSec = noisy ? Math.Max(6.0, SegmentMinPhraseSeconds) : SegmentMinPhraseSeconds;
        double pauseSec = noisy ? Math.Max(1.20, SegmentPauseCommitSeconds) : SegmentPauseCommitSeconds;
        double longBreathSec = noisy ? Math.Max(10.0, SegmentLongBreathSeconds) : SegmentLongBreathSeconds;

        int pending = _receivedSamples - _utteranceStartSample;
        if (pending < (int)(minSec * 16000)) return;

        int cutRelative = FindUtteranceCut(
            _buf.AsSpan(_utteranceStartSample, pending).ToArray(),
            minSeconds: minSec,
            pauseSeconds: pauseSec,
            longBreathSeconds: longBreathSec,
            requireEndAligned: false);

        if (cutRelative > 0 && !ct.IsCancellationRequested)
            CommitCalibratedSegment(_utteranceStartSample + cutRelative, isFinalFlush: false, ct);
    }

    private void TryEmitTrack1Delta(string delta, StreamingTargetSnapshot cur)
    {
        if (string.IsNullOrEmpty(delta) || _liveFrozen) return;
        if (!cur.HasInputFocus || cur.IsElevated || cur.AnyModifierHeld || _sink.UserIntervened)
            return;

        // 新一句首段上屏时，按需自动补足跨句衔接符（如聊天无句号模式下补逗号，避免词组粘连）
        string toWrite = _currentSentenceEmitted.Length == 0
            ? StreamingDiffPlanner.FormatNextSegmentJoin(_totalCommittedText, delta, _punctMode, _scene)
            : delta;

        if (_sink.EmitDelta(toWrite, cur))
        {
            _currentSentenceEmitted += toWrite;
            _anyEmittedLive = true;
            _track1Deltas++;
        }
    }

    /// <summary>
    /// 执行第二轨高精度识别与语义整理（SenseVoice + 1.5B SFT + v2.0.0 消歧/断句），
    /// 并经由 LCP 差量规划与五重安全锁安全落地到输入框，同步推进跨句上下文记忆。
    /// </summary>
    private string CommitCalibratedSegment(int cutAbsoluteSample, bool isFinalFlush, CancellationToken ct)
    {
        int len = cutAbsoluteSample - _utteranceStartSample;
        if (len <= 0) return "";

        var segAudio = _buf.AsSpan(_utteranceStartSample, len).ToArray();
        string ctx = BuildRunningContext();
        var r = _pipeline.Process(segAudio, ct, ctx, onPolishing: null, _scene);
        // 若后台被 Finish() 中途取消：绝不清空 _currentSentenceEmitted 或推进游标，交给 Finish 完整收口防双写
        if (r.Status == RecognitionStatus.Cancelled)
            return "";
        _totalAsrMs += r.AsrMs;
        _totalPolishMs += r.PolishMs;

        string unemitted = "";
        if (r.Status == RecognitionStatus.Ok && !string.IsNullOrWhiteSpace(r.FinalText))
        {
            _rawParts.Add(r.RawText);
            _ruleParts.Add(string.IsNullOrEmpty(r.RuleDraftText) ? r.FinalText : r.RuleDraftText);
            _finalParts.Add(r.FinalText);
            _segmentsCommitted++;

            string desired = StreamingDiffPlanner.FormatNextSegmentJoin(_totalCommittedText, r.FinalText, _punctMode, _scene);

            if (_liveFrozen)
            {
                unemitted = desired;
            }
            else
            {
                unemitted = ApplySegmentToInputBox(desired, isFinalFlush);
            }

            _totalCommittedText += desired;
            if (_enableContext)
                _sessionMemory?.Record(_anchorTarget.ProcessName, r.FinalText);
        }
        else if (r.Status == RecognitionStatus.NoSpeech && _currentSentenceEmitted.Length > 0 && _currentSentenceEmitted.Length <= 8 && !_liveFrozen)
        {
            // 若第一轨因咳嗽/突发噪声误吐出 1–8 字幻觉，经五重安全锁安全清除，不留脏字
            ApplySegmentToInputBox("", isFinalFlush);
        }

        // 推进切点并复位单句流式状态；若切点之后已有新音频（下一句开头），同步回灌第一轨不丢字
        _utteranceStartSample = cutAbsoluteSample;
        _currentSentenceEmitted = "";
        _stabilizer.Reset();
        _sink.ResetUserIntervention();

        if (!isFinalFlush && _streamingPreview != null)
        {
            _streamingPreview.ResetUtterance();
            if (_receivedSamples > cutAbsoluteSample)
            {
                _previewFedSamples = cutAbsoluteSample;
            }
        }

        return unemitted;
    }

    private string ApplySegmentToInputBox(string desiredText, bool isFinalFlush)
    {
        var cur = _sink.GetCurrentTarget();
        bool sameWin = IsSameTargetWindow(cur);
        bool unsafeProc = StreamingSafetyPolicy.IsBackspaceUnsafeProcess(cur.ProcessName);

        // 情况 A：方案一或第一轨尚未输出任何初稿 → 纯追加（0 Backspace）
        if (_currentSentenceEmitted.Length == 0)
        {
            var decision = StreamingSafetyPolicy.EvaluateCorrection(new StreamingSafetyCheck(
                SameForegroundWindow: sameWin,
                HasInputFocus: cur.HasInputFocus,
                IsElevatedTarget: cur.IsElevated,
                IsContinuousMode: true,
                AnyModifierHeld: cur.AnyModifierHeld,
                UserIntervened: _sink.UserIntervened,
                IsUnsafeProcess: unsafeProc,
                CaretStatus: CaretVerifyStatus.Unavailable,
                PlannedBackspaces: 0));

            if (decision.AllowCorrection && _sink.EmitDelta(desiredText, cur))
            {
                _anyEmittedLive = true;
                return "";
            }

            if (!sameWin) _liveFrozen = true;
            return isFinalFlush ? desiredText : "";
        }

        // 情况 B：方案二第一轨已输出初稿 → LCP 最长公共前缀差量规划 + 五重安全锁
        var plan = StreamingDiffPlanner.Plan(_currentSentenceEmitted, desiredText);
        if (plan.IsNoOp)
            return "";

        if (!plan.NeedsBackspace)
        {
            // v2.1.1 光标安全护栏：第一轨已输出半句初稿后，若用户中途点鼠标/挪光标，严禁把后半句残片插入用户新光标处破坏原文
            if (_sink.UserIntervened)
            {
                _correctionsSkipped++;
                Log.Info("流式二修尾部续写安全锁跳过: reason=user_intervened");
                return "";
            }

            var appendDecision = StreamingSafetyPolicy.EvaluateCorrection(new StreamingSafetyCheck(
                SameForegroundWindow: sameWin,
                HasInputFocus: cur.HasInputFocus,
                IsElevatedTarget: cur.IsElevated,
                IsContinuousMode: true,
                AnyModifierHeld: cur.AnyModifierHeld,
                UserIntervened: _sink.UserIntervened,
                IsUnsafeProcess: unsafeProc,
                CaretStatus: CaretVerifyStatus.Unavailable,
                PlannedBackspaces: 0));

            if (appendDecision.AllowCorrection && _sink.EmitDelta(plan.AppendText, cur))
            {
                _anyEmittedLive = true;
                _correctionsApplied++;
            }
            else
            {
                _correctionsSkipped++;
            }
            return "";
        }

        // 需要回删尾部差异字符：必须通过完整五重安全锁（含 120ms UIA 光标实测校验）
        CaretVerifyStatus caretStatus = CaretVerifyStatus.Unavailable;
        if (sameWin && cur.HasInputFocus && !cur.IsElevated && !_sink.UserIntervened && !unsafeProc)
        {
            var (readable, beforeText) = _sink.ReadCaretBefore(Math.Max(_currentSentenceEmitted.Length + 8, 32), timeoutMs: 120);
            caretStatus = StreamingSafetyPolicy.VerifyCaretSuffix(beforeText, readable, _currentSentenceEmitted);
        }

        var check = new StreamingSafetyCheck(
            SameForegroundWindow: sameWin,
            HasInputFocus: cur.HasInputFocus,
            IsElevatedTarget: cur.IsElevated,
            IsContinuousMode: true,
            AnyModifierHeld: cur.AnyModifierHeld,
            UserIntervened: _sink.UserIntervened,
            IsUnsafeProcess: unsafeProc,
            CaretStatus: caretStatus,
            PlannedBackspaces: plan.BackspaceCount);

        var gate = StreamingSafetyPolicy.EvaluateCorrection(check);
        if (gate.AllowCorrection)
        {
            if (_sink.ApplyCorrection(plan.BackspaceCount, plan.AppendText, cur))
            {
                _anyEmittedLive = true;
                _correctionsApplied++;
            }
            else
            {
                _correctionsSkipped++;
            }
        }
        else
        {
            _correctionsSkipped++;
            Log.Info($"流式二修安全锁跳过: reason={gate.Reason} backspaces={plan.BackspaceCount}");
        }
        return "";
    }

    /// <summary>在当前未定稿区间寻找语义句末停顿或长气口安全切点（与 v1.9.0 轻声/嘈杂预处理同源）。</summary>
    internal int FindUtteranceCut(float[] region, double minSeconds, double pauseSeconds, double longBreathSeconds, bool requireEndAligned = false)
    {
        int minSamples = (int)(minSeconds * 16000);
        int maxSamples = (int)(HardMaxSegmentSeconds * 16000);
        int pauseSamples = (int)(pauseSeconds * 16000);
        int vadPad = (int)(_pipeline.Vad.PaddingSeconds * 16000);

        AudioPreprocessor.PreprocessStats preStats = default;
        float[] vadRegion = region;
        float? vadThreshold = null;
        float? vadMinSpeech = null;
        var mode = _pipeline.NoiseSuppression;
        if (_pipeline.AudioPreprocessEnabled)
        {
            preStats = AudioPreprocessor.ProcessWithStats(region, mode, _pipeline.Denoiser);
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

        // 1) 优先取句间自然停顿（含真实双向 padding 还原）；若第一轨已出字（requireEndAligned），跳过中段早切以防孤立后半段初稿
        if (!requireEndAligned)
        {
            int best = 0;
            for (int i = 0; i + 1 < spans.Count; i++)
            {
                int gapStart = spans[i].End, gapEnd = spans[i + 1].Start;
                int trueGap = (gapEnd - gapStart) + 2 * vadPad;
                int mid = (gapStart + gapEnd) / 2;
                if (gapStart >= minSamples && mid <= maxSamples && trueGap >= pauseSamples)
                    best = mid;
            }
            if (best > 0) return best;
        }

        // 2) 末尾静音达到停顿阈值：刚说完一小句，对齐末尾完整提交
        if (spans.Count > 0)
        {
            int lastEnd = spans[^1].End;
            int trueTrail = (region.Length - lastEnd) + vadPad;
            if (lastEnd >= minSamples / 2 && lastEnd <= maxSamples && trueTrail >= pauseSamples)
                return requireEndAligned ? region.Length : Math.Min(region.Length, lastEnd + Math.Min(1600, (region.Length - lastEnd) / 2));
        }
        else if (region.Length >= maxSamples && !preStats.HasQuietSpeechCandidate)
        {
            // 一整段纯静音，直接推进游标跳过
            return region.Length;
        }

        // 3) 连续长气口不停顿：找最安静的短停顿切分（仅在未对齐约束或已超长时触发）
        if (!requireEndAligned && region.Length >= (int)(longBreathSeconds * 16000))
        {
            var pause = IncrementalSession.LongestPause(region, minSamples, Math.Min(maxSamples, region.Length - 4800));
            if (pause.Length >= (int)(0.15 * 16000))
                return pause.Start + pause.Length / 2;
        }

        // 4) 硬上限保底：在上限处切分（requireEndAligned 时完整覆盖当前缓冲防双写）
        if (region.Length > maxSamples)
        {
            if (requireEndAligned) return region.Length;
            int search = Math.Min(maxSamples / 2, (int)(_pipeline.Vad.CutSearchSeconds * 16000));
            return VadSegmenter.QuietestPoint(region, maxSamples - search, maxSamples);
        }

        return 0;
    }

    /// <summary>
    /// v2.1.1 实时流式声学防护器（零外部依赖，&lt; 0.2ms / 200ms 音频块）：
    /// 1) 连续有状态二阶巴特沃斯 60Hz 高通滤波（实时滤除 50Hz 工频与空调轰鸣，块间无缝无爆音）；
    /// 2) 10 秒滑动底噪分位估计（P10/P15/P90），实时判定高底噪环境并自动静默裸奔第一轨，守护抗噪识别质量。
    /// </summary>
    internal sealed class StreamingAudioGuard
    {
        private const int FrameSize = 320; // 20ms @ 16kHz
        private const int HistoryCapacity = 500; // 10.0s 滑动窗：连续说话数秒也不会把安静底噪挤出窗口造成误判

        private readonly double _b0, _b1, _b2, _a1, _a2;
        private double _x1, _x2, _y1, _y2;
        private bool _initialized;

        private readonly float[] _frameRmsHistory = new float[HistoryCapacity];
        private int _historyCount;
        private int _historyCursor;
        private int _quietStreakFrames;

        public float NoiseFloorRms { get; private set; }
        public bool IsNoisyEnvironment { get; private set; }

        public StreamingAudioGuard()
        {
            double omega = 2.0 * Math.PI * AudioPreprocessor.HighPassCutoffHz / AudioPreprocessor.SampleRate;
            double sn = Math.Sin(omega);
            double cs = Math.Cos(omega);
            double alpha = sn / Math.Sqrt(2.0);
            double a0 = 1.0 + alpha;
            _b0 = (1.0 + cs) / 2.0 / a0;
            _b1 = -(1.0 + cs) / a0;
            _b2 = (1.0 + cs) / 2.0 / a0;
            _a1 = -2.0 * cs / a0;
            _a2 = (1.0 - alpha) / a0;
        }

        public float[] ProcessChunk(float[] input, out float peakFrameRms)
        {
            peakFrameRms = 0f;
            if (input.Length == 0) return input;

            var output = new float[input.Length];
            for (int i = 0; i < input.Length; i++)
            {
                float raw = input[i];
                double x = float.IsFinite(raw) ? raw : 0.0;
                if (!_initialized)
                {
                    _x1 = x; _x2 = x; _y1 = 0.0; _y2 = 0.0;
                    _initialized = true;
                }
                double y = _b0 * x + _b1 * _x1 + _b2 * _x2 - _a1 * _y1 - _a2 * _y2;
                _x2 = _x1; _x1 = x;
                _y2 = _y1; _y1 = y;
                output[i] = (float)Math.Clamp(y, -1.0, 1.0);
            }

            // 按 20ms 帧统计能量并更新滑动底噪估计（P15）
            for (int off = 0; off + FrameSize <= output.Length; off += FrameSize)
            {
                double sumSq = 0;
                for (int k = 0; k < FrameSize; k++)
                {
                    float v = output[off + k];
                    sumSq += (double)v * v;
                }
                float rms = (float)Math.Sqrt(sumSq / FrameSize);
                if (rms > peakFrameRms) peakFrameRms = rms;

                _frameRmsHistory[_historyCursor] = rms;
                _historyCursor = (_historyCursor + 1) % HistoryCapacity;
                if (_historyCount < HistoryCapacity) _historyCount++;
            }

            if (_historyCount >= 15)
            {
                var copy = new float[_historyCount];
                Array.Copy(_frameRmsHistory, 0, copy, 0, _historyCount);
                Array.Sort(copy);
                float p10 = copy[(int)(_historyCount * 0.10)];
                float p15 = copy[(int)(_historyCount * 0.15)];
                float p90 = copy[(int)(_historyCount * 0.90)];
                NoiseFloorRms = _historyCount >= 40 ? p10 : p15;

                // 条件 1（300ms 极速检出平稳底噪）：底噪偏高且动态比 < 1.9（区分平稳环境噪 vs 开口即说的干净人声）
                bool flatSteadyNoise = p15 >= 0.012f && (p90 / MathF.Max(p15, 1e-5f)) < 1.9f;
                // 条件 2（800ms 跨音节底噪判定）：跨越多个音节间隙后 P10 仍居高不下，确认处于强噪环境
                bool sustainedHighFloor = _historyCount >= 40 && p10 >= 0.014f;

                if (flatSteadyNoise || sustainedHighFloor)
                {
                    IsNoisyEnvironment = true;
                    _quietStreakFrames = 0;
                }
                else if (IsNoisyEnvironment && NoiseFloorRms < AudioPreprocessor.NoisyFloorThreshold * 0.65f)
                {
                    _quietStreakFrames += Math.Max(1, output.Length / FrameSize);
                    if (_quietStreakFrames >= 100) // 连续 2 秒低底噪才解除嘈杂锁定
                        IsNoisyEnvironment = false;
                }
            }
            return output;
        }
    }

    private string BuildRunningContext()
    {
        if (!_enableContext) return "";
        string initial = Volatile.Read(ref _initialUiaContext);
        if (_sessionMemory != null)
            return _sessionMemory.ComposeContext(initial, _anchorTarget.ProcessName, LlamaTextPolisher.MaxPolisherContextChars);
        return SessionContextMemory.TrimContext(
            string.IsNullOrEmpty(_totalCommittedText) ? initial : initial + " " + _totalCommittedText,
            LlamaTextPolisher.MaxPolisherContextChars);
    }

    private bool IsSameTargetWindow(StreamingTargetSnapshot cur) =>
        cur.WindowHandle != 0 &&
        cur.WindowHandle == _anchorTarget.WindowHandle &&
        cur.ProcessId == _anchorTarget.ProcessId;

    private void AppendSamples(float[] fresh)
    {
        if (_receivedSamples + fresh.Length > _buf.Length)
            Array.Resize(ref _buf, Math.Max(_buf.Length * 2, _receivedSamples + fresh.Length));
        Array.Copy(fresh, 0, _buf, _receivedSamples, fresh.Length);
        _receivedSamples += fresh.Length;
    }

    /// <summary>用户停止免按录音后调用：收口最后一段音频并执行最终校准，返回整场汇总结果。</summary>
    public StreamingSessionResult Finish(float[] fullAudio, CancellationToken ct = default)
    {
        _cts.Cancel();
        if (_thread.IsAlive) _thread.Join();
        _streamingPreview?.End();

        // 把完整录音补齐到内部缓冲区（确保收口不漏最后几百毫秒）
        if (fullAudio.Length > _receivedSamples)
        {
            if (fullAudio.Length > _buf.Length) Array.Resize(ref _buf, fullAudio.Length);
            Array.Copy(fullAudio, _receivedSamples, _buf, _receivedSamples, fullAudio.Length - _receivedSamples);
            _receivedSamples = fullAudio.Length;
        }

        string remainder = "";
        int tailSamples = fullAudio.Length - _utteranceStartSample;
        if (!ct.IsCancellationRequested && (tailSamples > 800 || _currentSentenceEmitted.Length > 0))
        {
            // 若录音未超过 50ms 音频却有第一轨输出，仍用完整段兜底
            if (fullAudio.Length > _utteranceStartSample)
                remainder = CommitCalibratedSegment(fullAudio.Length, isFinalFlush: true, ct);
        }

        string finalAll = JoinParts(_finalParts);
        string rawAll = JoinParts(_rawParts);
        string ruleAll = JoinParts(_ruleParts);

        return new StreamingSessionResult
        {
            Status = finalAll.Length == 0 ? RecognitionStatus.NoSpeech : RecognitionStatus.Ok,
            TrackUsed = _track,
            RawText = rawAll,
            RuleDraftText = ruleAll,
            FinalText = finalAll,
            UnemittedRemainder = remainder,
            AnyEmittedLive = _anyEmittedLive,
            SegmentsCommitted = _segmentsCommitted,
            Track1DeltasEmitted = _track1Deltas,
            CorrectionsApplied = _correctionsApplied,
            CorrectionsSkippedBySafety = _correctionsSkipped,
            AudioSeconds = fullAudio.Length / 16000.0,
            AsrMs = _totalAsrMs,
            PolishMs = _totalPolishMs,
        };
    }

    private string JoinParts(List<string> parts)
    {
        if (parts.Count == 0) return "";
        string acc = parts[0];
        for (int i = 1; i < parts.Count; i++)
            acc += StreamingDiffPlanner.FormatNextSegmentJoin(acc, parts[i], _punctMode, _scene);
        return acc;
    }

    public void Cancel()
    {
        _cts.Cancel();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        if (_thread.IsAlive && Thread.CurrentThread != _thread) _thread.Join(2000);
        _streamingPreview?.End();
        try { _onlineDenoiser?.Dispose(); }
        catch (Exception ex) { Log.Debug($"StreamingLiveSession denoiser dispose: {ex.GetType().Name}"); }
        _onlineDenoiser = null;
        _cts.Dispose();
    }
}
