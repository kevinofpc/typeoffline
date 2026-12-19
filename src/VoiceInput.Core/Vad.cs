using SherpaOnnx;

namespace VoiceInput.Core;

/// <summary>一段语音（采样点下标，16kHz）。</summary>
public readonly record struct SpeechSpan(int Start, int End)
{
    public int Length => End - Start;
    public double Seconds => Length / 16000.0;
}

/// <summary>
/// Silero VAD 封装（FR-07、FR-10、v2.3.0 会话复用池）：裁掉首尾静音，长音频按停顿切成不超过 20 秒的段。
/// v2.3.0 按 (threshold, minSpeech) 缓存并复用原生 VoiceActivityDetector 实例（调用前 Reset+Clear），
/// 消除每次调用 24ms+ 的 ONNX 会话重建开销与 512 采样窗口堆分配；线程安全。
/// </summary>
public sealed class VadSegmenter : IDisposable
{
    public const int Rate = 16000;
    private readonly string _modelPath;
    private readonly object _poolGate = new();
    private readonly Dictionary<(int ThreshMilli, int MinSpeechMilli), PooledVad> _pool = new();
    private bool _disposed;

    private sealed class PooledVad
    {
        public readonly object Lock = new();
        public readonly VoiceActivityDetector Detector;
        public readonly float[] WindowBuf = new float[512];
        public PooledVad(VoiceActivityDetector detector) => Detector = detector;
    }

    /// <summary>每段最长秒数（FR-10：不超过 20 秒）。</summary>
    public double MaxChunkSeconds { get; init; } = 20.0;
    /// <summary>语音段前后保留的余量，避免吞掉首尾的字。</summary>
    public double PaddingSeconds { get; init; } = 0.25;
    public float Threshold { get; init; } = 0.5f;
    public float MinSilenceSeconds { get; init; } = 0.3f;
    public float MinSpeechSeconds { get; init; } = 0.15f;

    public VadSegmenter(string modelPath)
    {
        if (!File.Exists(modelPath)) throw new FileNotFoundException("缺少 VAD 模型", modelPath);
        _modelPath = modelPath;
        // v2.4.0：提前固定进程级共享 OrtEnv（引用计数恒 ≥1），彻底杜绝 onnxruntime LoggingManager 在 GC 终结器线程释放旧 VAD 时的竞态崩溃/空句柄
        try { OnnxRuntimeNative.EnsureInitialized(); }
        catch (Exception ex) { Log.Debug($"VadSegmenter ORT pre-init skipped: {ex.GetType().Name}"); }
    }

    private VadModelConfig BuildConfig(float? thresholdOverride, float? minSpeechOverride)
    {
        var cfg = new VadModelConfig();
        cfg.SileroVad.Model = _modelPath;
        cfg.SileroVad.Threshold = thresholdOverride ?? Threshold;
        cfg.SileroVad.MinSilenceDuration = MinSilenceSeconds;
        cfg.SileroVad.MinSpeechDuration = minSpeechOverride ?? MinSpeechSeconds;
        cfg.SileroVad.WindowSize = 512;
        // VAD 自身的最长语音段略小于分段上限，保证单段不会超过 20 秒
        cfg.SileroVad.MaxSpeechDuration = (float)Math.Max(2.0, MaxChunkSeconds - 2 * PaddingSeconds - 0.5);
        cfg.SampleRate = Rate;
        cfg.NumThreads = 1;
        cfg.Provider = "cpu";
        return cfg;
    }

    /// <summary>创建独立的流式实时 Silero VAD 实例（供录音期 LiveAudioFrontEnd 实时检测静音与人声）。</summary>
    public VoiceActivityDetector CreateStreamingDetector(float? thresholdOverride = null, float? minSpeechOverride = null, float bufferSizeSeconds = 30f)
    {
        var cfg = BuildConfig(thresholdOverride, minSpeechOverride);
        return new VoiceActivityDetector(cfg, Math.Max(10f, bufferSizeSeconds));
    }

