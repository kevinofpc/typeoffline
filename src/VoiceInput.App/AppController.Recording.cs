using System.Collections.Concurrent;
using System.Diagnostics;
using System.Windows;
using VoiceInput.Core;
using VoiceInput.Platform;
using VoiceInput.Text;

namespace VoiceInput.App;

public sealed partial class AppController
{
    // ================= 快捷键与录音（控制线程） =================

    private static void Loop(BlockingCollection<Action> q)
    {
        foreach (var a in q.GetConsumingEnumerable())
        {
            try { a(); } catch (Exception e) { Log.Error("控制线程异常", e); }
        }
    }

    /// <summary>投递到控制线程；程序退出后（队列已关闭）静默丢弃，避免线程池里抛异常导致进程崩溃。</summary>
    private void TryControl(Action a)
    {
        try { if (!_control.IsAddingCompleted) _control.Add(a); }
        catch (InvalidOperationException) { /* 退出时队列已关闭 */ }
    }

    private void OnHotkey(HotkeyEvent e)
    {
        switch (e)
        {
            case HotkeyEvent.PressStart:
                BeginRecording(continuous: false);
                break;
            case HotkeyEvent.TapReleased:
                // 按住不到 300ms：误触，不输出任何文字
                if (_state.IsRecording && !_state.IsContinuous) CancelRecording(silent: true);
                break;
            case HotkeyEvent.HoldReleased:
                if (_state.IsRecording && !_state.IsContinuous) EndRecording();
                break;
            case HotkeyEvent.ContinuousStart:
                if (_state.IsRecording) CancelRecording(silent: true);
                BeginRecording(continuous: true);
                break;
            case HotkeyEvent.ContinuousStop:
                if (_state.IsContinuous) EndRecording();
                break;
            case HotkeyEvent.Cancel:
                if (_state.IsRecording) CancelRecording(silent: false);
                break;
            case HotkeyEvent.CopyRawDraft:
                if (!_state.IsRecording && HasLastRuleDraft) CopyLastRuleDraft();
                break;
        }
    }

    private void BeginRecording(bool continuous)
    {
        var pipeRef = _pipelineRef;
        RefCounted<RecognitionPipeline>.Lease pipeLease = default;
        if (pipeRef == null || !pipeRef.TryAcquire(out pipeLease))
        {
            // 启动失败时必须同步回滚 HotkeyPoller 免按状态，避免下次按键被误当作 ContinuousStop 吞掉
            _hotkey.RecordingActive = false;
            if (continuous) _hotkey.ResetState();
            var msg = _loadError ?? Strings.LoadingModel;
            Ui(() => _float?.ShowMessage(msg, _loadError != null, 2000));
            return;
        }
        // FR-08 每次录音前检查麦克风
        var st = _mic.Start();
        if (st != MicStatus.Ok)
        {
            pipeLease.Dispose();
            _hotkey.RecordingActive = false;
            if (continuous) _hotkey.ResetState();
            ShowMicError(st);
            return;
        }
        RefCounted<ITextPolisher>.Lease polLease = default;
        _polisherRef?.TryAcquire(out polLease);
        RefCounted<StreamingPreview>.Lease prevLease = default;
        _previewRef?.TryAcquire(out prevLease);

        ReleaseActiveSessionLeases();
        _activePipelineLease = pipeLease;
        _activePolisherLease = polLease;
        _activePreviewLease = prevLease;

        int session = _state.Begin(continuous);
        _hotkey.RecordingActive = true;

        var pipeline = pipeLease.Value;
        bool liveStarted = TryStartStreamingLive(continuous, pipeline, prevLease.IsValid ? prevLease.Value : null);
        if (!liveStarted)
        {
            var cfg = _config.Effective;
            int micGen = _mic.Generation;
            _liveFrontEnd = _liveFrontEndHost.StartSession(
                cfg.EffectiveNoiseSuppressionMode,
                cfg.AudioPreprocessEnabled,
                _denoiser,
                pipeline.Vad,
                _speakerGuard.IsActive ? _speakerGuard.CalibratedSpeechRms : 0f,
                level => _float?.SetLevel(level),
                from => _mic.ReadFrom(micGen, from));
            StartIncremental(pipeline);
            StartContextRead(pipeline);
            if (_preview != null) _previewQueue.Add(Array.Empty<float>()); // 开始标记
        }
        else
        {
            StartContextRead(pipeline);
        }
        Ui(() => _float?.ShowListening(continuous ? Strings.ContinuousListening : Strings.Listening, showLevel: true, interactiveHandsFree: continuous));
        _maxTimer?.Dispose();
        int maxSec = continuous ? MaxContinuousSeconds : MaxHoldSeconds;
        _maxTimer = new Timer(_ => TryControl(() =>
        {
            if (_state.IsActiveSession(session))
            {
                Log.Info(continuous ? "连续输入达到 5 分钟，自动结束" : "按住超过 60 秒，自动结束");
                EndRecording();
                _hotkey.ResetState();
            }
        }), null, maxSec * 1000, Timeout.Infinite);
    }

