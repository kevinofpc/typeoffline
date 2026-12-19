using System.Collections.Concurrent;
using System.Diagnostics;
using SherpaOnnx;

namespace VoiceInput.Core;

/// <summary>录音结束时从 <see cref="LiveAudioFrontEndSession"/> 交接给识别管线的在线预处理成果。</summary>
public readonly record struct LiveAudioResult(
    float[] Audio,
    float RawFloorRms,
    bool AlreadyOnlineDenoised,
    double FinishMs);

/// <summary>
/// v2.3.0 常驻复用的录音期在线前级宿主（零热启动开销）：
/// 持有复用的流式 GTCRN 神经降噪会话与流式 Silero VAD 检测器（每次录音开始前仅调用 Reset，0ms 重建开销）。
/// </summary>
public sealed class LiveAudioFrontEndHost : IDisposable
{
    private readonly object _gate = new();
    private SpeechDenoiser? _boundDenoiser;
    private OnlineSpeechDenoiserSession? _onlineDenoiser;
    private VadSegmenter? _boundVad;
    private VoiceActivityDetector? _streamVad;
    private float _streamVadThreshold;
    private float _streamVadMinSpeech;
    private bool _leased;
    private bool _disposed;

    /// <summary>当前是否有录音会话正独占复用中的流式降噪/VAD 原生实例。</summary>
    public bool IsLeased { get { lock (_gate) return _leased; } }

    private OnlineSpeechDenoiserSession? RentOnlineDenoiserLocked(SpeechDenoiser? denoiser)
    {
        if (denoiser == null) return null;
        if (!ReferenceEquals(_boundDenoiser, denoiser))
        {
            SafeDispose(_onlineDenoiser, "onlineDenoiser");
            _onlineDenoiser = denoiser.TryCreateOnlineSession();
            _boundDenoiser = denoiser;
        }
        _onlineDenoiser?.Reset();
        return _onlineDenoiser;
    }

    private VoiceActivityDetector? RentStreamVadLocked(VadSegmenter? vad, NoiseSuppressionProfile mode)
    {
        if (vad == null) return null;
        float th = mode switch
        {
            NoiseSuppressionProfile.Quiet => 0.45f,
            NoiseSuppressionProfile.Strong => 0.66f,
            _ => 0.56f,
        };
        float minSp = mode == NoiseSuppressionProfile.Strong ? 0.22f : vad.MinSpeechSeconds;
        if (!ReferenceEquals(_boundVad, vad) ||
            MathF.Abs(_streamVadThreshold - th) > 0.005f ||
            MathF.Abs(_streamVadMinSpeech - minSp) > 0.005f)
        {
            SafeDispose(_streamVad, "streamVad");
            try
            {
                _streamVad = vad.CreateStreamingDetector(th, minSp, bufferSizeSeconds: 30f);
                _boundVad = vad;
                _streamVadThreshold = th;
                _streamVadMinSpeech = minSp;
            }
            catch (Exception ex)
            {
                Log.Warn($"初始化录音期流式 VAD 失败，回落能量门控: {ex.GetType().Name}");
                _streamVad = null;
            }
        }
        if (_streamVad != null)
        {
            _streamVad.Reset();
            _streamVad.Clear();
        }
        return _streamVad;
    }

    private void ReleaseLease()
    {
        lock (_gate)
        {
            _leased = false;
            if (_disposed) DisposeNativeResourcesLocked();
        }
    }

    private void DisposeNativeResourcesLocked()
    {
        SafeDispose(_onlineDenoiser, "onlineDenoiser");
        SafeDispose(_streamVad, "streamVad");
        _onlineDenoiser = null;
        _streamVad = null;
        _boundDenoiser = null;
        _boundVad = null;
    }

    private static void SafeDispose(IDisposable? res, string name)
    {
        if (res == null) return;
        try { res.Dispose(); }
        catch (Exception ex) { Log.Debug($"释放 {name} 异常: {ex.GetType().Name}"); }
    }

