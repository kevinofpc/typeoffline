using System.Collections.Concurrent;
using VoiceInput.Text;

namespace VoiceInput.Core;

/// <summary>平台无关录音启动结果状态，供编排层做确定性回滚与提示。</summary>
public enum AudioStartStatus
{
    Ok,
    NoDevice,
    PrivacyDenied,
    OpenFailed,
}

/// <summary>平台无关快捷键语义动作（与 Win32 HotkeyEvent 1:1 对应）。</summary>
public enum CoordinatorHotkeyAction
{
    PressStart,
    TapReleased,
    HoldReleased,
    ContinuousStart,
    ContinuousStop,
    Cancel,
    CopyRawDraft,
}

/// <summary>浮窗/托盘 UI 状态通知最小边界接口。</summary>
public interface IRecordingUiNotifier
{
    void ShowListening(bool continuous);
    void ShowProcessing();
    void ShowMessage(string message, bool isError, int durationMs);
    void Hide();
}

/// <summary>音频采集最小边界接口（包装 MicrophoneCapture）。</summary>
public interface IAudioCaptureSource
{
    AudioStartStatus StartCapture();
    float[] StopCapture(int tailMs);
    void CancelCapture();
}

/// <summary>快捷键状态同步最小边界接口（由 HotkeyPoller 实现）。</summary>
public interface IHotkeySource
{
    bool RecordingActive { get; set; }
    bool Paused { get; set; }
    void ResetState();
}

/// <summary>文本上屏与剪贴板写入最小边界接口（由 TextInserter 实现）。</summary>
public interface ITextOutputSink
{
    bool Insert(string text);
    bool CopyTextAndCancelRestore(string text, bool excludeFromHistory = true);
    void CancelPendingClipboardRestore();
}

/// <summary>可热重载识别引擎最小边界接口（供 RefCounted 租约管理与故障注入测试）。</summary>
public interface ICoordinatorRecognizer : IDisposable
{
    RecognitionResult Recognize(float[] audio, string context, CancellationToken ct);
}

/// <summary>
/// 平台无关语音输入编排核心（按键 → 录音状态机 → 热重载租约 → 串行识别队列 → 上屏/剪贴板/隐私清零）：
/// 与 WPF/Win32 彻底解耦，可在无窗口/无麦克风/无模型环境下执行毫秒级确定性并发与故障注入回归测试。
/// </summary>
public sealed class VoiceInputCoordinator : IDisposable
{
    private sealed record WorkItem(
        float[] Audio,
        RefCounted<ICoordinatorRecognizer>.Lease RecognizerLease,
        string ProcessKey);

    private readonly IAudioCaptureSource _audio;
    private readonly IHotkeySource _hotkey;
    private readonly ITextOutputSink _output;
    private readonly IRecordingUiNotifier _ui;
    private readonly SessionContextMemory _sessionCtx = new();
    private readonly RecordingStateMachine _state = new();

    private readonly BlockingCollection<Action> _control = new();
    private readonly BlockingCollection<WorkItem> _jobs = new();
    private readonly Thread _controlThread;
    private readonly Thread _workerThread;
    private readonly CancellationTokenSource _cts = new();

    private volatile RefCounted<ICoordinatorRecognizer>? _recognizerRef;
    private RefCounted<ICoordinatorRecognizer>.Lease _activeRecLease;
    private Timer? _maxTimer;
    private int _pendingJobs;
    private volatile bool _paused;
    private volatile bool _disposed;
    private volatile string? _lastRuleDraft;
    private volatile string? _lastFinalText;
    private volatile string? _loadError;

    public int MaxHoldMs { get; init; } = 60_000;
    public int MaxContinuousMs { get; init; } = 300_000;
    public int StopTailMs { get; init; } = 0;

    public RecordingPhase Phase => _state.Phase;
    public bool IsRecording => _state.IsRecording;
    public bool IsContinuous => _state.IsContinuous;
    public string? LastRuleDraft => _lastRuleDraft;
    public string? LastFinalText => _lastFinalText;
    public bool HasSessionContext => _sessionCtx.Count > 0;

    public bool Paused
    {
        get => _paused;
        set
        {
            _paused = value;
            _hotkey.Paused = value;
            if (value)
                EnqueueControl(() => { if (_state.IsRecording) CancelRecordingCore(silent: true); });
        }
    }

    public VoiceInputCoordinator(
        IAudioCaptureSource audio,
        IHotkeySource hotkey,
        ITextOutputSink output,
        IRecordingUiNotifier ui)
    {
        _audio = audio;
        _hotkey = hotkey;
        _output = output;
        _ui = ui;
        _controlThread = new Thread(ControlLoop) { IsBackground = true, Name = "CoordinatorControl" };
        _workerThread = new Thread(WorkerLoop) { IsBackground = true, Name = "CoordinatorWorker" };
        _controlThread.Start();
        _workerThread.Start();
    }

    /// <summary>设置加载失败原因（当识别器尚未就绪时作为浮窗错误提示）。</summary>
    public void SetLoadError(string? error) => _loadError = error;