    private void ReleaseActiveSessionLeases()
    {
        var p = _activePipelineLease; _activePipelineLease = default;
        var pol = _activePolisherLease; _activePolisherLease = default;
        var prev = _activePreviewLease; _activePreviewLease = default;
        prev.Dispose();
        pol.Dispose();
        p.Dispose();
    }

    private void ShowMicError(MicStatus st)
    {
        var (msg, ms) = st switch
        {
            MicStatus.PrivacyDenied => (Strings.MicPrivacyDenied, 6000),
            MicStatus.NoDevice => (Strings.NoMicrophone, 3000),
            _ => (Strings.MicOpenFailed, 3000),
        };
        Log.Warn($"麦克风不可用: {st}");
        Ui(() => _float?.ShowMessage(msg, true, ms));
    }

    private void EndRecording()
    {
        _maxTimer?.Dispose();
        _maxTimer = null;
        var frontEnd = _liveFrontEnd;
        _liveFrontEnd = null;
        // v2.3.0 动态尾静音收口：录音期流式 VAD 确认松手前已静音 ≥120ms 直接 0ms 立即停止，消除 100ms 固定盲等
        int tailMs = frontEnd?.SuggestedTailMs ?? MicrophoneCapture.TailMs;
        var audio = _mic.Stop(tailMs);
        long released = Stopwatch.GetTimestamp();
        _state.TryEnd(out bool wasContinuous);
        _hotkey.RecordingActive = false;
        var live = _streamingLive;
        _streamingLive = null;
        var liveSink = _streamingSink;
        _streamingSink = null;
        if (live == null && _preview != null) _previewQueue.Add(null); // 结束标记
        var inc = _incremental;
        _incremental = null;
        var ctxTask = _contextTask;
        _contextTask = null;
        var pipeLease = _activePipelineLease; _activePipelineLease = default;
        var polLease = _activePolisherLease; _activePolisherLease = default;
        var prevLease = _activePreviewLease; _activePreviewLease = default;
        // 被隐私设置挡住时 Windows 会送来全零的音频
        if (audio.Length > 0 && audio.All(v => v == 0f) && MicrophoneCapture.IsPrivacyDenied())
        {
            inc?.Dispose();
            frontEnd?.Dispose();
            live?.Dispose();
            liveSink?.Dispose();
            prevLease.Dispose();
            polLease.Dispose();
            pipeLease.Dispose();
            ShowMicError(MicStatus.PrivacyDenied);
            return;
        }
        Interlocked.Increment(ref _pendingJobs);
        Ui(() => _float?.ShowRecognizing());
        _jobs.Add(new Job(audio, released, wasContinuous, inc, ctxTask, live, liveSink, frontEnd, pipeLease, polLease, prevLease));
    }

