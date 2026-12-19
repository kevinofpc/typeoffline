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
public sealed partial class StreamingLiveSession : IDisposable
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
}
