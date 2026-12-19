using VoiceInput.Core;
using Xunit;

namespace VoiceInput.Core.Tests;

/// <summary>
/// Round 4 确定性编排层回归与故障注入测试（无窗口、无麦克风、无真实模型，毫秒级直进 CI）。
/// 将审计发现的全部高频并发/状态漂移/剪贴板/隐私清零隐患钉死为永久回归测试。
/// </summary>
public sealed class VoiceInputCoordinatorTests
{
    private sealed class FakeUi : IRecordingUiNotifier
    {
        public int ListeningCalls;
        public int ProcessingCalls;
        public int HideCalls;
        public List<(string Msg, bool IsError)> Messages { get; } = new();

        public void ShowListening(bool continuous) => Interlocked.Increment(ref ListeningCalls);
        public void ShowProcessing() => Interlocked.Increment(ref ProcessingCalls);
        public void ShowMessage(string message, bool isError, int durationMs)
        {
            lock (Messages) Messages.Add((message, isError));
        }
        public void Hide() => Interlocked.Increment(ref HideCalls);
    }

    private sealed class FakeHotkey : IHotkeySource
    {
        public bool RecordingActive { get; set; }
        public bool Paused { get; set; }
        public int ResetCalls;
        public void ResetState() => Interlocked.Increment(ref ResetCalls);
    }

    private sealed class FakeAudio : IAudioCaptureSource
    {
        public AudioStartStatus NextStartStatus { get; set; } = AudioStartStatus.Ok;
        public float[] NextAudio { get; set; } = new float[1600];
        public int StartCalls;
        public int StopCalls;
        public int CancelCalls;

        public AudioStartStatus StartCapture()
        {
            Interlocked.Increment(ref StartCalls);
            return NextStartStatus;
        }

        public float[] StopCapture(int tailMs)
        {
            Interlocked.Increment(ref StopCalls);
            return NextAudio;
        }

        public void CancelCapture() => Interlocked.Increment(ref CancelCalls);
    }

    private sealed class FakeOutput : ITextOutputSink
    {
        public List<string> Inserted { get; } = new();
        public List<string> Copied { get; } = new();
        public bool PendingClipboardRestore { get; private set; }
        public int RestoreCancelCount;

        public bool Insert(string text)
        {
            lock (Inserted) Inserted.Add(text);
            PendingClipboardRestore = true;
            return true;
        }

        public bool CopyTextAndCancelRestore(string text, bool excludeFromHistory = true)
        {
            CancelPendingClipboardRestore();
            lock (Copied) Copied.Add(text);
            return true;
        }

        public void CancelPendingClipboardRestore()
        {
            if (PendingClipboardRestore)
            {
                PendingClipboardRestore = false;
                Interlocked.Increment(ref RestoreCancelCount);
            }
        }
    }

    private sealed class FakeRecognizer : ICoordinatorRecognizer
    {
        private readonly Func<float[], string, CancellationToken, RecognitionResult> _fn;
        public int DisposeCalls;
        public int ActiveCalls;
        public bool UseAfterDisposeObserved;

        public FakeRecognizer(Func<float[], string, CancellationToken, RecognitionResult> fn) => _fn = fn;

        public RecognitionResult Recognize(float[] audio, string context, CancellationToken ct)
        {
            if (Volatile.Read(ref DisposeCalls) > 0) UseAfterDisposeObserved = true;
            Interlocked.Increment(ref ActiveCalls);
            try
            {
                var res = _fn(audio, context, ct);
                if (Volatile.Read(ref DisposeCalls) > 0) UseAfterDisposeObserved = true;
                return res;
            }
            finally
            {
                Interlocked.Decrement(ref ActiveCalls);
            }
        }

        public void Dispose() => Interlocked.Increment(ref DisposeCalls);
    }