    private void CancelRecording(bool silent)
    {
        _maxTimer?.Dispose();
        _maxTimer = null;
        _mic.Cancel();
        var frontEnd = _liveFrontEnd;
        _liveFrontEnd = null;
        var inc = _incremental;
        _incremental = null;
        var live = _streamingLive;
        _streamingLive = null;
        var liveSink = _streamingSink;
        _streamingSink = null;
        var pipeLease = _activePipelineLease; _activePipelineLease = default;
        var polLease = _activePolisherLease; _activePolisherLease = default;
        var prevLease = _activePreviewLease; _activePreviewLease = default;

        frontEnd?.Cancel();
        inc?.Cancel();
        live?.Cancel();
        // 在后台按顺序排空并销毁会话，再归还原生模型租约，确保正在跑的后台推理绝不被 UAF
        if (frontEnd != null || inc != null || live != null || pipeLease.IsValid || polLease.IsValid || prevLease.IsValid)
        {
            Task.Run(() =>
            {
                try { frontEnd?.Dispose(); } catch (Exception ex) { Log.Debug($"取消清理 frontEnd 异常: {ex.GetType().Name}"); }
                try { inc?.Dispose(); } catch (Exception ex) { Log.Debug($"取消清理 incremental 异常: {ex.GetType().Name}"); }
                try { live?.Dispose(); } catch (Exception ex) { Log.Debug($"取消清理 streamingLive 异常: {ex.GetType().Name}"); }
                try { liveSink?.Dispose(); } catch (Exception ex) { Log.Debug($"取消清理 streamingSink 异常: {ex.GetType().Name}"); }
                prevLease.Dispose();
                polLease.Dispose();
                pipeLease.Dispose();
            });
        }
        _contextTask = null;
        _state.Cancel();
        _hotkey.RecordingActive = false;
        if (live == null && _preview != null) _previewQueue.Add(null);
        if (Volatile.Read(ref _pendingJobs) == 0) Ui(() => _float?.HideNow());
        else Ui(() => _float?.ShowRecognizing());
        if (!silent) Log.Info("用户取消录音");
    }

    private void OnMicData(float level, float[] samples)
    {
        var frontEnd = _liveFrontEnd;
        if (frontEnd != null)
        {
            // 录音期在线前级会实时输出抗噪近场门控后的干净声波电平给浮窗
            frontEnd.SignalDataAvailable();
        }
        else
        {
            _float?.SetLevel(level);
        }
        if (_streamingLive == null && _preview != null && _state.IsRecording && !_previewQueue.IsAddingCompleted)
        {
            try { _previewQueue.Add(samples); } catch (InvalidOperationException) { /* 退出时队列已关闭 */ }
        }
    }

    // ================= 实时预览（M2，FR-36） =================

    private void PreviewLoop()
    {
        var pending = new List<float[]>();
        int pendingSamples = 0;
        bool active = false;
        long lastUpdate = 0;
        foreach (var item in _previewQueue.GetConsumingEnumerable(_cts.Token))
        {
            try
            {
                var pRef = _previewRef;
                if (pRef == null || !pRef.TryAcquire(out var pLease)) { active = false; continue; }
                using (pLease)
                {
                    var p = pLease.Value;
                    if (item == null) { if (active) p.End(); active = false; pending.Clear(); pendingSamples = 0; continue; }
                    if (item.Length == 0) { p.Begin(); active = true; pending.Clear(); pendingSamples = 0; lastUpdate = Stopwatch.GetTimestamp(); continue; }
                    if (!active) continue;
                    pending.Add(item);
                    pendingSamples += item.Length;
                    // 积累约 200ms 或队列已空时解码一次，保证更新间隔 ≤ 300ms
                    double sinceMs = Stopwatch.GetElapsedTime(lastUpdate).TotalMilliseconds;
                    if (pendingSamples >= 3200 || (_previewQueue.Count == 0 && sinceMs >= 150))
                    {
                        var chunk = AudioUtil.Concat(pending);
                        pending.Clear();
                        pendingSamples = 0;
                        var text = p.Accept(chunk);
                        lastUpdate = Stopwatch.GetTimestamp();
                        Ui(() => _float?.SetPreview(text));
                    }
                }
            }
            catch (Exception e) { Log.Error("实时预览出错", e); active = false; }
        }
    }

    // ================= 识别与上屏（识别线程） =================

