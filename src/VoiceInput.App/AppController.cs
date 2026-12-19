using System.Collections.Concurrent;
using System.Diagnostics;
using System.Windows;
using VoiceInput.Core;
using VoiceInput.Platform;
using VoiceInput.Text;

namespace VoiceInput.App;

/// <summary>
/// 程序主控：快捷键 → 录音 → 识别队列 → 上屏 → 浮窗。
/// 线程模型：
/// <list type="bullet">
/// <item>快捷键轮询线程只负责发事件；</item>
/// <item>“控制线程”串行处理录音的开始/结束（避免阻塞轮询，也避免状态竞争）；</item>
/// <item>“识别线程”按顺序处理识别任务并上屏（FR-13 不阻塞界面；识别中又按下快捷键时两段按顺序上屏）；</item>
/// <item>界面更新都通过 Dispatcher 投递到 UI 线程。</item>
/// </list>
/// </summary>
public sealed partial class AppController : IDisposable
{
    public const int MaxHoldSeconds = 60;          // 单次按住最长 60 秒
    public const int MaxContinuousSeconds = 300;   // 连续模式最长 5 分钟

    private sealed record Job(
        float[] Audio,
        long ReleasedTicks,
        bool Continuous,
        IncrementalSession? Session,
        Task<string>? Context,
        StreamingLiveSession? StreamingLive = null,
        IDisposable? StreamingSink = null,
        LiveAudioFrontEndSession? LiveFrontEnd = null,
        RefCounted<RecognitionPipeline>.Lease PipelineLease = default,
        RefCounted<ITextPolisher>.Lease PolisherLease = default,
        RefCounted<StreamingPreview>.Lease PreviewLease = default);

    private readonly Application _app;
    private readonly AppPaths _paths;
    private readonly bool _autostart;
    private readonly ConfigService _config;
    private readonly LearnedLexiconService _learned;
    private readonly LexiconService _lexicon;
    private readonly SpeakerGuard _speakerGuard;
    private readonly HistoryStore _history;
    private readonly HotkeyPoller _hotkey;
    private readonly MicrophoneCapture _mic = new();
    private readonly TextInserter _inserter = new();
    private readonly SessionContextMemory _sessionCtx = new();
    private readonly LiveAudioFrontEndHost _liveFrontEndHost = new();
    private FloatWindow? _float;
    private TrayIcon? _tray;

    private readonly BlockingCollection<Action> _control = new();
    private readonly BlockingCollection<Job> _jobs = new();
    private readonly BlockingCollection<float[]?> _previewQueue = new();
    private readonly Thread _controlThread, _workerThread, _previewThread;
    private readonly CancellationTokenSource _cts = new();

    private volatile RefCounted<RecognitionPipeline>? _pipelineRef;
    private volatile RefCounted<StreamingPreview>? _previewRef;
    private volatile RefCounted<ITextPolisher>? _polisherRef;
    private RecognitionPipeline? _pipeline => _pipelineRef?.Value;
    private StreamingPreview? _preview => _previewRef?.Value;
    private ITextPolisher? _polisher => _polisherRef?.Value;
    private volatile SpeechDenoiser? _denoiser;
    private volatile string? _lastRuleDraft; // FR-51：仅内存保留最近一次未润色原稿，不写盘，退出清零
    private volatile string? _lastFinalText; // v1.7.0 G-04：仅内存保留最近一次上屏结果供就地改错与 ta 替换，不写盘，退出清零
    private volatile string _loadedLanguage = "zh";
    private volatile string _loadedGpuMode = "auto";
    private volatile bool _loading;
    private volatile string? _loadError;
    private readonly object _loadGate = new();
    private int _loadGeneration;

    // 录音状态（线程安全单源状态机，消除跨 4 线程无屏障读写与状态漂移）
    private readonly RecordingStateMachine _state = new();
    private Timer? _maxTimer;
    private int _pendingJobs;
    private volatile LiveAudioFrontEndSession? _liveFrontEnd; // v2.3.0 录音期全时在线 GTCRN + 流式 VAD + 动态尾静音
    private IncrementalSession? _incremental;   // 边说边识别 + 停顿投机预识别（本次录音）
    private volatile StreamingLiveSession? _streamingLive; // v2.1.0 免按模式流式实时上屏会话
    private IDisposable? _streamingSink;
    private RefCounted<RecognitionPipeline>.Lease _activePipelineLease;
    private RefCounted<ITextPolisher>.Lease _activePolisherLease;
    private RefCounted<StreamingPreview>.Lease _activePreviewLease;
    private Task<string>? _contextTask;         // 光标前文字（本次录音，后台读取）