    /// <summary>
    /// 启动单次录音在线前级会话（传 fetch 时采用零竞态单调拉流，完整覆盖 KeepMicOpen 预录缓冲）。
    /// 若上一次会话尚未排空并归还复用句柄，则安全降级为无共享句柄会话（松手后走线程安全的离线前级），绝不并发 Reset 原生实例。
    /// </summary>
    public LiveAudioFrontEndSession StartSession(
        NoiseSuppressionProfile mode,
        bool preprocessEnabled,
        SpeechDenoiser? denoiser,
        VadSegmenter? vad,
        float calibratedSpeechRms = 0f,
        Action<float>? onDisplayLevel = null,
        Func<int, float[]?>? fetchRaw = null)
    {
        OnlineSpeechDenoiserSession? online = null;
        VoiceActivityDetector? streamVad = null;
        Action? onRelease = null;

        lock (_gate)
        {
            if (!_disposed && !_leased)
            {
                bool useOnlineGtcrn = preprocessEnabled && mode != NoiseSuppressionProfile.Quiet && denoiser != null;
                online = useOnlineGtcrn ? RentOnlineDenoiserLocked(denoiser) : null;
                streamVad = preprocessEnabled ? RentStreamVadLocked(vad, mode) : null;
                if (online != null || streamVad != null)
                {
                    _leased = true;
                    onRelease = ReleaseLease;
                }
            }
            else if (_leased)
            {
                Log.Info("上一会话在线前级仍在收口，本次录音自动安全降级至离线前级");
            }
        }

        return new LiveAudioFrontEndSession(
            mode,
            preprocessEnabled,
            online,
            streamVad,
            calibratedSpeechRms,
            onDisplayLevel,
            fetchRaw,
            onRelease);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            // 若仍有会话持有原生租约，延迟到 ReleaseLease() 归还时再销毁底层句柄，彻底杜绝 UAF
            if (!_leased) DisposeNativeResourcesLocked();
        }
    }
}

/// <summary>
/// v2.3.0 单次录音期间的并行音频前级流水线：
/// <list type="bullet">
/// <item>录音期间在独立后台线程实时执行：60Hz 高通 → 全天候在线 GTCRN 神经降噪（RTF≈0.37，松手后 0ms）→ 流式 Silero VAD；</item>
/// <item>拉流模式下按精确采样坐标单调读取录音缓冲（天然兼容 KeepMicOpen 300ms 预录，零竞态、零重复、零漏帧）；</item>
/// <item>实时输出抗噪近场门控后的干净声波电平给浮窗胶囊（同事聊天、你沉默时声波保持平静呼吸）；</item>
/// <item>动态计算尾静音时长（<see cref="SuggestedTailMs"/>）：松手前已静音 ≥120ms 直接 0ms 立即收口，彻底省掉固定 100ms 盲等；</item>
/// <item>任何异常自动安全降级，松手后无感回落整段离线前级处理，绝不丢字不崩溃。</item>
/// </list>
/// </summary>
public sealed class LiveAudioFrontEndSession : IDisposable
{
    private const int FrameLen = 320; // 20ms @ 16kHz
    private const int VadWindow = 512;

    private readonly NoiseSuppressionProfile _mode;
    private readonly bool _preprocessEnabled;
    private readonly OnlineSpeechDenoiserSession? _onlineDenoiser; // 归宿主管理生命周期，本会话不 Dispose
    private readonly VoiceActivityDetector? _streamVad;            // 归宿主管理生命周期，本会话不 Dispose
    private readonly float _displayFloorRms;
    private readonly Action<float>? _onDisplayLevel;
    private readonly Func<int, float[]?>? _fetchRaw;
    private readonly Action? _onLeaseReleased;
    private int _leaseReleased;

    private readonly BlockingCollection<float[]>? _pushQueue;
    private readonly AutoResetEvent? _pullSignal;
    private readonly AudioPreprocessor.StreamingHighPass60Hz _hpf = new();
    private readonly AudioBuffer _denoisedBuf = new();
    private readonly List<float> _rawFrameRms = new(256);
    private readonly float[] _vadCarry = new float[VadWindow];
    private int _vadCarryLen;
    private readonly float[] _rmsCarry = new float[FrameLen];
    private int _rmsCarryLen;