    private void WorkerLoop()
    {
        foreach (var job in _jobs.GetConsumingEnumerable(_cts.Token))
        {
            try { ProcessJob(job); }
            catch (Exception e)
            {
                Log.Error("处理识别任务异常", e);
                Ui(() => _float?.ShowMessage(Strings.RecognitionFailed, true));
            }
            finally
            {
                job.PreviewLease.Dispose();
                job.PolisherLease.Dispose();
                job.PipelineLease.Dispose();
                Interlocked.Decrement(ref _pendingJobs);
            }
        }
    }

    /// <summary>v2.1.0 启动免按模式流式实时上屏会话（方案一意群零回删 / 方案二双轨五重安全锁）。</summary>
    private bool TryStartStreamingLive(bool continuous, RecognitionPipeline pipeline, StreamingPreview? preview)
    {
        var cfg = _config.Effective;
        var fg = ForegroundWindow.Get();
        var track = StreamingSafetyPolicy.ResolveTrack(
            cfg.EffectiveStreamingInputMode,
            isContinuousMode: continuous,
            hasStreamingModel: preview != null,
            hasInputFocus: fg.HasInputFocus,
            isElevatedTarget: fg.IsElevated,
            processName: fg.ProcessName);
        if (track == EffectiveStreamingTrack.Disabled) return false;

        try
        {
            int gen = _mic.Generation;
            var sink = new WindowsStreamingInputSink(_inserter, watchUserIntervention: track == EffectiveStreamingTrack.DualTrack);
            var anchor = new StreamingTargetSnapshot(fg.Window, fg.ProcessId, fg.ProcessName, fg.HasInputFocus, fg.IsElevated, TextInserter.IsAnyModifierHeld());
            var scene = AppSceneClassifier.Classify(fg.ProcessName);
            var live = new StreamingLiveSession(
                pipeline,
                track == EffectiveStreamingTrack.DualTrack ? preview : null,
                sink,
                from => _mic.ReadFrom(gen, from),
                anchor,
                track,
                cfg.EffectivePunctuationMode,
                scene,
                _sessionCtx,
                enableContext: cfg.ContextFromCursor);
            live.Start();
            _streamingLive = live;
            _streamingSink = sink;
            Log.Info($"免按流式上屏启动 track={live.Track} target={fg.ProcessName}");
            return true;
        }
        catch (Exception e)
        {
            Log.Warn($"流式上屏启动失败，回退常规识别: {e.GetType().Name}");
            return false;
        }
    }

    /// <summary>开始边说边识别（控制线程调用）。模型未就绪或已关闭时不启动，松开后照常整段识别。</summary>
    private void StartIncremental(RecognitionPipeline pipeline)
    {
        _incremental?.Cancel();
        _incremental = null;
        if (!_config.Effective.IncrementalRecognition) return;
        int gen = _mic.Generation;
        var frontEnd = _liveFrontEnd;
        bool useDenoisedStream = frontEnd?.IsOnlineDenoising == true;
        try
        {
            Func<int, float[]?> fetcher = useDenoisedStream
                ? from => frontEnd!.ReadDenoisedFrom(from)
                : from => _mic.ReadFrom(gen, from);
            var inc = new IncrementalSession(pipeline, fetcher)
            {
                AudioAlreadyDenoised = useDenoisedStream,
                EnableSpeculativeTail = true,
            };
            // v1.7.0 G-02：无专用流式预览模型（如 precision 版）时，将已定稿的前序段实时推送到浮窗预览行，消除长口述“盲说感”
            inc.SegmentCommitted += previewText =>
            {
                if (_preview == null)
                    Ui(() => { if (_state.IsRecording) _float?.SetPreview(previewText); });
            };
            inc.Start();
            _incremental = inc;
        }
        catch (Exception e) { Log.Warn($"边说边识别启动失败: {e.GetType().Name}"); }
    }