    private PooledVad GetOrCreatePooled(float threshold, float minSpeech)
    {
        var key = ((int)MathF.Round(threshold * 1000f), (int)MathF.Round(minSpeech * 1000f));
        lock (_poolGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_pool.TryGetValue(key, out var item))
            {
                // Drain 在每个 512 窗后即时消费已完成段，单段受 MaxSpeechDuration(≤19s) 约束，30s 环形缓存永不溢出
                var cfg = BuildConfig(threshold, minSpeech);
                item = new PooledVad(new VoiceActivityDetector(cfg, 30f));
                _pool[key] = item;
            }
            return item;
        }
    }

    /// <summary>检测语音区间（已合并相邻段、加余量）；支持按嘈杂/轻声场景按次覆盖阈值。</summary>
    public List<SpeechSpan> Detect(float[] samples, float? thresholdOverride = null, float? minSpeechOverride = null)
    {
        var spans = new List<SpeechSpan>();
        if (samples.Length < 512) return spans;
        float th = thresholdOverride ?? Threshold;
        float minSp = minSpeechOverride ?? MinSpeechSeconds;
        var pooled = GetOrCreatePooled(th, minSp);
        lock (pooled.Lock)
        {
            if (_disposed) return spans;
            var vad = pooled.Detector;
            var w = pooled.WindowBuf;
            vad.Reset();
            vad.Clear();
            const int window = 512;
            int i = 0;
            for (; i + window <= samples.Length; i += window)
            {
                Array.Copy(samples, i, w, 0, window);
                vad.AcceptWaveform(w);
                Drain(vad, spans);
            }
            // 末尾不足一个窗口的数据补零送入
            if (i < samples.Length)
            {
                Array.Clear(w, 0, window);
                Array.Copy(samples, i, w, 0, samples.Length - i);
                vad.AcceptWaveform(w);
            }
            vad.Flush();
            Drain(vad, spans);
        }
        return Pad(spans, samples.Length);
    }

    public void Dispose()
    {
        List<PooledVad> items;
        lock (_poolGate)
        {
            if (_disposed) return;
            _disposed = true;
            items = _pool.Values.ToList();
            _pool.Clear();
        }
        foreach (var item in items)
        {
            lock (item.Lock)
            {
                try { item.Detector.Dispose(); }
                catch (Exception ex) { Log.Debug($"VadSegmenter detector dispose: {ex.GetType().Name}"); }
            }
        }
    }

    private static void Drain(VoiceActivityDetector vad, List<SpeechSpan> spans)
    {
        while (!vad.IsEmpty())
        {
            var seg = vad.Front();
            int start = (int)seg.Start;
            spans.Add(new SpeechSpan(start, start + seg.Samples.Length));
            vad.Pop();
        }
    }

    private List<SpeechSpan> Pad(List<SpeechSpan> spans, int total)
    {
        int pad = (int)(PaddingSeconds * Rate);
        var result = new List<SpeechSpan>();
        foreach (var s in spans.OrderBy(s => s.Start))
        {
            var p = new SpeechSpan(Math.Max(0, s.Start - pad), Math.Min(total, s.End + pad));
            if (result.Count > 0 && p.Start <= result[^1].End)
                result[^1] = new SpeechSpan(result[^1].Start, Math.Max(result[^1].End, p.End));
            else result.Add(p);
        }
        return result;
    }

    /// <summary>
    /// 把语音区间合并成不超过 MaxChunkSeconds 的识别段：相邻区间合在一起（保留中间的短停顿，利于上下文），
    /// 超长时在停顿处断开；单个区间超长时硬切（VAD 已限制单段长度，正常不会发生）。
    /// </summary>
    public List<SpeechSpan> MakeChunks(IReadOnlyList<SpeechSpan> spans)
    {
        int max = (int)(MaxChunkSeconds * Rate);
        var chunks = new List<SpeechSpan>();
        foreach (var s in spans)
        {
            if (chunks.Count > 0 && s.End - chunks[^1].Start <= max)
            {
                chunks[^1] = new SpeechSpan(chunks[^1].Start, s.End);
                continue;
            }
            int start = s.Start;
            while (s.End - start > max)
            {
                chunks.Add(new SpeechSpan(start, start + max));
                start += max;
            }
            chunks.Add(new SpeechSpan(start, s.End));
        }
        return chunks;
    }

    /// <summary>
    /// 带音频的分段：与 <see cref="MakeChunks(IReadOnlyList{SpeechSpan})"/> 相同地合并相邻区间，
    /// 但单个区间超长时不在固定位置硬切，而是在切点前 <see cref="CutSearchSeconds"/> 秒内找能量最低处（词间停顿）切开，
    /// 避免把一个字切成两半。返回每段以及“该段开头是否为强制切点（不是自然停顿）”。
    /// </summary>
    public List<(SpeechSpan Span, bool ForcedCut)> MakeChunks(IReadOnlyList<SpeechSpan> spans, float[] samples, double? maxSeconds = null)
    {
        int max = (int)((maxSeconds ?? MaxChunkSeconds) * Rate);
        int search = Math.Min(max / 2, (int)(CutSearchSeconds * Rate));
        var chunks = new List<(SpeechSpan Span, bool ForcedCut)>();
        foreach (var s in spans)
        {
            if (chunks.Count > 0 && s.End - chunks[^1].Span.Start <= max)
            {
                chunks[^1] = (new SpeechSpan(chunks[^1].Span.Start, s.End), chunks[^1].ForcedCut);
                continue;
            }
            int start = s.Start;
            bool forced = false;
            while (s.End - start > max)
            {
                int cut = QuietestPoint(samples, start + max - search, start + max);
                chunks.Add((new SpeechSpan(start, cut), forced));
                start = cut;
                forced = true;
            }
            chunks.Add((new SpeechSpan(start, s.End), forced));
        }
        return chunks;
    }

    /// <summary>强制切分时向前搜索停顿的范围（秒）。</summary>
    public double CutSearchSeconds { get; init; } = 6.0;

    /// <summary>在 [from, to) 内找 100ms 滑动窗口能量最低的位置（10ms 步长）。</summary>
    public static int QuietestPoint(float[] samples, int from, int to)
    {
        from = Math.Clamp(from, 0, samples.Length);
        to = Math.Clamp(to, from, samples.Length);
        const int hop = 160, win = 1600;
        if (to - from < win) return to;
        int best = to;
        double bestE = double.MaxValue;
        for (int c = from + win / 2; c + win / 2 <= to; c += hop)
        {
            double e = 0;
            for (int k = c - win / 2; k < c + win / 2; k += 4) e += samples[k] * samples[k];
            // 同样安静时偏向靠后的位置，让前一段尽量长
            if (e <= bestE * 1.0001) { bestE = e; best = c; }
        }
        return best;
    }

    public static float[] Slice(float[] samples, SpeechSpan s)
    {
        var o = new float[s.Length];
        Array.Copy(samples, s.Start, o, 0, s.Length);
        return o;
    }
}
