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
public sealed class AppController : IDisposable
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

    // ================= 模型加载（FR-11、FR-14、FR-37） =================

    public ModelInfo? ResolveModel(AppConfig cfg)
    {
        var dir = _paths.ModelsDir;
        var installed = ModelCatalog.Installed(dir, ModelCatalog.ProductOffline).ToList();
        if (cfg.Model != "auto")
        {
            var m = ModelCatalog.Find(cfg.Model);
            if (m != null && m.IsInstalled(dir)) return m;
            Log.Warn($"配置的模型 {cfg.Model} 未安装，改为自动选择");
        }
        if (cfg.AutoModel != null)
        {
            var m = ModelCatalog.Find(cfg.AutoModel);
            if (m != null && m.IsInstalled(dir)) return m;
        }
        foreach (var id in cfg.ModelPriority)
        {
            var m = installed.FirstOrDefault(x => x.Id == id);
            if (m != null) return m;
        }
        return installed.FirstOrDefault();
    }

    private ModelInfo? ResolvePreview(AppConfig cfg)
    {
        var dir = _paths.ModelsDir;
        if (cfg.PreviewEnabled == "off") return null;

        // v2.1.1 按需加载流式模型：默认 streamingInputMode="off" 或 "segment" 时不常驻流式小模型，
        // 节省约 230MB 常驻内存并消除 CPU 抢占；仅当用户主动开启“双轨极速流式”或显式开启预览时才按需加载。
        if (cfg.EffectiveStreamingInputMode == StreamingInputMode.Dual)
        {
            bool testedAndRejected = cfg.AutoPreview == false && cfg.PreviewTestResults is { Count: > 0 };
            if (!testedAndRejected)
            {
                if (cfg.AutoPreviewModel != null)
                {
                    var am = ModelCatalog.Find(cfg.AutoPreviewModel);
                    if (am != null && am.IsInstalled(dir)) return am;
                }
                return ModelCatalog.Installed(dir, ModelCatalog.Preview).FirstOrDefault();
            }
            return null;
        }

        if (cfg.PreviewEnabled == "on")
            return ModelCatalog.Installed(dir, ModelCatalog.Preview).FirstOrDefault();

        return null;
    }

    public PolishModelInfo? ResolvePolish(AppConfig cfg)
    {
        var dir = _paths.ModelsDir;
        if (cfg.PolishEnabled == "off") return null;
        if (cfg.PolishEnabled == "auto")
        {
            if (cfg.AutoPolish == false) return null;
            if (cfg.PolishModel != "auto")
            {
                var explicitModel = PolishModelCatalog.Resolve(dir, cfg.PolishModel);
                if (explicitModel != null) return explicitModel;
            }
            if (cfg.AutoPolishModel != null)
            {
                var autoModel = PolishModelCatalog.Resolve(dir, cfg.AutoPolishModel);
                if (autoModel != null) return autoModel;
            }
            // 未跑过向导自检或从旧版升级时，尝试加载首选默认模型（Qwen2.5-0.5B），并在加载后按 FR-50 复核内存
            return PolishModelCatalog.Resolve(dir, "auto");
        }
        // polishEnabled == "on"
        return PolishModelCatalog.Resolve(dir, cfg.PolishModel) ?? PolishModelCatalog.Resolve(dir, "auto");
    }

    private static PipelinePolishConfig BuildPolishConfig(AppConfig cfg, bool hasPolisher) => new()
    {
        Enabled = hasPolisher && cfg.PolishEnabled != "off",
        ShortTextThreshold = cfg.PolishShortTextThreshold,
        TimeoutMs = cfg.PolishTimeoutMs,
        LookupDecoding = cfg.PolishLookupDecoding,
        DynamicCandidateInjection = cfg.DynamicCandidateInjection,
    };

    /// <summary>后台（重新）加载模型；加载完成后常驻内存。</summary>
    public void ReloadModels()
    {
        int gen = Interlocked.Increment(ref _loadGeneration);
        _loading = true;
        _loadError = null;
        Ui(() => _tray?.SetState(TrayState.Loading));
        Task.Run(() =>
        {
            lock (_loadGate)
            {
                if (gen != _loadGeneration) return;
                var cfg = _config.Effective;
                var sw = Stopwatch.StartNew();
                try
                {
                    var model = ResolveModel(cfg);
                    if (model == null || !File.Exists(ModelCatalog.VadPath(_paths.ModelsDir)))
                    {
                        _loadError = Strings.ModelMissing;
                        Log.Error($"没有可用的识别模型或 VAD 模型，模型目录: {_paths.ModelsDir}");
                        return;
                    }
                    int threads = cfg.EffectiveThreads;
                    int polishThreads = cfg.EffectivePolishThreads;
                    var polishTarget = ResolvePolish(cfg);
                    var oldPipelineRef = _pipelineRef;
                    var oldPreviewRef = _previewRef;
                    var oldPolisherRef = _polisherRef;

                    // 换模型/线程/识别语言时先排空在途租约再释放宿主引用，绝不 Use-After-Free
                    if (oldPipelineRef != null && (oldPipelineRef.Value.Recognizer.Model.Id != model.Id || oldPipelineRef.Value.Recognizer.NumThreads != threads ||
                        !string.Equals(_loadedLanguage, cfg.RecognitionLanguage, StringComparison.OrdinalIgnoreCase)))
                    {
                        _pipelineRef = null;
                        oldPipelineRef.WaitForZeroActiveLeases(2000);
                        oldPipelineRef.ReleaseOwner();
                        oldPipelineRef = null;
                    }
                    if (oldPolisherRef != null && (polishTarget == null || oldPolisherRef.Value.Model.Id != polishTarget.Id || oldPolisherRef.Value.NumThreads != polishThreads ||
                        !string.Equals(_loadedGpuMode, cfg.GpuAcceleration, StringComparison.OrdinalIgnoreCase)))
                    {
                        oldPipelineRef?.Value.UpdatePolisher(null, new PipelinePolishConfig { Enabled = false });
                        _polisherRef = null;
                        oldPolisherRef.WaitForZeroActiveLeases(2000);
                        oldPolisherRef.ReleaseOwner();
                        oldPolisherRef = null;
                    }
                    if (oldPreviewRef != null)
                    {
                        _previewRef = null;
                        oldPreviewRef.WaitForZeroActiveLeases(1000);
                        oldPreviewRef.ReleaseOwner();
                    }
                    GC.Collect();

                    RefCounted<RecognitionPipeline> pipelineRef;
                    if (oldPipelineRef != null) pipelineRef = oldPipelineRef;
                    else
                    {
                        var recognizer = RecognizerFactory.Create(model, _paths.ModelsDir, threads, cfg.RecognitionLanguage);
                        var vad = new VadSegmenter(ModelCatalog.VadPath(_paths.ModelsDir));
                        var newPipe = new RecognitionPipeline(recognizer, vad, BuildPostProcessor())
                        {
                            AudioPreprocessEnabled = cfg.AudioPreprocessEnabled,
                        };
                        pipelineRef = new RefCounted<RecognitionPipeline>(newPipe, p =>
                        {
                            p.UpdatePolisher(null, new PipelinePolishConfig { Enabled = false });
                            p.Recognizer.Dispose();
                            p.Vad.Dispose();
                        });
                        _loadedLanguage = cfg.RecognitionLanguage;
                        // 预热：首次推理有额外初始化开销，放在后台做掉
                        var warm = SelfTestAudio();
                        if (warm != null) recognizer.Recognize(warm[..Math.Min(warm.Length, 16000 * 2)], Array.Empty<string>());
                    }
                    var pipeline = pipelineRef.Value;
                    if (gen != _loadGeneration)
                    {
                        if (oldPipelineRef == null) pipelineRef.ReleaseOwner();
                        return;
                    }
                    // v2.2.0 / v2.3.0 轻量 GTCRN 神经语音降噪器（~524 KB，仅加载一次，录音期全时在线降噪）
                    _denoiser ??= SpeechDenoiser.TryCreate(_paths.ModelsDir, numThreads: 1);
                    pipeline.AudioPreprocessEnabled = cfg.AudioPreprocessEnabled;
                    pipeline.NoiseSuppression = cfg.EffectiveNoiseSuppressionMode;
                    pipeline.UpdateDenoiser(_denoiser);
                    pipeline.UpdateSpeakerGuard(_speakerGuard, cfg.SpeakerLockThreshold);
                    pipeline.UpdateCandidatePool(_learned.ActiveTerms);
                    _pipelineRef = pipelineRef;
                    Log.Info($"模型已加载 {model.Id} 语言 {cfg.RecognitionLanguage} ASR线程 {threads} 降噪={(_denoiser != null ? "在线GTCRN" : "STFT")} 抗干扰={cfg.NoiseSuppressionMode} 用时 {sw.Elapsed.TotalSeconds:F1}s 内存 {Hardware.PrivateBytes() / 1048576}MB");

                    // M2/v2.4.0 离线本地轻度润色（CPU FlashAttn + 独立显卡自动 Vulkan 加速 + 安全回退）
                    RefCounted<ITextPolisher>? activePolisherRef = oldPolisherRef;
                    if (activePolisherRef == null && polishTarget != null)
                    {
                        try
                        {
                            var swP = Stopwatch.StartNew();
                            var gpuPref = LlamaTextPolisher.ParseGpuPreference(cfg.GpuAcceleration);
                            var lp = new LlamaTextPolisher(polishTarget, _paths.ModelsDir, polishThreads, gpuPref);
                            activePolisherRef = new RefCounted<ITextPolisher>(lp, p => p.Dispose());
                            _loadedGpuMode = cfg.GpuAcceleration;
                            var skipNote = lp.SkippedIntegratedGpu != null ? $" (已跳过共享核显 {lp.SkippedIntegratedGpu} 防降速)" : "";
                            Log.Info($"润色模型已加载 {polishTarget.Id} 后端={lp.ComputeBackend}{skipNote} 用时 {swP.Elapsed.TotalSeconds:F1}s 内存 {Hardware.PrivateBytes() / 1048576}MB");
                        }
                        catch (Exception e) { Log.Error("润色模型加载失败，回退纯规则整理", e); }
                    }
                    if (activePolisherRef != null && cfg.PolishEnabled == "auto")
                    {
                        long memAfterPolish = Hardware.PrivateBytes();
                        double memLimitMb = SelfTest.PolishMemoryLimitMb(model.Id, activePolisherRef.Value.Model.Id);
                        if (memAfterPolish > memLimitMb * 1024 * 1024)
                        {
                            // FR-50：叠加内存超限时自动关闭轻度润色，回退纯规则整理
                            Log.Warn($"叠加润色模型 {activePolisherRef.Value.Model.Id} 后内存 {memAfterPolish / 1048576}MB 超过上限 {memLimitMb:F0}MB，自动关闭轻度润色");
                            activePolisherRef.ReleaseOwner();
                            activePolisherRef = null;
                            _config.Update(c => { c.AutoPolish = false; c.AutoPolishModel = null; });
                        }
                    }
                    if (gen != _loadGeneration)
                    {
                        if (activePolisherRef != oldPolisherRef) activePolisherRef?.ReleaseOwner();
                        return;
                    }
                    _polisherRef = activePolisherRef;
                    pipeline.UpdatePolisher(activePolisherRef?.Value, BuildPolishConfig(cfg, activePolisherRef != null));

                    // M2 实时预览（FR-37 / FR-50：若开启润色后叠加预览超过内存上限，优先关闭预览释放内存）
                    var pm = ResolvePreview(cfg);
                    if (pm != null)
                    {
                        try
                        {
                            var p = new StreamingPreview(pm, _paths.ModelsDir, 2);
                            long mem = Hardware.PrivateBytes();
                            double previewMemLimitMb = activePolisherRef != null ? SelfTest.PolishMemoryLimitMb(model.Id, activePolisherRef.Value.Model.Id) : SelfTest.MaxMemoryMb;
                            if (mem > previewMemLimitMb * 1024 * 1024)
                            {
                                Log.Warn($"加载预览模型后内存 {mem / 1048576}MB 超过上限 {previewMemLimitMb:F0}MB，关闭预览");
                                p.Dispose();
                                if (cfg.PreviewEnabled == "auto") _config.Update(c => c.AutoPreview = false);
                            }
                            else
                            {
                                _previewRef = new RefCounted<StreamingPreview>(p, sp => sp.Dispose());
                                Log.Info($"预览模型已加载 {pm.Id} 内存 {mem / 1048576}MB");
                            }
                        }
                        catch (Exception e) { Log.Error("预览模型加载失败", e); }
                    }
                }
                catch (Exception e)
                {
                    _loadError = Strings.ModelLoadFailed;
                    Log.Error("模型加载失败", e);
                }
                finally
                {
                    if (gen == _loadGeneration)
                    {
                        _loading = false;
                        Ui(() => _tray?.SetState(_hotkey.Paused ? TrayState.Paused : _pipeline != null ? TrayState.Normal : TrayState.Error));
                    }
                }
            }
        });
    }

    private float[]? _selfTestAudio;
    public float[]? SelfTestAudio()
    {
        if (_selfTestAudio != null) return _selfTestAudio;
        var f = SelfTestWavPath;
        try { if (File.Exists(f)) _selfTestAudio = WavFile.Read16k(f); }
        catch (Exception ex) { Log.Debug($"读取自检音频失败: {ex.GetType().Name}"); }
        return _selfTestAudio;
    }

    public string SelfTestWavPath => _paths.SelfTestWavPath;

    private TextPostProcessor BuildPostProcessor()
    {
        var c = _config.Effective;
        return new TextPostProcessor(_lexicon.Current, new PostProcessOptions
        {
            Cleanup = c.EffectiveCleanup,
            ConvertNumbers = c.ConvertNumbers,
            FormatNumberGroups = c.FormatNumberGroups,
            NormalizeEnglishCase = c.NormalizeEnglishCase,
            SpaceBetweenCjkAndLatin = c.SpaceBetweenCjkAndLatin,
            RemoveTrailingPeriod = c.RemoveTrailingPeriod,
            Punctuation = c.EffectivePunctuationMode,
            Paragraph = c.EffectiveParagraphMode,
            FuzzyThreshold = c.FuzzyThreshold,
        });
    }

    private void RebuildPostProcessor()
    {
        try
        {
            _pipeline?.UpdatePostProcessor(BuildPostProcessor());
            _pipeline?.UpdateCandidatePool(_learned.ActiveTerms);
        }
        catch (Exception e) { Log.Error("更新文本整理设置失败", e); }
    }

    private void UpdatePipelineCandidates()
    {
        try { _pipeline?.UpdateCandidatePool(_learned.ActiveTerms); }
        catch (Exception e) { Log.Error("更新动态候选专词失败", e); }
    }

    private AppConfig _lastApplied = new();

    private void OnConfigChanged()
    {
        var c = _config.Effective;
        _hotkey.SetHotkeys(c.Hotkey, c.ToggleHotkey, c.DoubleTapForToggle, c.RawDraftHotkey);
        _mic.Configure(c.Microphone, c.KeepMicOpen);
        StartupRegistration.Apply(c.StartWithWindows, Program.ExePath);
        if (_history.Enabled != c.HistoryEnabled) _history.SetEnabled(c.HistoryEnabled);
        if (_learned.Enabled != c.LocalLearningEnabled) _learned.SetEnabled(c.LocalLearningEnabled);
        if (_speakerGuard.Enabled != c.SpeakerLockEnabled) _speakerGuard.SetEnabled(c.SpeakerLockEnabled);
        if (!c.ContextFromCursor) _sessionCtx.Clear();
        if (_lastApplied.BuiltinLexiconEnabled != c.BuiltinLexiconEnabled) _lexicon.Reload();
        if (_pipeline != null)
        {
            _pipeline.AudioPreprocessEnabled = c.AudioPreprocessEnabled;
            _pipeline.NoiseSuppression = c.EffectiveNoiseSuppressionMode;
            _pipeline.UpdateSpeakerGuard(_speakerGuard, c.SpeakerLockThreshold);
        }
        RebuildPostProcessor();
        _pipeline?.UpdatePolisher(_polisher, BuildPolishConfig(c, _polisher != null));
        _lastApplied = c.Clone();
        bool modelChanged = ResolveModel(c)?.Id != CurrentModelId || c.EffectiveThreads != CurrentThreads ||
                            !string.Equals(_loadedLanguage, c.RecognitionLanguage, StringComparison.OrdinalIgnoreCase);
        bool previewChanged = ResolvePreview(c)?.Id != _preview?.Model.Id;
        bool polishChanged = ResolvePolish(c)?.Id != _polisher?.Model.Id ||
                             (_polisher != null && c.EffectivePolishThreads != _polisher.NumThreads) ||
                             (_polisher != null && !string.Equals(_loadedGpuMode, c.GpuAcceleration, StringComparison.OrdinalIgnoreCase));
        if ((modelChanged || previewChanged || polishChanged) && !_loading) ReloadModels();
        Ui(() => _tray?.UpdateTooltip());
    }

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
