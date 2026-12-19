using SherpaOnnx;

namespace VoiceInput.Core;

/// <summary>
/// v2.2.0 神经网络语音降噪器（封装 sherpa-onnx 原生 GTCRN 模型，~524 KB，纯 CPU 几毫秒级）：
/// <list type="bullet">
/// <item>强力压制办公室非稳态噪声（键盘敲击、翻纸、空调、远处混响杂音），显著优于传统稳态频谱减法；</item>
/// <item>同时支持离线整段降噪（主识别链路）与流式分块降噪（双轨流式第一轨前端）；</item>
/// <item>全程严格手动释放 native <see cref="DenoisedAudio"/>，杜绝非托管内存泄漏。</item>
/// </list>
/// </summary>
public sealed class SpeechDenoiser : IDisposable
{
    private readonly string _modelPath;
    private readonly int _numThreads;
    private readonly OfflineSpeechDenoiser _offline;
    private readonly object _gate = new();
    private bool _disposed;

    public string ModelPath => _modelPath;
    public int SampleRate => _offline.SampleRate;

    public SpeechDenoiser(string modelPath, int numThreads = 1)
    {
        if (!File.Exists(modelPath))
            throw new FileNotFoundException("缺少神经语音降噪模型", modelPath);
        _modelPath = modelPath;
        _numThreads = Math.Clamp(numThreads, 1, 2);
        try { OnnxRuntimeNative.EnsureInitialized(); }
        catch (Exception ex) { Log.Debug($"SpeechDenoiser ORT pre-init skipped: {ex.GetType().Name}"); }
        var cfg = new OfflineSpeechDenoiserConfig();
        cfg.Model.Gtcrn.Model = modelPath;
        cfg.Model.NumThreads = _numThreads;
        cfg.Model.Provider = "cpu";
        cfg.Model.Debug = 0;
        _offline = new OfflineSpeechDenoiser(cfg);
    }

    /// <summary>按需从模型目录加载 GTCRN 神经降噪器；若文件缺失或初始化异常则返回 null（自动回落传统前级）。</summary>
    public static SpeechDenoiser? TryCreate(string? modelsDir, int numThreads = 1)
    {
        if (string.IsNullOrWhiteSpace(modelsDir) || !ModelCatalog.HasDenoiser(modelsDir))
            return null;
        try
        {
            return new SpeechDenoiser(ModelCatalog.DenoiserPath(modelsDir), numThreads);
        }
        catch (Exception ex)
        {
            Log.Warn($"加载 GTCRN 神经降噪模型失败，自动回落传统前级: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    /// <summary>对 16kHz float 音频执行神经网络降噪（线程安全，异常时无损回退原音频）。</summary>
    public float[] Denoise(float[] samples, int sampleRate = AudioPreprocessor.SampleRate)
    {
        if (samples == null || samples.Length == 0) return Array.Empty<float>();
        if (samples.Length < 512) return (float[])samples.Clone();

        // 消毒 NaN/Infinity 防止污染 ONNX 推理状态
        var clean = new float[samples.Length];
        for (int i = 0; i < samples.Length; i++)
        {
            float v = samples[i];
            clean[i] = float.IsFinite(v) ? Math.Clamp(v, -1f, 1f) : 0f;
        }

        lock (_gate)
        {
            if (_disposed) return clean;
            var res = _offline.Run(clean, sampleRate);
            try
            {
                var outSamples = res.Samples;
                if (outSamples == null || outSamples.Length == 0) return clean;
                for (int i = 0; i < outSamples.Length; i++)
                {
                    float v = outSamples[i];
                    if (!float.IsFinite(v)) outSamples[i] = 0f;
                    else if (v > 1f) outSamples[i] = 1f;
                    else if (v < -1f) outSamples[i] = -1f;
                }
                return outSamples;
            }
            finally
            {
                res.Dispose();
            }
        }
    }

    /// <summary>创建一个独立的流式神经降噪会话（用于免按双轨流式第一轨的实时前端降噪）。</summary>
    public OnlineSpeechDenoiserSession? TryCreateOnlineSession()
    {
        if (_disposed) return null;
        try { return new OnlineSpeechDenoiserSession(_modelPath, _numThreads); }
        catch (Exception ex)
        {
            Log.Warn($"创建流式 GTCRN 会话失败，退回高通门控: {ex.GetType().Name}");
            return null;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _offline.Dispose();
        }
    }
}

/// <summary>面向实时流式分块的单会话 GTCRN 在线降噪包装器（单线程调用，自动释放 native 内存）。</summary>
public sealed class OnlineSpeechDenoiserSession : IDisposable
{
    private readonly OnlineSpeechDenoiser _online;
    private bool _disposed;

    public int SampleRate => _disposed ? AudioPreprocessor.SampleRate : _online.SampleRate;
    public int FrameShiftInSamples => _disposed ? 256 : _online.FrameShiftInSamples;

    public OnlineSpeechDenoiserSession(string modelPath, int numThreads = 1)
    {
        var cfg = new OnlineSpeechDenoiserConfig();
        cfg.Model.Gtcrn.Model = modelPath;
        cfg.Model.NumThreads = Math.Clamp(numThreads, 1, 2);
        cfg.Model.Provider = "cpu";
        cfg.Model.Debug = 0;
        _online = new OnlineSpeechDenoiser(cfg);
    }

    public float[] ProcessChunk(float[] chunk, int sampleRate = AudioPreprocessor.SampleRate)
    {
        if (_disposed || chunk == null || chunk.Length == 0) return Array.Empty<float>();
        var clean = new float[chunk.Length];
        for (int i = 0; i < chunk.Length; i++)
        {
            float v = chunk[i];
            clean[i] = float.IsFinite(v) ? Math.Clamp(v, -1f, 1f) : 0f;
        }
        var res = _online.Run(clean, sampleRate);
        try
        {
            return SanitizeOutput(res.Samples);
        }
        finally { res.Dispose(); }
    }

    /// <summary>刷新 GTCRN 在线内部缓冲尾部（录音结束时调用，避免丢失最后半帧尾音）。</summary>
    public float[] Flush()
    {
        if (_disposed) return Array.Empty<float>();
        var res = _online.Flush();
        try
        {
            return SanitizeOutput(res.Samples);
        }
        finally { res.Dispose(); }
    }

    private static float[] SanitizeOutput(float[]? samples)
    {
        if (samples == null || samples.Length == 0) return Array.Empty<float>();
        for (int i = 0; i < samples.Length; i++)
        {
            float v = samples[i];
            if (!float.IsFinite(v)) samples[i] = 0f;
            else if (v > 1f) samples[i] = 1f;
            else if (v < -1f) samples[i] = -1f;
        }
        return samples;
    }

    public void Reset()
    {
        if (!_disposed) _online.Reset();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _online.Dispose();
    }
}