    private readonly Thread _thread;
    private int _readRawSamples;
    private int _completedRawSamples;
    private int _trailingSilenceSamples;
    private volatile bool _isSpeechActive;
    private volatile bool _hasAnySpeech;
    private volatile bool _broken;
    private volatile bool _finished;
    private volatile bool _cancelled;

    public bool IsOnlineDenoising => _onlineDenoiser != null && !_broken;
    public bool IsSpeechActive => _isSpeechActive;
    public bool HasAnySpeech => _hasAnySpeech;
    public double TrailingSilenceMs => Volatile.Read(ref _trailingSilenceSamples) / 16.0;

    /// <summary>
    /// 动态推荐松手补录时长（ms）：
    /// - 已检测到说话且末尾已连续静音 ≥ 120ms → 0ms（立即收口，省掉整整 100ms 固定盲等）；
    /// - 已静音 60–120ms → 30ms；
    /// - 正在发声瞬间松手 → 50ms（保护最后一个字的尾音不被截断）。
    /// </summary>
    public int SuggestedTailMs
    {
        get
        {
            if (!_preprocessEnabled || _broken) return 100;
            double silMs = TrailingSilenceMs;
            if (_hasAnySpeech && !_isSpeechActive && silMs >= 120.0) return 0;
            if (_hasAnySpeech && !_isSpeechActive && silMs >= 60.0) return 30;
            return 50;
        }
    }

    internal LiveAudioFrontEndSession(
        NoiseSuppressionProfile mode,
        bool preprocessEnabled,
        OnlineSpeechDenoiserSession? onlineDenoiser,
        VoiceActivityDetector? streamVad,
        float calibratedSpeechRms,
        Action<float>? onDisplayLevel,
        Func<int, float[]?>? fetchRaw = null,
        Action? onLeaseReleased = null)
    {
        _mode = mode;
        _preprocessEnabled = preprocessEnabled;
        _onlineDenoiser = onlineDenoiser;
        _streamVad = streamVad;
        _onDisplayLevel = onDisplayLevel;
        _fetchRaw = fetchRaw;
        _onLeaseReleased = onLeaseReleased;
        if (fetchRaw != null)
            _pullSignal = new AutoResetEvent(initialState: true);
        else
            _pushQueue = new BlockingCollection<float[]>();

        _displayFloorRms = mode switch
        {
            NoiseSuppressionProfile.Quiet => 0f,
            NoiseSuppressionProfile.Strong => MathF.Max(0.022f, calibratedSpeechRms > 0.04f ? calibratedSpeechRms * 0.20f : 0f),
            _ => MathF.Max(0.012f, calibratedSpeechRms > 0.04f ? calibratedSpeechRms * 0.12f : 0f),
        };
        _thread = new Thread(ConsumeLoop) { IsBackground = true, Name = "LiveAudioFrontEnd", Priority = ThreadPriority.Normal };
        _thread.Start();
    }

    /// <summary>拉流模式下通知后台线程有新录音块到达（零分配、非阻塞）。</summary>
    public void SignalDataAvailable()
    {
        if (_finished || _cancelled) return;
        try { _pullSignal?.Set(); }
        catch (ObjectDisposedException) { /* 关闭竞态：拉流信号已释放 */ }
    }

    /// <summary>推流模式下投递新音频块（供测试或无共享缓冲场景使用）。</summary>
    public void Enqueue(float[] rawSamples)
    {
        if (rawSamples == null || rawSamples.Length == 0 || _finished || _cancelled || _pushQueue == null) return;
        try { _pushQueue.Add(rawSamples); }
        catch (InvalidOperationException) { /* 关闭竞态：推流队列已标记 CompleteAdding */ }
    }

    /// <summary>读取当前已实时降噪完成的音频切片（供说话期后台预识别直接复用，0 重复降噪）。</summary>
    public float[]? ReadDenoisedFrom(int from)
    {
        if (_broken || _cancelled) return null;
        return _denoisedBuf.CopyFrom(from);
    }

    public int DenoisedSampleCount => _denoisedBuf.Length;
    public int ProcessedRawSamples => Volatile.Read(ref _completedRawSamples);