    [Fact] // 场景 1：模型未加载时按免按键 → 自动回滚状态与热键 → 加载后再按一次立即开录（不吞键）
    public void ModelNotLoaded_ToggleRollback_NextPressStartsImmediately()
    {
        var audio = new FakeAudio();
        var hotkey = new FakeHotkey();
        var output = new FakeOutput();
        var ui = new FakeUi();
        using var coord = new VoiceInputCoordinator(audio, hotkey, output, ui);

        coord.HandleHotkey(CoordinatorHotkeyAction.ContinuousStart);
        Assert.True(coord.WaitForControlIdle());
        Assert.Equal(RecordingPhase.Idle, coord.Phase);
        Assert.False(hotkey.RecordingActive);
        Assert.True(hotkey.ResetCalls >= 1);
        Assert.Equal(0, audio.StartCalls);

        // 加载完成后再按一次免按键，应立即进入连续录音
        coord.SetRecognizer(new FakeRecognizer((_, _, _) => new RecognitionResult
        {
            Status = RecognitionStatus.Ok,
            RuleDraftText = "原始草稿",
            FinalText = "最终文本。",
        }));
        coord.HandleHotkey(CoordinatorHotkeyAction.ContinuousStart);
        Assert.True(coord.WaitForControlIdle());
        Assert.Equal(RecordingPhase.ContinuousRecording, coord.Phase);
        Assert.True(hotkey.RecordingActive);
        Assert.Equal(1, audio.StartCalls);

        coord.HandleHotkey(CoordinatorHotkeyAction.ContinuousStop);
        Assert.True(coord.WaitForAllIdle());
        Assert.Equal(1, output.Inserted.Count);
        Assert.Equal("最终文本。", output.Inserted[0]);
    }

    [Fact] // 场景 2：麦克风被隐私拒绝 / 无设备 → 弹出错误提示且状态机与热键归位 Idle
    public void MicPrivacyDenied_AndNoDevice_RollsBackStateAndNotifiesError()
    {
        var audio = new FakeAudio { NextStartStatus = AudioStartStatus.PrivacyDenied };
        var hotkey = new FakeHotkey();
        var output = new FakeOutput();
        var ui = new FakeUi();
        using var coord = new VoiceInputCoordinator(audio, hotkey, output, ui);
        coord.SetRecognizer(new FakeRecognizer((_, _, _) => new RecognitionResult { Status = RecognitionStatus.Ok, FinalText = "x" }));

        coord.HandleHotkey(CoordinatorHotkeyAction.ContinuousStart);
        Assert.True(coord.WaitForControlIdle());
        Assert.Equal(RecordingPhase.Idle, coord.Phase);
        Assert.False(hotkey.RecordingActive);
        Assert.Equal(1, hotkey.ResetCalls);
        Assert.True(ui.Messages.Any(m => m.IsError && m.Msg.Contains("权限")));

        audio.NextStartStatus = AudioStartStatus.NoDevice;
        coord.HandleHotkey(CoordinatorHotkeyAction.PressStart);
        Assert.True(coord.WaitForControlIdle());
        Assert.Equal(RecordingPhase.Idle, coord.Phase);
        Assert.True(ui.Messages.Any(m => m.IsError && m.Msg.Contains("麦克风")));
    }

    [Fact] // 场景 3：识别在途触发热重载 → RefCounted 零 UAF 且旧模型仅在任务完成后精确释放 1 次
    public void HotReloadDuringInFlightRecognition_ZeroUafAndExactSingleOldModelDispose()
    {
        var audio = new FakeAudio();
        var hotkey = new FakeHotkey();
        var output = new FakeOutput();
        var ui = new FakeUi();
        using var coord = new VoiceInputCoordinator(audio, hotkey, output, ui);

        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);

        var oldModel = new FakeRecognizer((_, _, _) =>
        {
            entered.Set();
            release.Wait(3000);
            return new RecognitionResult { Status = RecognitionStatus.Ok, FinalText = "旧模型完成。" };
        });
        var newModel = new FakeRecognizer((_, _, _) =>
            new RecognitionResult { Status = RecognitionStatus.Ok, FinalText = "新模型完成。" });

        coord.SetRecognizer(oldModel);
        coord.HandleHotkey(CoordinatorHotkeyAction.PressStart);
        coord.HandleHotkey(CoordinatorHotkeyAction.HoldReleased);
        Assert.True(entered.Wait(3000), "旧模型识别未进入执行");

        // 在后台触发热重载（短超时），验证旧模型在途期间绝不被提前释放
        var reloadTask = Task.Run(() => coord.SetRecognizer(newModel, drainTimeoutMs: 50));
        Thread.Sleep(120);
        Assert.Equal(0, Volatile.Read(ref oldModel.DisposeCalls));
        Assert.False(oldModel.UseAfterDisposeObserved);

        // 放行在途识别：完成后旧模型必须精确释放 1 次，且无 UAF
        release.Set();
        Assert.True(reloadTask.Wait(3000));
        Assert.True(coord.WaitForAllIdle());
        Assert.Equal(1, Volatile.Read(ref oldModel.DisposeCalls));
        Assert.False(oldModel.UseAfterDisposeObserved);
        Assert.Contains("旧模型完成。", output.Inserted);