    /// <summary>原子热重载识别器：旧实例通过 RefCounted 延迟到所有在途租约归还后精确释放一次（零 UAF）。</summary>
    public void SetRecognizer(ICoordinatorRecognizer? recognizer, int drainTimeoutMs = 1500)
    {
        var next = recognizer != null
            ? new RefCounted<ICoordinatorRecognizer>(recognizer, r => r.Dispose())
            : null;
        var prev = Interlocked.Exchange(ref _recognizerRef, next);
        if (prev != null)
        {
            prev.WaitForZeroActiveLeases(drainTimeoutMs);
            prev.ReleaseOwner();
        }
        if (recognizer != null) _loadError = null;
    }

    /// <summary>异步投递快捷键事件到串行控制线程。</summary>
    public void HandleHotkey(CoordinatorHotkeyAction action)
    {
        if (_disposed) return;
        EnqueueControl(() => DispatchHotkey(action));
    }

    /// <summary>测试/同步等待：等待当前已入队的全部控制动作执行完毕。</summary>
    public bool WaitForControlIdle(int timeoutMs = 3000)
    {
        if (_disposed) return true;
        using var ev = new ManualResetEventSlim(false);
        EnqueueControl(() => ev.Set());
        return ev.Wait(timeoutMs);
    }

    /// <summary>测试/同步等待：等待所有在途控制与识别任务排空。</summary>
    public bool WaitForAllIdle(int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (!WaitForControlIdle(Math.Max(50, (int)(deadline - Environment.TickCount64))))
                return false;
            if (Volatile.Read(ref _pendingJobs) == 0 && _jobs.Count == 0)
                return true;
            Thread.Sleep(10);
        }
        return Volatile.Read(ref _pendingJobs) == 0 && _jobs.Count == 0;
    }

    /// <summary>主动复制最近一次未润色原稿：必须取消挂起的剪贴板异步恢复，防止覆写用户原稿。</summary>
    public bool CopyLastRuleDraft()
    {
        var draft = _lastRuleDraft;
        if (string.IsNullOrEmpty(draft))
        {
            _ui.ShowMessage("暂无可复制的原稿", isError: false, 1500);
            return false;
        }
        bool ok = _output.CopyTextAndCancelRestore(draft, excludeFromHistory: true);
        _ui.ShowMessage(ok ? "已复制未润色原稿" : "复制失败", isError: !ok, 1800);
        return ok;
    }

    /// <summary>将最近一句上屏文本中的第三人称代词统一替换为目标字并安全写入剪贴板。</summary>
    public bool CopyLastWithPronoun(char targetPronoun)
    {
        var src = _lastFinalText;
        if (string.IsNullOrEmpty(src)) return false;
        var (replaced, count, _) = PronounReplacer.ReplaceWithCount(src, targetPronoun);
        if (count == 0) return false;
        _lastFinalText = replaced;
        return _output.CopyTextAndCancelRestore(replaced, excludeFromHistory: true);
    }

    private void EnqueueControl(Action action)
    {
        try
        {
            if (!_control.IsAddingCompleted) _control.Add(action);
        }
        catch (InvalidOperationException) { /* 退出阶段队列已关闭 */ }
    }

    private void ControlLoop()
    {
        foreach (var a in _control.GetConsumingEnumerable())
        {
            try { a(); }
            catch (Exception ex) { Log.Error("编排控制线程异常", ex); }
        }
    }

    private void DispatchHotkey(CoordinatorHotkeyAction action)
    {
        if (_disposed) return;
        if (_paused && action != CoordinatorHotkeyAction.CopyRawDraft) return;

        switch (action)
        {
            case CoordinatorHotkeyAction.PressStart:
                BeginRecordingCore(continuous: false);
                break;
            case CoordinatorHotkeyAction.TapReleased:
                if (_state.IsRecording && !_state.IsContinuous) CancelRecordingCore(silent: true);
                break;
            case CoordinatorHotkeyAction.HoldReleased:
                if (_state.IsRecording && !_state.IsContinuous) EndRecordingCore();
                break;
            case CoordinatorHotkeyAction.ContinuousStart:
                if (_state.IsRecording) CancelRecordingCore(silent: true);
                BeginRecordingCore(continuous: true);
                break;
            case CoordinatorHotkeyAction.ContinuousStop:
                if (_state.IsContinuous) EndRecordingCore();
                break;
            case CoordinatorHotkeyAction.Cancel:
                if (_state.IsRecording) CancelRecordingCore(silent: false);
                break;
            case CoordinatorHotkeyAction.CopyRawDraft:
                if (!_state.IsRecording && !string.IsNullOrEmpty(_lastRuleDraft)) CopyLastRuleDraft();
                break;
        }
    }

    private void BeginRecordingCore(bool continuous)
    {
        var recRef = _recognizerRef;
        RefCounted<ICoordinatorRecognizer>.Lease lease = default;
        if (recRef == null || !recRef.TryAcquire(out lease))
        {
            _hotkey.RecordingActive = false;
            if (continuous) _hotkey.ResetState();
            _ui.ShowMessage(_loadError ?? "模型加载中，请稍候", isError: _loadError != null, 2000);
            return;
        }

        var st = _audio.StartCapture();
        if (st != AudioStartStatus.Ok)
        {
            lease.Dispose();
            _hotkey.RecordingActive = false;
            if (continuous) _hotkey.ResetState();
            string msg = st switch
            {
                AudioStartStatus.PrivacyDenied => "麦克风权限被系统禁止",
                AudioStartStatus.NoDevice => "未检测到可用麦克风",
                _ => "打开麦克风失败",
            };
            _ui.ShowMessage(msg, isError: true, 3000);
            return;
        }

        ReleaseActiveLease();
        _activeRecLease = lease;
        int session = _state.Begin(continuous);
        _hotkey.RecordingActive = true;
        _ui.ShowListening(continuous);

        _maxTimer?.Dispose();
        int maxMs = Math.Max(10, continuous ? MaxContinuousMs : MaxHoldMs);
        _maxTimer = new Timer(_ => EnqueueControl(() =>
        {
            if (_state.IsActiveSession(session))
            {
                EndRecordingCore();
                _hotkey.ResetState();
            }
        }), null, maxMs, Timeout.Infinite);
    }

    private void EndRecordingCore()
    {
        _maxTimer?.Dispose();
        _maxTimer = null;
        if (!_state.TryEnd(out _))
        {
            _hotkey.RecordingActive = false;
            ReleaseActiveLease();
            return;
        }
        _hotkey.RecordingActive = false;

        var audio = _audio.StopCapture(StopTailMs);
        var lease = _activeRecLease;
        _activeRecLease = default;

        if (audio.Length == 0 || !lease.IsValid)
        {
            lease.Dispose();
            _ui.Hide();
            return;
        }

        Interlocked.Increment(ref _pendingJobs);
        _ui.ShowProcessing();
        try
        {
            if (!_jobs.IsAddingCompleted)
            {
                _jobs.Add(new WorkItem(audio, lease, "default"));
                return;
            }
        }
        catch (InvalidOperationException) { /* 退出阶段队列已关闭 */ }

        Interlocked.Decrement(ref _pendingJobs);
        lease.Dispose();
    }

    private void CancelRecordingCore(bool silent)
    {
        _maxTimer?.Dispose();
        _maxTimer = null;
        _state.Cancel();
        _hotkey.RecordingActive = false;
        _hotkey.ResetState();
        _audio.CancelCapture();
        ReleaseActiveLease();
        if (silent) _ui.Hide();
        else _ui.ShowMessage("已取消", isError: false, 1200);
    }

    private void ReleaseActiveLease()
    {
        var lease = _activeRecLease;
        _activeRecLease = default;
        lease.Dispose();
    }

    private void WorkerLoop()
    {
        foreach (var item in _jobs.GetConsumingEnumerable())
        {
            try
            {
                if (_disposed || _cts.IsCancellationRequested) continue;
                var ctx = _sessionCtx.GetSessionContext(item.ProcessKey);
                var result = item.RecognizerLease.Value.Recognize(item.Audio, ctx, _cts.Token);
                if (result.Status == RecognitionStatus.Ok && !string.IsNullOrWhiteSpace(result.FinalText))
                {
                    if (!_disposed)
                    {
                        _lastRuleDraft = string.IsNullOrWhiteSpace(result.RuleDraftText) ? result.FinalText : result.RuleDraftText;
                        _lastFinalText = result.FinalText;
                        _sessionCtx.Record(item.ProcessKey, result.FinalText);
                    }
                    _output.Insert(result.FinalText);
                }
            }
            catch (OperationCanceledException) { /* 停机取消 */ }
            catch (Exception ex)
            {
                Log.Error("编排识别线程异常", ex);
                _ui.ShowMessage("识别失败", isError: true, 2000);
            }
            finally
            {
                item.RecognizerLease.Dispose();
                if (Interlocked.Decrement(ref _pendingJobs) == 0 && !_state.IsRecording && !_disposed)
                    _ui.Hide();
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _maxTimer?.Dispose();
        _maxTimer = null;
        _cts.Cancel();

        // 停止接收并排空控制线程与识别线程，避免在途作业访问已释放资源
        _control.CompleteAdding();
        if (_controlThread.IsAlive && Thread.CurrentThread != _controlThread)
            _controlThread.Join(1500);
        ReleaseActiveLease();

        _jobs.CompleteAdding();
        if (_workerThread.IsAlive && Thread.CurrentThread != _workerThread)
            _workerThread.Join(2000);

        // HC-4 隐私红线：退出时彻底清零全部内存文本暂存与跨句上下文记忆
        _lastRuleDraft = null;
        _lastFinalText = null;
        _sessionCtx.Clear();

        var oldRef = Interlocked.Exchange(ref _recognizerRef, null);
        oldRef?.ReleaseOwner();

        _cts.Dispose();
        _control.Dispose();
        _jobs.Dispose();
    }
}
