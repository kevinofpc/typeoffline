using System.Collections.Concurrent;
using System.Diagnostics;
using System.Windows;
using VoiceInput.Core;
using VoiceInput.Platform;
using VoiceInput.Text;

namespace VoiceInput.App;

public sealed partial class AppController
{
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

}