        // 下一次录音使用新模型
        coord.HandleHotkey(CoordinatorHotkeyAction.PressStart);
        coord.HandleHotkey(CoordinatorHotkeyAction.HoldReleased);
        Assert.True(coord.WaitForAllIdle());
        Assert.Contains("新模型完成。", output.Inserted);
        Assert.Equal(0, Volatile.Read(ref newModel.DisposeCalls));
    }

    [Fact] // 场景 4：快速连续 3 次启停 + 中途取消 → 状态机有序、无死锁、不丢正常段落
    public void RapidStartStopBurstsAndMidCancel_OrderedExecutionNoDeadlock()
    {
        var audio = new FakeAudio();
        var hotkey = new FakeHotkey();
        var output = new FakeOutput();
        var ui = new FakeUi();
        using var coord = new VoiceInputCoordinator(audio, hotkey, output, ui);

        int seq = 0;
        coord.SetRecognizer(new FakeRecognizer((_, _, _) =>
        {
            int n = Interlocked.Increment(ref seq);
            Thread.Sleep(15);
            return new RecognitionResult { Status = RecognitionStatus.Ok, FinalText = $"第{n}句" };
        }));

        // 第 1 次正常
        coord.HandleHotkey(CoordinatorHotkeyAction.PressStart);
        coord.HandleHotkey(CoordinatorHotkeyAction.HoldReleased);
        // 第 2 次中途取消
        coord.HandleHotkey(CoordinatorHotkeyAction.ContinuousStart);
        coord.HandleHotkey(CoordinatorHotkeyAction.Cancel);
        // 第 3 次正常
        coord.HandleHotkey(CoordinatorHotkeyAction.ContinuousStart);
        coord.HandleHotkey(CoordinatorHotkeyAction.ContinuousStop);

        Assert.True(coord.WaitForAllIdle(5000));
        Assert.Equal(RecordingPhase.Idle, coord.Phase);
        Assert.False(hotkey.RecordingActive);
        Assert.Equal(2, output.Inserted.Count);
        Assert.Equal("第1句", output.Inserted[0]);
        Assert.Equal("第2句", output.Inserted[1]);
        Assert.Equal(1, audio.CancelCalls);
    }

    [Fact] // 场景 5（HC-4 隐私红线）：退出 Dispose() 期间有序停机且内存暂存与上下文 100% 清零
    public void DisposeWhileJobInFlight_OrderedShutdownAndPrivacyBuffersZeroed_HC4()
    {
        var audio = new FakeAudio();
        var hotkey = new FakeHotkey();
        var output = new FakeOutput();
        var ui = new FakeUi();
        var coord = new VoiceInputCoordinator(audio, hotkey, output, ui);

        var rec = new FakeRecognizer((_, _, _) => new RecognitionResult
        {
            Status = RecognitionStatus.Ok,
            RuleDraftText = "敏感口述未润色原稿",
            FinalText = "敏感口述正式文本。",
        });
        coord.SetRecognizer(rec);
        coord.HandleHotkey(CoordinatorHotkeyAction.PressStart);
        coord.HandleHotkey(CoordinatorHotkeyAction.HoldReleased);
        Assert.True(coord.WaitForAllIdle());
        Assert.Equal("敏感口述未润色原稿", coord.LastRuleDraft);
        Assert.Equal("敏感口述正式文本。", coord.LastFinalText);
        Assert.True(coord.HasSessionContext);

        coord.Dispose();
        Assert.Null(coord.LastRuleDraft);
        Assert.Null(coord.LastFinalText);
        Assert.False(coord.HasSessionContext);
        Assert.Equal(1, Volatile.Read(ref rec.DisposeCalls));
    }

    [Fact] // 场景 6：暂停模式 Paused=true 自动取消在途录音并屏蔽新快捷键
    public void PausedMode_CancelsActiveRecordingAndBlocksSubsequentHotkeys()
    {
        var audio = new FakeAudio();
        var hotkey = new FakeHotkey();
        var output = new FakeOutput();
        var ui = new FakeUi();
        using var coord = new VoiceInputCoordinator(audio, hotkey, output, ui);
        coord.SetRecognizer(new FakeRecognizer((_, _, _) => new RecognitionResult { Status = RecognitionStatus.Ok, FinalText = "不应输出" }));

        coord.HandleHotkey(CoordinatorHotkeyAction.ContinuousStart);
        Assert.True(coord.WaitForControlIdle());
        Assert.Equal(RecordingPhase.ContinuousRecording, coord.Phase);

        coord.Paused = true;
        Assert.True(coord.WaitForControlIdle());
        Assert.True(hotkey.Paused);
        Assert.Equal(RecordingPhase.Idle, coord.Phase);
        Assert.Equal(1, audio.CancelCalls);

        // 暂停期间再次按快捷键应完全被忽略
        coord.HandleHotkey(CoordinatorHotkeyAction.PressStart);
        coord.HandleHotkey(CoordinatorHotkeyAction.ContinuousStart);
        Assert.True(coord.WaitForControlIdle());
        Assert.Equal(RecordingPhase.Idle, coord.Phase);
        Assert.Equal(1, audio.StartCalls);
    }

    [Fact] // 场景 7：主动复制未润色原稿与代词替换时，必须取消挂起的剪贴板恢复任务防覆写
    public void CopyLastRuleDraft_AndPronounReplace_CancelPendingClipboardRestore()
    {
        var audio = new FakeAudio();
        var hotkey = new FakeHotkey();
        var output = new FakeOutput();
        var ui = new FakeUi();
        using var coord = new VoiceInputCoordinator(audio, hotkey, output, ui);
        coord.SetRecognizer(new FakeRecognizer((_, _, _) => new RecognitionResult
        {
            Status = RecognitionStatus.Ok,
            RuleDraftText = "嗯他下午去会议室",
            FinalText = "他下午去会议室。",
        }));

        coord.HandleHotkey(CoordinatorHotkeyAction.PressStart);
        coord.HandleHotkey(CoordinatorHotkeyAction.HoldReleased);
        Assert.True(coord.WaitForAllIdle());
        Assert.True(output.PendingClipboardRestore);

        // 主动复制未润色原稿必须取消挂起的剪贴板恢复
        Assert.True(coord.CopyLastRuleDraft());
        Assert.False(output.PendingClipboardRestore);
        Assert.Equal(1, output.RestoreCancelCount);
        Assert.Equal("嗯他下午去会议室", output.Copied[0]);

        // 代词替换也必须走 CopyTextAndCancelRestore 并更新 LastFinalText
        Assert.True(coord.CopyLastWithPronoun('她'));
        Assert.Equal("她下午去会议室。", coord.LastFinalText);
        Assert.Equal("她下午去会议室。", output.Copied[1]);
    }

    [Fact] // 场景 8：录音超时自动结束并同步重置热键状态
    public void RecordingTimeout_AutoStopsAndResetsHotkeyState()
    {
        var audio = new FakeAudio();
        var hotkey = new FakeHotkey();
        var output = new FakeOutput();
        var ui = new FakeUi();
        using var coord = new VoiceInputCoordinator(audio, hotkey, output, ui)
        {
            MaxHoldMs = 80,
            MaxContinuousMs = 80,
        };
        coord.SetRecognizer(new FakeRecognizer((_, _, _) => new RecognitionResult { Status = RecognitionStatus.Ok, FinalText = "超时自动收口。" }));

        coord.HandleHotkey(CoordinatorHotkeyAction.ContinuousStart);
        Assert.True(coord.WaitForControlIdle());
        Assert.Equal(RecordingPhase.ContinuousRecording, coord.Phase);

        // 等待 80ms 超时触发自动结束
        Thread.Sleep(220);
        Assert.True(coord.WaitForAllIdle(3000));
        Assert.Equal(RecordingPhase.Idle, coord.Phase);
        Assert.False(hotkey.RecordingActive);
        Assert.True(hotkey.ResetCalls >= 1);
        Assert.Contains("超时自动收口。", output.Inserted);
    }

    [Fact] // 场景 9：轻按误触（TapReleased）静默取消且不触发任何上屏
    public void TapReleased_CancelsHoldRecordingSilentlyWithoutOutput()
    {
        var audio = new FakeAudio();
        var hotkey = new FakeHotkey();
        var output = new FakeOutput();
        var ui = new FakeUi();
        using var coord = new VoiceInputCoordinator(audio, hotkey, output, ui);
        coord.SetRecognizer(new FakeRecognizer((_, _, _) => new RecognitionResult { Status = RecognitionStatus.Ok, FinalText = "不应上屏" }));

        coord.HandleHotkey(CoordinatorHotkeyAction.PressStart);
        coord.HandleHotkey(CoordinatorHotkeyAction.TapReleased);
        Assert.True(coord.WaitForAllIdle());
        Assert.Equal(RecordingPhase.Idle, coord.Phase);
        Assert.Equal(1, audio.CancelCalls);
        Assert.Empty(output.Inserted);
        Assert.Empty(ui.Messages);
    }
}
