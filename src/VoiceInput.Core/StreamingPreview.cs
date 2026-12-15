using SherpaOnnx;

namespace VoiceInput.Core;

/// <summary>
/// 实时预览（FR-36）：录音时用流式小模型识别，结果只显示在浮窗里，不参与最终上屏。
/// 一个实例复用一个 OnlineRecognizer，每次录音新建一个 stream。
/// </summary>
public sealed class StreamingPreview : IDisposable
{
    private readonly OnlineRecognizer _recognizer;
    private readonly object _gate = new();
    private OnlineStream? _stream;
    private string _committed = "";
    private bool _disposed;

    public ModelInfo Model { get; }

    public StreamingPreview(ModelInfo model, string modelsDir, int numThreads = 2)
    {
        Model = model;
        var dir = model.DirIn(modelsDir);
        if (!model.IsInstalled(modelsDir)) throw new FileNotFoundException("预览模型不完整: " + model.Id, dir);
        var cfg = new OnlineRecognizerConfig();
        cfg.FeatConfig.SampleRate = 16000;
        cfg.FeatConfig.FeatureDim = 80;
        cfg.ModelConfig.Tokens = Path.Combine(dir, "tokens.txt");
        cfg.ModelConfig.NumThreads = numThreads;
        cfg.ModelConfig.Provider = "cpu";
        cfg.DecodingMethod = "greedy_search";
        cfg.EnableEndpoint = 1;
        cfg.Rule1MinTrailingSilence = 2.4f;
        cfg.Rule2MinTrailingSilence = 1.15f;
        cfg.Rule3MinUtteranceLength = 30f;
        if (model.Kind == ModelKind.StreamingZipformer)
        {
            cfg.ModelConfig.Transducer.Encoder = Path.Combine(dir, "encoder.int8.onnx");
            cfg.ModelConfig.Transducer.Decoder = Path.Combine(dir, "decoder.onnx");
            cfg.ModelConfig.Transducer.Joiner = Path.Combine(dir, "joiner.int8.onnx");
        }
        else if (model.Kind == ModelKind.StreamingParaformer)
        {
            cfg.ModelConfig.Paraformer.Encoder = Path.Combine(dir, "encoder.int8.onnx");
            cfg.ModelConfig.Paraformer.Decoder = Path.Combine(dir, "decoder.int8.onnx");
        }
        else throw new NotSupportedException("不是流式模型: " + model.Id);
        _recognizer = new OnlineRecognizer(cfg);
    }

    public void Begin()
    {
        lock (_gate)
        {
            _stream?.Dispose();
            _stream = _recognizer.CreateStream();
            _committed = "";
        }
    }

    /// <summary>送入新采集的音频并解码，返回当前预览文字。</summary>
    public string Accept(float[] samples)
    {
        lock (_gate)
        {
            if (_disposed || _stream == null) return _committed;
            _stream.AcceptWaveform(16000, samples);
            while (_recognizer.IsReady(_stream)) _recognizer.Decode(_stream);
            var text = _recognizer.GetResult(_stream).Text ?? "";
            if (_recognizer.IsEndpoint(_stream))
            {
                if (text.Length > 0) _committed += text + "，";
                _recognizer.Reset(_stream);
                text = "";
            }
            return _committed + text;
        }
    }

    /// <summary>
    /// v2.1.0 双轨流式第一轨专用：按当前单句返回最新流式假设文本与端点标志；
    /// 当端点触发时保留该句最终流式文本并重置底层流供下一句使用，由上层双轨控制器统一协调第二轨校准。
    /// </summary>
    public (string Text, bool EndpointReached) AcceptUtterance(float[] samples)
    {
        lock (_gate)
        {
            if (_disposed || _stream == null) return ("", false);
            if (samples.Length > 0) _stream.AcceptWaveform(16000, samples);
            while (_recognizer.IsReady(_stream)) _recognizer.Decode(_stream);
            var text = _recognizer.GetResult(_stream).Text ?? "";
            if (_recognizer.IsEndpoint(_stream))
            {
                _recognizer.Reset(_stream);
                return (text, true);
            }
            return (text, false);
        }
    }

    /// <summary>v2.1.0 第二轨完成一句校准后重置第一轨流式状态，避免上一句残留污染下一句。</summary>
    public void ResetUtterance()
    {
        lock (_gate)
        {
            if (_disposed || _stream == null) return;
            _recognizer.Reset(_stream);
            _committed = "";
        }
    }

    public void End()
    {
        lock (_gate)
        {
            _stream?.Dispose();
            _stream = null;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _stream?.Dispose();
            _stream = null;
            _recognizer.Dispose();
        }
    }
}