    private void ConsumeLoop()
    {
        try
        {
            if (_fetchRaw != null)
            {
                while (!_finished && !_cancelled)
                {
                    var fresh = _fetchRaw(_readRawSamples);
                    if (fresh == null) break;
                    if (fresh.Length > 0)
                    {
                        ProcessChunkInternal(fresh);
                        continue;
                    }
                    _pullSignal!.WaitOne(25);
                }
            }
            else if (_pushQueue != null)
            {
                foreach (var chunk in _pushQueue.GetConsumingEnumerable())
                {
                    if (_cancelled) break;
                    ProcessChunkInternal(chunk);
                }
            }
        }
        catch (Exception ex)
        {
            _broken = true;
            Log.Warn($"录音期在线前级异常，松手后自动回落离线前级: {ex.GetType().Name}");
        }
    }

    private void ProcessChunkInternal(ReadOnlySpan<float> rawChunk)
    {
        if (rawChunk.Length == 0) return;
        _readRawSamples += rawChunk.Length;

        if (!_preprocessEnabled)
        {
            var copy = rawChunk.ToArray();
            _denoisedBuf.Append(copy);
            float rms = AudioUtil.Rms(copy);
            _onDisplayLevel?.Invoke(rms);
            Interlocked.Add(ref _completedRawSamples, rawChunk.Length);
            return;
        }

        // 1. 流式 60Hz 巴特沃斯高通滤波（零爆音）
        var hpf = _hpf.Process(rawChunk);
        RecordRawFrameRms(hpf);

        // 2. 全天候在线 GTCRN 神经降噪（Office / Strong 模式全程开启，RTF≈0.37 边说边算完）
        float[] processed = _onlineDenoiser != null
            ? _onlineDenoiser.ProcessChunk(hpf, AudioPreprocessor.SampleRate)
            : hpf;

        if (processed.Length > 0)
        {
            _denoisedBuf.Append(processed);
            UpdateStreamingVadAndDisplayLevel(processed);
        }
        Interlocked.Add(ref _completedRawSamples, rawChunk.Length);
    }

    private void RecordRawFrameRms(float[] hpf)
    {
        int offset = 0;
        while (offset < hpf.Length)
        {
            int take = Math.Min(FrameLen - _rmsCarryLen, hpf.Length - offset);
            Array.Copy(hpf, offset, _rmsCarry, _rmsCarryLen, take);
            _rmsCarryLen += take;
            offset += take;
            if (_rmsCarryLen == FrameLen)
            {
                double sum = 0;
                for (int i = 0; i < FrameLen; i++) sum += _rmsCarry[i] * _rmsCarry[i];
                _rawFrameRms.Add(MathF.Sqrt((float)(sum / FrameLen)));
                _rmsCarryLen = 0;
            }
        }
    }

    private void UpdateStreamingVadAndDisplayLevel(float[] denoised)
    {
        bool vadDetected = false;
        if (_streamVad != null)
        {
            int offset = 0;
            while (offset < denoised.Length)
            {
                int take = Math.Min(VadWindow - _vadCarryLen, denoised.Length - offset);
                Array.Copy(denoised, offset, _vadCarry, _vadCarryLen, take);
                _vadCarryLen += take;
                offset += take;
                if (_vadCarryLen == VadWindow)
                {
                    _streamVad.AcceptWaveform(_vadCarry);
                    if (_streamVad.IsSpeechDetected()) vadDetected = true;
                    while (!_streamVad.IsEmpty())
                    {
                        _hasAnySpeech = true;
                        _streamVad.Pop();
                    }
                    _vadCarryLen = 0;
                }
            }
            vadDetected |= _streamVad.IsSpeechDetected();
        }

        float rms = AudioUtil.Rms(denoised);
        bool aboveNearField = _displayFloorRms <= 0f || rms >= _displayFloorRms;
        bool activeSpeech = (_streamVad != null ? (vadDetected && aboveNearField) : aboveNearField) ||
                            (_displayFloorRms > 0f && rms >= _displayFloorRms * 2.2f);

        _isSpeechActive = activeSpeech;
        if (activeSpeech)
        {
            _hasAnySpeech = true;
            Volatile.Write(ref _trailingSilenceSamples, 0);
        }
        else
        {
            Interlocked.Add(ref _trailingSilenceSamples, denoised.Length);
        }

        // 抗噪静息态视觉联动：办公/强抗干扰模式下，远场杂音或静默期让胶囊声波保持平静微呼吸
        float displayLevel = _mode == NoiseSuppressionProfile.Quiet
            ? rms
            : activeSpeech ? rms : 0f;
        _onDisplayLevel?.Invoke(displayLevel);
    }