    public double? LastLatencyMs { get; private set; }
    public RecognitionResult? LastResult { get; private set; }
    public string? CurrentModelId => _pipeline?.Recognizer.Model.Id;
    public string? CurrentModelName => _pipeline?.Recognizer switch
    {
        DirectSenseVoiceRecognizer d => $"{d.Model.DisplayName}（Direct ONNX CTC · Top-3 声学救援）",
        { } r => r.Model.DisplayName,
        _ => null,
    };
    public int CurrentThreads => _pipeline?.Recognizer.NumThreads ?? 0;
    public int CurrentPolishThreads => _polisher?.NumThreads ?? 0;
    public string? PreviewModelName => _preview?.Model.DisplayName;
    public string? PolishModelId => _polisher?.Model.Id;
    public string? PolishModelName => _polisher?.Model.DisplayName;
    public string? PolishComputeBackend => _polisher?.ComputeBackend;
    public bool PolishUsingGpu => _polisher?.UsingGpu ?? false;
    public bool PolishLookupActive => _polisher != null && _config.Effective.PolishLookupDecoding;
    public bool HasLastRuleDraft => !string.IsNullOrEmpty(_lastRuleDraft);
    public string? LastFinalText => _lastFinalText;
    public bool HasLastFinalPronoun => PronounReplacer.ContainsReplaceable(_lastFinalText);
    public ConfigService Config => _config;
    public LearnedLexiconService Learned => _learned;
    public LexiconService Lexicon => _lexicon;
    public SpeakerGuard SpeakerGuard => _speakerGuard;
    public SpeechDenoiser? Denoiser => _denoiser;
    public VadSegmenter? CurrentVad => _pipeline?.Vad;
    public string CaptureBackend => _mic.CaptureBackend;
    public HistoryStore History => _history;
    public HotkeyPoller Hotkey => _hotkey;
    public MicHealthSnapshot GetMicHealth() => _mic.GetHealthSnapshot();
    public AppPaths Paths => _paths;
    public bool IsLoading => _loading;

    public AppController(Application app, AppPaths paths, bool autostart)
    {
        _app = app;
        _paths = paths;
        _autostart = autostart;
        _config = new ConfigService(paths);
        _config.Load();
        _learned = new LearnedLexiconService(paths.LearnedLexiconFile);
        _speakerGuard = new SpeakerGuard(ModelCatalog.SpeakerModelPath(paths.ModelsDir), paths.SpeakerProfileFile);
        _lexicon = new LexiconService(
            paths,
            () => _config.Policy,
            builtinEnabled: () => _config.Effective.BuiltinLexiconEnabled,
            learnedHotwords: () => _learned.ActiveSafeHotwords);
        _history = new HistoryStore(paths.HistoryFile);
        var eff = _config.Effective;
        _hotkey = new HotkeyPoller(eff.Hotkey, eff.ToggleHotkey, eff.DoubleTapForToggle, eff.RawDraftHotkey);
        _controlThread = new Thread(() => Loop(_control)) { IsBackground = true, Name = "Control" };
        _workerThread = new Thread(WorkerLoop) { IsBackground = true, Name = "Recognition" };
        _previewThread = new Thread(PreviewLoop) { IsBackground = true, Name = "Preview" };
    }