    /// <summary>按下快捷键时在后台读取光标前文字并与同应用纯内存跨句会话记忆去重合并（限时 300ms）。</summary>
    private void StartContextRead(RecognitionPipeline pipeline)
    {
        _contextTask = null;
        if (!pipeline.SupportsContext || !_config.Effective.ContextFromCursor) return;
        string proc = "";
        try { proc = ForegroundWindow.Get().ProcessName ?? ""; }
        catch (Exception ex) { Log.Debug($"读取前台进程名异常: {ex.GetType().Name}"); }
        var task = CaretContext.ReadAsync(LlamaTextPolisher.MaxPolisherContextChars, 300)
            .ContinueWith(t =>
            {
                var uia = t.IsCompletedSuccessfully ? t.Result : "";
                return _sessionCtx.ComposeContext(uia, proc, LlamaTextPolisher.MaxPolisherContextChars);
            }, TaskScheduler.Default);
        _contextTask = task;
        var inc = _incremental;
        if (inc != null) _ = task.ContinueWith(t => inc.CursorContext = t.Result, TaskScheduler.Default);
        var live = _streamingLive;
        if (live != null) _ = task.ContinueWith(t => live.InitialContext = t.Result, TaskScheduler.Default);
    }

    private static string WaitContext(Task<string>? t)
    {
        try { return t != null && t.Wait(400) ? t.Result : ""; }
        catch (Exception ex) { Log.Debug($"等待光标上文超时或异常: {ex.GetType().Name}"); return ""; }
    }

    private void ProcessJob(Job job)
    {
        var pipeline = job.PipelineLease.IsValid ? job.PipelineLease.Value : _pipeline;
        if (pipeline == null)
        {
            job.Session?.Dispose();
            job.LiveFrontEnd?.Dispose();
            job.StreamingLive?.Dispose();
            job.StreamingSink?.Dispose();
            Ui(() => _float?.ShowMessage(Strings.LoadingModel));
            return;
        }

        // v2.1.0 免按流式实时上屏会话收口
        if (job.StreamingLive != null)
        {
            job.LiveFrontEnd?.Dispose();
            ProcessStreamingLiveJob(job);
            return;
        }

        // v2.3.0 收口录音期在线 GTCRN 前级（排空最后 1–2 帧 + Flush，常态 < 15ms，松手后 0 重复降噪）
        float[] effectiveAudio = job.Audio;
        bool alreadyOnlineDenoised = false;
        float? preDenoiseFloor = null;
        double frontEndFinishMs = 0;
        if (job.LiveFrontEnd != null)
        {
            using (job.LiveFrontEnd)
            {
                var liveRes = job.LiveFrontEnd.Finish(job.Audio);
                effectiveAudio = liveRes.Audio;
                alreadyOnlineDenoised = liveRes.AlreadyOnlineDenoised;
                preDenoiseFloor = liveRes.RawFloorRms;
                frontEndFinishMs = liveRes.FinishMs;
            }
        }

        RecognitionResult r;
        Action onPolishing = () => Ui(() => { if (!_state.IsRecording) _float?.ShowPolishing(); });
        var context = WaitContext(job.Context);
        var sceneTarget = ForegroundWindow.Get();
        var scene = AppSceneClassifier.Classify(sceneTarget.ProcessName);
        if (_config.Effective.ContextFromCursor)
            pipeline.UpdateSessionEntities(_sessionCtx.GetSessionEntities(sceneTarget.ProcessName));
        else
            pipeline.UpdateSessionEntities(Array.Empty<string>());

        bool specHit = false;
        if (job.Session != null && job.Session.Pipeline == pipeline)
        {
            job.Session.CursorContext = context;
            using (job.Session)
            {
                r = job.Session.Finish(effectiveAudio, _cts.Token, onPolishing, scene, alreadyOnlineDenoised, preDenoiseFloor);
                specHit = job.Session.SpeculativeAsrHit;
            }
        }
        else
        {
            // 录音期间换了模型：说话时的识别结果作废，用新模型整段识别
            job.Session?.Dispose();
            r = pipeline.Process(effectiveAudio, _cts.Token, context, onPolishing, scene, alreadyOnlineDenoised, preDenoiseFloor);
        }
        LastResult = r;
        bool othersActive() => _state.IsRecording || Volatile.Read(ref _pendingJobs) > 1;
        switch (r.Status)
        {
            case RecognitionStatus.NoSpeech:
                Log.Info(r.RejectedBySpeaker
                    ? $"非本人语音已拦截 音频 {r.AudioSeconds:F1}s 过滤段={r.FilteredChunks}"
                    : $"没有人声 音频 {r.AudioSeconds:F1}s 过滤段={r.FilteredChunks}");
                if (!othersActive()) Ui(() => _float?.ShowMessage(r.RejectedBySpeaker ? Strings.SpeakerRejected : Strings.NoSpeech, false, 1500));
                return;
            case RecognitionStatus.Failed:
                Ui(() => _float?.ShowMessage(Strings.RecognitionFailed, true));
                return;
            case RecognitionStatus.Cancelled:
                return;
        }
        // FR-51 / v1.7.0 G-04：仅在内存中保留最近一次纯规则原稿与最终上屏文本（不写盘，下次覆盖，退出清零）
        _lastRuleDraft = string.IsNullOrEmpty(r.RuleDraftText) ? r.FinalText : r.RuleDraftText;
        _lastFinalText = r.FinalText;
        // FR-28 输入到上屏那一刻的焦点位置
        var target = ForegroundWindow.Get();
        var method = _config.Effective.InsertMethodFor(target.ProcessName);
        var outcome = _inserter.Insert(r.FinalText, method, target);
        double latency = Stopwatch.GetElapsedTime(job.ReleasedTicks).TotalMilliseconds;
        LastLatencyMs = latency;
        // FR-42：日志只记录事件和耗时，不记录文字
        Log.Info($"识别完成 音频 {r.AudioSeconds:F1}s 语音 {r.SpeechSeconds:F1}s 段 {r.Chunks}（说话时预识 {r.ChunksWhileSpeaking} 段/预润色 {r.PolishedChunksWhileSpeaking} 段/投机命中={(specHit ? "是" : "否")}/在线降噪={(alreadyOnlineDenoised ? $"{frontEndFinishMs:F0}ms" : "否")}）VAD {r.VadMs:F0}ms 识别 {r.AsrMs:F0}ms 润色 {r.PolishMs:F0}ms({r.PolishNote}) 整理 {r.PostMs:F0}ms 松开到上屏 {latency:F0}ms 上屏 {outcome}/{method} 进程 {target.ProcessName}");
        _history.Add(r.RawText, r.FinalText);
        // v2.0.0 写入同应用纯内存跨句会话记忆（仅驻留内存 5 分钟，切应用隔离，退出清零）
        if (_config.Effective.ContextFromCursor)
            _sessionCtx.Record(target.ProcessName, r.FinalText);
        // R-04：提取低频专词词频沉淀至本机（仅存词频，不存整句与音频）
        _learned.ObserveFinalText(r.FinalText);
        switch (outcome)
        {
            case InsertOutcome.Inserted:
                if (!othersActive()) Ui(() => { if (!_state.IsRecording) _float?.HideNow(); });
                break;
            case InsertOutcome.CopiedNoFocus:
                Ui(() => _float?.ShowMessage(Strings.Copied));
                break;
            case InsertOutcome.CopiedElevated:
                Ui(() => _float?.ShowMessage(Strings.ElevatedTarget, false, 4000));
                break;
            case InsertOutcome.CopiedFailed:
                Ui(() => _float?.ShowMessage(Strings.InsertFailedCopied, false, 3000));
                break;
            default:
                Ui(() => _float?.ShowMessage(Strings.RecognitionFailed, true));
                break;
        }
    }