    /// <summary>
    /// 录音结束时调用：排空最后 1–2 帧在途音频并 Flush GTCRN 尾缓冲（常态 &lt; 15ms），
    /// 返回完整已降噪音频供识别管线零重复降噪直接使用。
    /// </summary>
    public LiveAudioResult Finish(float[] fullRawAudio)
    {
        var sw = Stopwatch.StartNew();
        _finished = true;
        _pushQueue?.CompleteAdding();
        try { _pullSignal?.Set(); }
        catch (ObjectDisposedException) { /* 关闭竞态：拉流信号已释放 */ }
        if (_thread.IsAlive && Thread.CurrentThread != _thread)
            _thread.Join(1500);

        try
        {
            if (_broken || _cancelled || !_preprocessEnabled || _onlineDenoiser == null || fullRawAudio.Length == 0)
                return new(fullRawAudio, ComputeRawFloorRms(), AlreadyOnlineDenoised: false, sw.Elapsed.TotalMilliseconds);

            try
            {
                int processed = Math.Min(Volatile.Read(ref _completedRawSamples), fullRawAudio.Length);
                if (processed < fullRawAudio.Length)
                {
                    var hpfTail = _hpf.Process(fullRawAudio.AsSpan(processed));
                    RecordRawFrameRms(hpfTail);
                    var denTail = _onlineDenoiser.ProcessChunk(hpfTail, AudioPreprocessor.SampleRate);
                    if (denTail.Length > 0) _denoisedBuf.Append(denTail);
                    _readRawSamples = fullRawAudio.Length;
                    Volatile.Write(ref _completedRawSamples, fullRawAudio.Length);
                }
                var flushed = _onlineDenoiser.Flush();
                if (flushed.Length > 0) _denoisedBuf.Append(flushed);

                var denoisedFull = _denoisedBuf.ToArray();
                if (denoisedFull.Length < Math.Max(256, (int)(fullRawAudio.Length * 0.75)))
                {
                    Log.Warn($"在线 GTCRN 输出长度异常 ({denoisedFull.Length} vs {fullRawAudio.Length})，自动回落离线前级");
                    return new(fullRawAudio, ComputeRawFloorRms(), AlreadyOnlineDenoised: false, sw.Elapsed.TotalMilliseconds);
                }

                return new(denoisedFull, ComputeRawFloorRms(), AlreadyOnlineDenoised: true, sw.Elapsed.TotalMilliseconds);
            }
            catch (Exception ex)
            {
                Log.Warn($"录音期在线前级收口异常，回落离线前级: {ex.GetType().Name}");
                return new(fullRawAudio, ComputeRawFloorRms(), AlreadyOnlineDenoised: false, sw.Elapsed.TotalMilliseconds);
            }
        }
        finally
        {
            ReleaseHostLeaseOnce();
        }
    }

    private void ReleaseHostLeaseOnce()
    {
        if (Interlocked.Exchange(ref _leaseReleased, 1) == 0)
            _onLeaseReleased?.Invoke();
    }

    private float ComputeRawFloorRms()
    {
        if (_rawFrameRms.Count < 2) return 0f;
        var sorted = _rawFrameRms.ToArray();
        Array.Sort(sorted);
        return sorted[(int)(sorted.Length * 0.15)];
    }

    public void Cancel()
    {
        _cancelled = true;
        _finished = true;
        _pushQueue?.CompleteAdding();
        try { _pullSignal?.Set(); }
        catch (ObjectDisposedException) { /* 关闭竞态：拉流信号已释放 */ }
    }

    public void Dispose()
    {
        try
        {
            Cancel();
            if (_thread.IsAlive && Thread.CurrentThread != _thread)
                _thread.Join(500);
            _pushQueue?.Dispose();
            _pullSignal?.Dispose();
        }
        finally
        {
            ReleaseHostLeaseOnce();
        }
    }
}