    public void Start()
    {
        _float = new FloatWindow();
        _float.Prepare();
        _float.StopRequested += () => TryControl(() =>
        {
            if (_state.IsContinuous)
            {
                EndRecording();
                _hotkey.ResetState();
            }
        });
        _float.CancelRequested += () => TryControl(() =>
        {
            if (_state.IsRecording)
            {
                CancelRecording(silent: false);
                _hotkey.ResetState();
            }
        });
        _tray = new TrayIcon(this);
        _tray.SetState(TrayState.Loading);

        var cfg = _config.Effective;
        _history.SetEnabled(cfg.HistoryEnabled);
        _learned.SetEnabled(cfg.LocalLearningEnabled);
        _speakerGuard.SetEnabled(cfg.SpeakerLockEnabled);
        _mic.Configure(cfg.Microphone, cfg.KeepMicOpen);
        _mic.Data += OnMicData;
        _mic.DeviceError += _ => Ui(() => { if (_state.IsRecording) _float?.ShowMessage(Strings.MicDisconnected, true); });
        StartupRegistration.Apply(cfg.StartWithWindows, Program.ExePath);

        _lexicon.Changed += _ => RebuildPostProcessor();
        _learned.Changed += () => { _lexicon.Reload(); UpdatePipelineCandidates(); };
        try { _lexicon.Start(); } catch (Exception e) { Log.Error("词库服务启动失败", e); }
        _config.Changed += OnConfigChanged;

        _controlThread.Start();
        _workerThread.Start();
        _previewThread.Start();
        _hotkey.Event += e => TryControl(() => OnHotkey(e));
        _hotkey.Start();

        // FR-08 启动时检查麦克风
        var mic = MicrophoneCapture.Check();
        if (mic != MicStatus.Ok) Log.Warn($"启动时麦克风检查: {mic}");

        // FR-32 首次启动向导（含性能自检）；否则直接后台加载模型（FR-11）
        if (!cfg.WizardCompleted)
        {
            Ui(() =>
            {
                var w = new WizardWindow(this);
                w.Closed += (_, _) => { if (_pipeline == null && !_loading) ReloadModels(); };
                w.Show();
                w.Activate();
            });
        }
        else ReloadModels();
    }

    // ================= 托盘与窗口 =================

    public bool Paused => _hotkey.Paused;

    public void SetPaused(bool paused)
    {
        _hotkey.Paused = paused;
        if (paused)
        {
            _sessionCtx.Clear();
            TryControl(() => { if (_state.IsRecording) CancelRecording(silent: true); });
        }
        Log.Info(paused ? "已暂停" : "已恢复");
        _tray?.SetState(paused ? TrayState.Paused : _pipeline != null ? TrayState.Normal : _loading ? TrayState.Loading : TrayState.Error);
    }

    private SettingsWindow? _settings;
    private HistoryWindow? _historyWin;
    private QuickCorrectWindow? _quickCorrectWin;

    public void ShowSettings(int initialTab = 0)
    {
        if (_settings != null && _settings.IsLoaded)
        {
            if (_settings.WindowState == WindowState.Minimized) _settings.WindowState = WindowState.Normal;
            _settings.SelectTab(initialTab);
            _settings.Activate();
            return;
        }
        var w = new SettingsWindow(this, initialTab);
        _settings = w;
        w.Show();
        w.Activate();
    }

    public void ShowHotwords() => ShowSettings(initialTab: 1);
    public void ShowHistory() => ShowSingle(ref _historyWin, () => new HistoryWindow(this));
    public void ShowQuickCorrect() => ShowSingle(ref _quickCorrectWin, () => new QuickCorrectWindow(this));
    public void ShowAbout() => ShowSettings(initialTab: 3);

    private static void ShowSingle<T>(ref T? field, Func<T> create) where T : Window
    {
        if (field != null && field.IsLoaded)
        {
            if (field.WindowState == WindowState.Minimized) field.WindowState = WindowState.Normal;
            field.Activate();
            return;
        }
        var w = create();
        field = w;
        w.Show();
        w.Activate();
    }

    /// <summary>FR-51 / v1.7.0 G-02 一键复制最近一次纯规则未润色原稿到剪贴板（不写盘、不进 Win+V 剪贴板历史）。</summary>
    public bool CopyLastRuleDraft()
    {
        var draft = _lastRuleDraft;
        if (string.IsNullOrEmpty(draft))
        {
            Ui(() => _float?.ShowMessage(Strings.RawDraftEmpty, false, 1500));
            return false;
        }
        bool ok = _inserter.CopyTextAndCancelRestore(draft, excludeFromHistory: true);
        Log.Info(ok ? "已复制最近一次未润色原稿" : "复制最近一次未润色原稿失败");
        Ui(() => _float?.ShowMessage(ok ? Strings.RawDraftCopied : Strings.RecognitionFailed, !ok, 1800));
        return ok;
    }