    private void ProcessStreamingLiveJob(Job job)
    {
        var live = job.StreamingLive!;
        StreamingSessionResult sr;
        using (live)
        using (job.StreamingSink)
        {
            var ctx = WaitContext(job.Context);
            if (!string.IsNullOrEmpty(ctx)) live.InitialContext = ctx;
            sr = live.Finish(job.Audio, _cts.Token);
        }

        LastResult = new RecognitionResult
        {
            Status = sr.Status,
            RawText = sr.RawText,
            RuleDraftText = sr.RuleDraftText,
            FinalText = sr.FinalText,
            AudioSeconds = sr.AudioSeconds,
            Chunks = sr.SegmentsCommitted,
            AsrMs = sr.AsrMs,
            PolishMs = sr.PolishMs,
            PolishApplied = sr.PolishMs > 0,
            PolishNote = $"stream:{sr.TrackUsed}",
        };
        double latency = Stopwatch.GetElapsedTime(job.ReleasedTicks).TotalMilliseconds;
        LastLatencyMs = latency;
        bool othersActive() => _state.IsRecording || Volatile.Read(ref _pendingJobs) > 1;

        if (sr.Status == RecognitionStatus.NoSpeech && !sr.AnyEmittedLive)
        {
            Log.Info($"流式会话没有人声 音频 {sr.AudioSeconds:F1}s");
            if (!othersActive()) Ui(() => _float?.ShowMessage(Strings.NoSpeech, false, 1500));
            return;
        }

        if (!string.IsNullOrEmpty(sr.FinalText))
        {
            _lastRuleDraft = string.IsNullOrEmpty(sr.RuleDraftText) ? sr.FinalText : sr.RuleDraftText;
            _lastFinalText = sr.FinalText;
            _history.Add(sr.RawText, sr.FinalText);
            _learned.ObserveFinalText(sr.FinalText);
        }

        var outcome = InsertOutcome.Inserted;
        if (!string.IsNullOrEmpty(sr.UnemittedRemainder))
        {
            var target = ForegroundWindow.Get();
            var method = _config.Effective.InsertMethodFor(target.ProcessName);
            outcome = _inserter.Insert(sr.UnemittedRemainder, method, target);
        }

        Log.Info($"流式会话完成 track={sr.TrackUsed} 音频 {sr.AudioSeconds:F1}s 段 {sr.SegmentsCommitted} 第一轨增量 {sr.Track1DeltasEmitted} 二修 {sr.CorrectionsApplied}(跳过 {sr.CorrectionsSkippedBySafety}) 识别 {sr.AsrMs:F0}ms 润色 {sr.PolishMs:F0}ms 收口耗时 {latency:F0}ms 尾段状态 {outcome}");
        switch (outcome)
        {
            case InsertOutcome.Inserted:
                if (!othersActive()) Ui(() => { if (!_state.IsRecording) _float?.HideNow(); });
                break;
            case InsertOutcome.CopiedNoFocus:
                Ui(() => _float?.ShowMessage(Strings.Copied));
                break;
            case InsertOutcome.CopiedElevated:
                Ui(() => _float?.ShowMessage(Strings.ElevatedTarget, false, 4000));
                break;
            case InsertOutcome.CopiedFailed:
                Ui(() => _float?.ShowMessage(Strings.InsertFailedCopied, false, 3000));
                break;
            default:
                Ui(() => _float?.ShowMessage(Strings.RecognitionFailed, true));
                break;
        }
    }

    private sealed class WindowsStreamingInputSink : IStreamingInputSink, IDisposable
    {
        private readonly TextInserter _inserter;
        private readonly UserInterventionMonitor? _monitor;

        public WindowsStreamingInputSink(TextInserter inserter, bool watchUserIntervention)
        {
            _inserter = inserter;
            if (watchUserIntervention)
                _monitor = new UserInterventionMonitor(() => _inserter.IsSelfInjecting);
        }

        public bool UserIntervened => _monitor?.Intervened ?? false;
        public void ResetUserIntervention() => _monitor?.ResetUtterance();

        public StreamingTargetSnapshot GetCurrentTarget()
        {
            var fg = ForegroundWindow.Get();
            return new StreamingTargetSnapshot(fg.Window, fg.ProcessId, fg.ProcessName, fg.HasInputFocus, fg.IsElevated, TextInserter.IsAnyModifierHeld());
        }

        public (bool Readable, string Text) ReadCaretBefore(int maxChars, int timeoutMs)
        {
            try
            {
                var task = CaretContext.ReadWithStatusAsync(maxChars, timeoutMs);
                return task.Wait(timeoutMs + 30) ? task.Result : (false, "");
            }
            catch { return (false, ""); }
        }

        public bool EmitDelta(string text, StreamingTargetSnapshot target) =>
            _inserter.TypeStreamingDelta(text, ForegroundWindow.Get());

        public bool ApplyCorrection(int backspaceCount, string appendText, StreamingTargetSnapshot target) =>
            _inserter.ApplyStreamingCorrection(backspaceCount, appendText, ForegroundWindow.Get());

        public void Dispose() => _monitor?.Dispose();
    }

}