    /// <summary>v1.7.0 G-04 将最近一句内存上屏文本中的第三人称代词批量替换为“他/她/它”并复制到剪贴板。</summary>
    public bool CopyLastWithPronoun(char targetPronoun)
    {
        var src = _lastFinalText;
        if (string.IsNullOrEmpty(src)) return false;
        var (replaced, count, _) = PronounReplacer.ReplaceWithCount(src, targetPronoun);
        if (count == 0) return false;
        _lastFinalText = replaced;
        bool ok = _inserter.CopyTextAndCancelRestore(replaced, excludeFromHistory: true);
        Log.Info($"已批量替换最近一句第三人称代词 count={count}");
        Ui(() => _float?.ShowMessage(ok ? $"已全部改为“{targetPronoun}”并复制（共 {count} 处），按 Ctrl+V 粘贴" : Strings.RecognitionFailed, !ok, 2000));
        return ok;
    }

    /// <summary>供快速纠错弹窗调用：写入剪贴板（不进 Win+V 历史）并同步刷新内存中的最近一句。</summary>
    public bool CopyCorrectedText(string corrected)
    {
        if (string.IsNullOrEmpty(corrected)) return false;
        _lastFinalText = corrected;
        return _inserter.CopyTextAndCancelRestore(corrected, excludeFromHistory: true);
    }

    /// <summary>统一剪贴板写入入口：取消挂起的异步剪贴板恢复任务后再写入，防止覆盖用户主动复制的文本。</summary>
    public bool CopyTextToClipboard(string text, bool excludeFromHistory = true) =>
        !string.IsNullOrEmpty(text) && _inserter.CopyTextAndCancelRestore(text, excludeFromHistory);

    public void Exit()
    {
        Log.Info("用户退出");
        _app.Shutdown();
    }

    public void Ui(Action a)
    {
        try { _app.Dispatcher.BeginInvoke(a); }
        catch (Exception ex) { Log.Debug($"Dispatcher 投递忽略: {ex.GetType().Name}"); }
    }

    public void Dispose()
    {
        try
        {
            _lastRuleDraft = null; // FR-51：退出清零
            _lastFinalText = null; // v1.7.0 G-04：退出清零
            _sessionCtx.Clear();   // v2.0.0：纯内存跨句记忆退出清零
            // 1. 停止新输入事件并取消在途会话
            _hotkey.Dispose();
            _cts.Cancel();
            _maxTimer?.Dispose();
            _maxTimer = null;
            _liveFrontEnd?.Cancel();
            _incremental?.Cancel();
            _streamingLive?.Cancel();
            // 2. 关闭队列并等待控制/识别/预览线程有序退出，避免仍在 C++ 推理时释放句柄
            _control.CompleteAdding();
            _jobs.CompleteAdding();
            _previewQueue.CompleteAdding();
            JoinQuietly(_controlThread, 1500);
            JoinQuietly(_workerThread, 2500);
            JoinQuietly(_previewThread, 1000);
            // 3. 清理在途会话并归还活动租约
            _liveFrontEnd?.Dispose();
            _incremental?.Dispose();
            _streamingLive?.Dispose();
            _streamingSink?.Dispose();
            ReleaseActiveSessionLeases();
            // 4. 释放控制器持有的模型引用（若有极端超时未退线程，由引用计数兜底延迟释放）
            var prevRef = _previewRef; _previewRef = null; prevRef?.ReleaseOwner();
            var polRef = _polisherRef; _polisherRef = null; polRef?.ReleaseOwner();
            var pipeRef = _pipelineRef; _pipelineRef = null; pipeRef?.ReleaseOwner();
            // 5. 释放外围设备与服务
            _mic.Dispose();
            _lexicon.Dispose();
            _tray?.Dispose();
            _inserter.Dispose();
            _liveFrontEndHost.Dispose();
            _denoiser?.Dispose();
            _speakerGuard.Dispose();
        }
        catch (Exception e) { Log.Error("退出清理异常", e); }
    }

    private static void JoinQuietly(Thread t, int timeoutMs)
    {
        try
        {
            if (t.IsAlive && Thread.CurrentThread != t)
                t.Join(timeoutMs);
        }
        catch (Exception ex) { Log.Debug($"等待线程 {t.Name} 退出异常: {ex.GetType().Name}"); }
    }
}
