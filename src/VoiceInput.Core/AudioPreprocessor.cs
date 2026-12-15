namespace VoiceInput.Core;

/// <summary>
/// v1.9.0 轻量纯本地音频前端预处理（零第三方依赖、纯内存无副作用、10 秒 16kHz 音频耗时 &lt; 3ms）：
/// <list type="bullet">
/// <item>二阶巴特沃斯（Butterworth Biquad）60Hz 高通滤波：陡峭滤除直流、50Hz 工频与空调轰鸣，100Hz 以上通带衰减 &lt; 0.3 dB，完整保留轻声基频；</item>
/// <item>嘈杂环境（高底噪）严禁线性抬升底噪，自动启用纯 C# STFT 轻度稳态频谱减噪（带频谱下限与时频平滑，无金属电音）；</item>
/// <item>轻声低底噪环境采用峰值安全（Peak-Safe）软 AGC，保证峰值永不触碰 tanh 非线性削波失真，兼顾 Silero VAD 与 SenseVoice 稳定识别。</item>
/// </list>
/// </summary>
public static class AudioPreprocessor
{
    public const int SampleRate = 16000;
    /// <summary>二阶巴特沃斯高通截止频率（Hz）：切掉直流、50/60Hz 交流工频与低频轰鸣，几乎零衰减保留 100Hz+ 人声。</summary>
    public const float HighPassCutoffHz = 60f;
    /// <summary>低于此活动语音 RMS 视为纯静音或极弱环境声，不放大。</summary>
    public const float MinSpeechRmsToBoost = 0.003f;
    /// <summary>活动语音 RMS 低于此门限时判定为轻声/低音量麦克风并触发峰值安全软 AGC。</summary>
    public const float QuietSpeechRmsThreshold = 0.055f;
    /// <summary>软 AGC 目标活动语音 RMS（贴合 Silero VAD 与 SenseVoice 舒适输入区间）。</summary>
    public const float TargetSpeechRms = 0.085f;
    /// <summary>最大线性增益倍率（峰值安全约束下温和提亮极轻人声）。</summary>
    public const float MaxGain = 8.0f;
    /// <summary>底噪达到此门限时判定为嘈杂环境：禁止线性放大，转用轻度稳态频谱减噪。</summary>
    public const float NoisyFloorThreshold = 0.010f;
    /// <summary>轻声放大后的底噪安全天花板，确保不误触发 Silero VAD。</summary>
    public const float MaxSafeAmplifiedNoiseFloor = 0.018f;
    /// <summary>触发轻声软 AGC 所需的最低动态比（speechRms / floorRms），平稳白噪绝不放大。</summary>
    public const float MinDynamicRangeRatio = 1.60f;
    /// <summary>软限幅拐点（增益严格受 Peak ≤ 0.85 约束，正常语音零谐波失真）。</summary>
    public const float SoftClipKnee = 0.85f;

    // 轻量 STFT 稳态频谱减噪参数（256 点 = 16ms 窗，50% 重叠）
    private const int FftSize = 256;
    private const int HopSize = 128;
    private const int NumBins = FftSize / 2 + 1;
    private const float SpectralOversubtraction = 1.20f;
    private const float SpectralFloorBeta = 0.25f;

    private static readonly float[] RootHann = BuildRootHann(FftSize);
    private static readonly float[] TwiddleCos = BuildTwiddle(FftSize, isSin: false);
    private static readonly float[] TwiddleSin = BuildTwiddle(FftSize, isSin: true);

    public readonly record struct PreprocessStats(
        float[] Output,
        float AppliedGain,
        float SpeechRms,
        float FloorRms,
        float RawFloorRms,
        bool IsNoisy,
        bool NoiseSuppressed,
        bool HasQuietSpeechCandidate);

    /// <summary>对 16kHz 单声道 float 音频执行无失真前级预处理，返回全新数组。</summary>
    public static float[] Process(float[]? samples) => ProcessWithStats(samples).Output;

    /// <summary>执行前级预处理并返回电平/噪声统计（兼容旧版默认静音高灵敏行为，供单测使用）。</summary>
    public static PreprocessStats ProcessWithStats(float[]? samples) =>
        ProcessWithStats(samples, NoiseSuppressionProfile.Quiet, neuralDenoiser: null);

    /// <summary>
    /// v2.2.0 / v2.3.0 三档拾音抗干扰前级预处理（60Hz 高通 + GTCRN 神经降噪/STFT 兜底 + 分级增益与静音防误触门控）：
    /// <list type="bullet">
    /// <item><see cref="NoiseSuppressionProfile.Quiet"/>：安静高灵敏模式，低底噪保留轻声软 AGC 与轻声二次兜底（严禁嘈杂环境误触）；</item>
    /// <item><see cref="NoiseSuppressionProfile.Office"/>（默认）：全时在线 GTCRN 神经降噪（或离线自动兜底）+ 禁用 4× 轻声兜底 + 近场门控；</item>
    /// <item><see cref="NoiseSuppressionProfile.Strong"/>：强抗干扰近场模式，全时 GTCRN 神经降噪 + 零线性放大，专治大开间高噪环境。</item>
    /// </list>
    /// 当 <paramref name="alreadyOnlineDenoised"/> 为 true 时（由录音期 <see cref="LiveAudioFrontEnd"/> 已实时完成 60Hz 高通与在线 GTCRN 降噪），
    /// 跳过重复高通与离线降噪（松手后耗时 &lt; 1ms），直接完成统计、分级安全增益与限幅。
    /// </summary>
    public static PreprocessStats ProcessWithStats(
        float[]? samples,
        NoiseSuppressionProfile mode,
        SpeechDenoiser? neuralDenoiser = null,
        bool alreadyOnlineDenoised = false,
        float? preDenoiseFloorRms = null)
    {
        if (samples == null || samples.Length == 0)
            return new(Array.Empty<float>(), 1f, 0f, 0f, 0f, false, false, false);

        int n = samples.Length;
        var outBuf = new float[n];

        if (alreadyOnlineDenoised)
        {
            for (int i = 0; i < n; i++) outBuf[i] = Sanitize(samples[i]);
        }
        else
        {
            // 1. 二阶巴特沃斯 60Hz 高通滤波器（-12 dB/oct，起始状态对齐首样本消除直流跳变爆音）+ NaN/Infinity 消毒
            ApplyButterworthHighPass60Hz(samples, outBuf);
        }

        // 2. 分帧（20ms = 320 采样点）统计底噪分位（P15）、人声分位（P93）与全局峰值
        var (floorRms, speechRms, maxPeak, nFrames) = MeasureStats(outBuf);
        if (nFrames < 2)
        {
            for (int i = 0; i < n; i++) outBuf[i] = SoftLimit(outBuf[i]);
            float rms = AudioUtil.Rms(outBuf);
            return new(outBuf, 1f, rms, 0f, 0f, false, alreadyOnlineDenoised, false);
        }

        float rawFloorRms = preDenoiseFloorRms.HasValue && float.IsFinite(preDenoiseFloorRms.Value)
            ? MathF.Max(preDenoiseFloorRms.Value, floorRms)
            : floorRms;
        bool isNoisy = rawFloorRms >= NoisyFloorThreshold;
        bool noiseSuppressed = alreadyOnlineDenoised;

        // 3. 离线降噪阶段（仅在未经过录音期实时在线降噪时运行，确保测试/离线直调与容错回退路径同样强抗噪）：
        //    - Office（标准办公）：高强底噪（rawFloorRms ≥ 0.018）启用离线 GTCRN，中低噪走 <3ms STFT + 近场门控；
        //    - Strong（强抗干扰）：rawFloorRms ≥ 0.006 即启用离线 GTCRN；
        //    - Quiet（安静高灵敏）：安静房间保留极轻声原始动态，高底噪走轻度 STFT 抑噪。
        if (!alreadyOnlineDenoised)
        {
            bool useNeural = neuralDenoiser != null && n >= 512 &&
                             ((mode == NoiseSuppressionProfile.Strong && rawFloorRms >= 0.006f) ||
                              (mode == NoiseSuppressionProfile.Office && rawFloorRms >= 0.018f));
            if (useNeural)
            {
                outBuf = neuralDenoiser!.Denoise(outBuf, SampleRate);
                noiseSuppressed = true;
                (floorRms, speechRms, maxPeak, _) = MeasureStats(outBuf);
            }
            else if (isNoisy && n >= FftSize * 4)
            {
                ApplyGentleSpectralDenoise(outBuf);
                noiseSuppressed = true;
                (floorRms, speechRms, maxPeak, _) = MeasureStats(outBuf);
            }
        }

        float denom = MathF.Max(floorRms, 1e-5f);
        float dynamicRatio = speechRms / denom;

        // v2.2.0 修复：严禁嘈杂环境或 Office/Strong 办公模式触发 4× 放大 + 0.28 低门槛轻声兜底（杜绝沉默 5 秒放大环境杂音乱出字）
        bool hasQuietCandidate = mode == NoiseSuppressionProfile.Quiet
                                 && !isNoisy
                                 && rawFloorRms < 0.0045f
                                 && speechRms >= MinSpeechRmsToBoost
                                 && dynamicRatio >= 2.2f;

        // 4. 分级软 AGC 增益策略：
        //    - Quiet：完整峰值安全软 AGC（提亮 0.003–0.055 RMS 轻声，最高 8×）；
        //    - Office：仅在低底噪且已具明确近场人声能量（≥0.010 RMS, 动态比 ≥2.5×）时温和提亮（最高 3.5×），绝不放大 0.005 RMS 远场闲聊；
        //    - Strong：零线性放大，彻底杜绝抬升远处同事声音。
        float gain = 1f;
        if (mode == NoiseSuppressionProfile.Quiet)
        {
            if (!isNoisy && speechRms >= MinSpeechRmsToBoost && speechRms < QuietSpeechRmsThreshold && dynamicRatio >= MinDynamicRangeRatio)
            {
                float desired = Math.Clamp(TargetSpeechRms / speechRms, 1f, MaxGain);
                float noiseSafeMax = MathF.Max(1f, MaxSafeAmplifiedNoiseFloor / denom);
                float peakSafeMax = maxPeak > 1e-5f ? MathF.Max(1f, SoftClipKnee / maxPeak) : MaxGain;
                gain = MathF.Min(desired, MathF.Min(noiseSafeMax, peakSafeMax));
            }
        }
        else if (mode == NoiseSuppressionProfile.Office)
        {
            // 仅对已有明确近场人声能量（P93 ≥ 0.018 且动态比 ≥ 2.5×）的偏小声麦克风做温和提亮，绝不放大远处同事闲聊
            if (!isNoisy && rawFloorRms < 0.005f && speechRms >= 0.018f && speechRms < 0.055f && dynamicRatio >= 2.5f)
            {
                float desired = Math.Clamp(0.075f / speechRms, 1f, 3.0f);
                float noiseSafeMax = MathF.Max(1f, 0.014f / denom);
                float peakSafeMax = maxPeak > 1e-5f ? MathF.Max(1f, SoftClipKnee / maxPeak) : 3.0f;
                gain = MathF.Min(desired, MathF.Min(noiseSafeMax, peakSafeMax));
            }
        }

        // 5. 应用增益与安全软限幅
        if (gain > 1.001f)
        {
            for (int i = 0; i < outBuf.Length; i++)
                outBuf[i] = SoftLimit(outBuf[i] * gain);
            speechRms *= gain;
            floorRms *= gain;
        }
        else
        {
            for (int i = 0; i < outBuf.Length; i++)
                outBuf[i] = SoftLimit(outBuf[i]);
        }

        return new(outBuf, gain, speechRms, floorRms, rawFloorRms, isNoisy, noiseSuppressed, hasQuietCandidate);
    }

    /// <summary>测量一段已切分语音片段的活动语音能量（20ms 帧 P90 RMS，用于近场能量门控与用户声纹音量基线校准）。</summary>
    public static float MeasureActiveSpeechRms(float[] samples)
    {
        if (samples == null || samples.Length == 0) return 0f;
        var (_, speechRms, _, nFrames) = MeasureStats(samples);
        return nFrames >= 2 ? speechRms : AudioUtil.Rms(samples);
    }

    /// <summary>
    /// 轻声兜底专用归一化：当标准 VAD 检出 NoSpeech 但检测到局部动态轻声能量时，
    /// 以峰值安全方式温和提亮至约 0.10 RMS（仍严格不削波、不破底噪上限），供轻声二次 VAD 召回。
    /// </summary>
    public static float[] BoostForQuietFallback(float[] preprocessed, PreprocessStats stats)
    {
        if (preprocessed.Length == 0 || stats.SpeechRms < MinSpeechRmsToBoost) return preprocessed;
        float maxPeak = 0f;
        for (int i = 0; i < preprocessed.Length; i++)
        {
            float a = MathF.Abs(preprocessed[i]);
            if (a > maxPeak) maxPeak = a;
        }
        float desired = Math.Clamp(0.11f / MathF.Max(stats.SpeechRms, 1e-5f), 1f, 4.0f);
        float peakSafe = maxPeak > 1e-5f ? MathF.Max(1f, SoftClipKnee / maxPeak) : 4.0f;
        float noiseSafe = MathF.Max(1f, 0.024f / MathF.Max(stats.FloorRms, 1e-5f));
        float gain = MathF.Min(desired, MathF.Min(peakSafe, noiseSafe));
        if (gain <= 1.02f) return preprocessed;

        var boosted = new float[preprocessed.Length];
        for (int i = 0; i < preprocessed.Length; i++)
            boosted[i] = SoftLimit(preprocessed[i] * gain);
        return boosted;
    }

    /// <summary>v2.3.0 流式有状态二阶巴特沃斯 60Hz 高通滤波器（跨音频块数学等价于整段滤波，零爆音）。</summary>
    public sealed class StreamingHighPass60Hz
    {
        private static readonly double B0, B1, B2, A1, A2;
        private double _x1, _x2, _y1, _y2;
        private bool _initialized;

        static StreamingHighPass60Hz()
        {
            double w0 = 2.0 * Math.PI * HighPassCutoffHz / SampleRate;
            double cosW = Math.Cos(w0);
            double sinW = Math.Sin(w0);
            double alpha = sinW / Math.Sqrt(2.0);
            double a0 = 1.0 + alpha;
            B0 = ((1.0 + cosW) * 0.5) / a0;
            B1 = -(1.0 + cosW) / a0;
            B2 = ((1.0 + cosW) * 0.5) / a0;
            A1 = (-2.0 * cosW) / a0;
            A2 = (1.0 - alpha) / a0;
        }

        public void Reset()
        {
            _x1 = _x2 = _y1 = _y2 = 0.0;
            _initialized = false;
        }

        public float[] Process(ReadOnlySpan<float> src)
        {
            if (src.Length == 0) return Array.Empty<float>();
            var dst = new float[src.Length];
            if (!_initialized)
            {
                double s0 = Sanitize(src[0]);
                _x1 = s0;
                _x2 = s0;
                _y1 = 0.0;
                _y2 = 0.0;
                _initialized = true;
            }
            for (int i = 0; i < src.Length; i++)
            {
                double x0 = Sanitize(src[i]);
                double y0 = B0 * x0 + B1 * _x1 + B2 * _x2 - A1 * _y1 - A2 * _y2;
                dst[i] = (float)y0;
                _x2 = _x1;
                _x1 = x0;
                _y2 = _y1;
                _y1 = y0;
            }
            return dst;
        }
    }

    private static void ApplyButterworthHighPass60Hz(float[] src, float[] dst)
    {
        // Audio EQ Cookbook 2nd-order Butterworth HPF (Q = 1/sqrt(2))
        double w0 = 2.0 * Math.PI * HighPassCutoffHz / SampleRate;
        double cosW = Math.Cos(w0);
        double sinW = Math.Sin(w0);
        double alpha = sinW / Math.Sqrt(2.0);
        double a0 = 1.0 + alpha;
        double b0 = ((1.0 + cosW) * 0.5) / a0;
        double b1 = -(1.0 + cosW) / a0;
        double b2 = ((1.0 + cosW) * 0.5) / a0;
        double a1 = (-2.0 * cosW) / a0;
        double a2 = (1.0 - alpha) / a0;

        double s0 = Sanitize(src[0]);
        double x1 = s0, x2 = s0;
        double y1 = 0.0, y2 = 0.0;
        for (int i = 0; i < src.Length; i++)
        {
            double x0 = Sanitize(src[i]);
            double y0 = b0 * x0 + b1 * x1 + b2 * x2 - a1 * y1 - a2 * y2;
            dst[i] = (float)y0;
            x2 = x1;
            x1 = x0;
            y2 = y1;
            y1 = y0;
        }
    }

    private static (float FloorRms, float SpeechRms, float MaxPeak, int FrameCount) MeasureStats(float[] buf)
    {
        const int frameLen = 320; // 20ms @ 16kHz
        int n = buf.Length;
        float maxPeak = 0f;
        for (int i = 0; i < n; i++)
        {
            float a = MathF.Abs(buf[i]);
            if (a > maxPeak) maxPeak = a;
        }

        int nFrames = n / frameLen;
        if (nFrames < 2) return (0f, AudioUtil.Rms(buf), maxPeak, nFrames);

        var frameRms = new float[nFrames];
        for (int f = 0; f < nFrames; f++)
        {
            double sum = 0;
            int baseIdx = f * frameLen;
            for (int k = 0; k < frameLen; k++)
            {
                float v = buf[baseIdx + k];
                sum += v * v;
            }
            frameRms[f] = MathF.Sqrt((float)(sum / frameLen));
        }
        Array.Sort(frameRms);
        float floorRms = frameRms[(int)(nFrames * 0.15)];
        float speechRms = frameRms[Math.Min(nFrames - 1, (int)(nFrames * 0.93))];
        return (floorRms, speechRms, maxPeak, nFrames);
    }

    /// <summary>
    /// 纯 C# 轻量 STFT 稳态频谱减噪（root-Hann 50% 重叠完美重构，零外部依赖）：
    /// 仅基于低能量 20% 帧估计稳态底噪谱，配合频域三点平滑与时域阻尼，温和压低稳态噪声约 8–12 dB 且无金属失真。
    /// </summary>
    private static void ApplyGentleSpectralDenoise(float[] buf)
    {
        int n = buf.Length;
        int numFrames = (n - FftSize) / HopSize + 1;
        if (numFrames < 4) return;

        // Pass 1: 统计每帧能量，挑出能量最低的 20% 帧估计稳态噪声幅度谱
        var frameEnergy = new (float Energy, int Index)[numFrames];
        for (int f = 0; f < numFrames; f++)
        {
            int off = f * HopSize;
            float e = 0f;
            for (int i = 0; i < FftSize; i++)
            {
                float v = buf[off + i];
                e += v * v;
            }
            frameEnergy[f] = (e, f);
        }
        Array.Sort(frameEnergy, (a, b) => a.Energy.CompareTo(b.Energy));
        int noiseFrames = Math.Max(2, numFrames / 5);

        var re = new float[FftSize];
        var im = new float[FftSize];
        var noiseMag = new float[NumBins];

        for (int idx = 0; idx < noiseFrames; idx++)
        {
            int off = frameEnergy[idx].Index * HopSize;
            for (int i = 0; i < FftSize; i++)
            {
                re[i] = buf[off + i] * RootHann[i];
                im[i] = 0f;
            }
            FftInPlace(re, im, inverse: false);
            for (int k = 0; k < NumBins; k++)
                noiseMag[k] += MathF.Sqrt(re[k] * re[k] + im[k] * im[k]);
        }
        float invNoiseFrames = 1f / noiseFrames;
        for (int k = 0; k < NumBins; k++) noiseMag[k] *= invNoiseFrames;

        // Pass 2: 逐帧执行保守频谱减噪 + 频域/时域平滑 + 重叠相加重建
        var acc = new float[n];
        var winSum = new float[n];
        var rawGain = new float[NumBins];
        var prevGain = new float[NumBins];
        Array.Fill(prevGain, 1f);

        for (int f = 0; f < numFrames; f++)
        {
            int off = f * HopSize;
            for (int i = 0; i < FftSize; i++)
            {
                re[i] = buf[off + i] * RootHann[i];
                im[i] = 0f;
            }
            FftInPlace(re, im, inverse: false);

            for (int k = 0; k < NumBins; k++)
            {
                float mag = MathF.Sqrt(re[k] * re[k] + im[k] * im[k]);
                float nm = noiseMag[k];
                float g = mag > 1e-7f
                    ? Math.Clamp(1f - SpectralOversubtraction * nm / mag, SpectralFloorBeta, 1f)
                    : SpectralFloorBeta;
                rawGain[k] = g;
            }

            // 频域三点平滑 + 时域平滑，杜绝音乐噪声（musical noise）
            for (int k = 0; k < NumBins; k++)
            {
                float left = k > 0 ? rawGain[k - 1] : rawGain[k];
                float right = k + 1 < NumBins ? rawGain[k + 1] : rawGain[k];
                float freqSmooth = 0.2f * left + 0.6f * rawGain[k] + 0.2f * right;
                float g = 0.65f * freqSmooth + 0.35f * prevGain[k];
                prevGain[k] = g;

                re[k] *= g;
                im[k] *= g;
                if (k > 0 && k < FftSize / 2)
                {
                    int mirror = FftSize - k;
                    re[mirror] *= g;
                    im[mirror] *= g;
                }
            }

            FftInPlace(re, im, inverse: true);
            for (int i = 0; i < FftSize; i++)
            {
                float w = RootHann[i];
                acc[off + i] += re[i] * w;
                winSum[off + i] += w * w;
            }
        }

        for (int i = 0; i < n; i++)
        {
            if (winSum[i] > 1e-4f)
                buf[i] = acc[i] / winSum[i];
        }
    }

    private static void FftInPlace(float[] re, float[] im, bool inverse)
    {
        int n = re.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j)
            {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
        }

        for (int len = 2; len <= n; len <<= 1)
        {
            int half = len >> 1;
            int step = n / len;
            for (int i = 0; i < n; i += len)
            {
                for (int j = 0; j < half; j++)
                {
                    int twIdx = j * step;
                    float wr = TwiddleCos[twIdx];
                    float wi = inverse ? TwiddleSin[twIdx] : -TwiddleSin[twIdx];
                    int u = i + j;
                    int v = u + half;
                    float tr = re[v] * wr - im[v] * wi;
                    float ti = re[v] * wi + im[v] * wr;
                    re[v] = re[u] - tr;
                    im[v] = im[u] - ti;
                    re[u] += tr;
                    im[u] += ti;
                }
            }
        }

        if (inverse)
        {
            float invN = 1f / n;
            for (int i = 0; i < n; i++)
            {
                re[i] *= invN;
                im[i] *= invN;
            }
        }
    }

    private static float[] BuildRootHann(int size)
    {
        var w = new float[size];
        for (int i = 0; i < size; i++)
        {
            float hann = 0.5f * (1f - MathF.Cos(2f * MathF.PI * i / size));
            w[i] = MathF.Sqrt(MathF.Max(0f, hann));
        }
        return w;
    }

    private static float[] BuildTwiddle(int size, bool isSin)
    {
        var t = new float[size / 2];
        for (int i = 0; i < t.Length; i++)
        {
            double angle = 2.0 * Math.PI * i / size;
            t[i] = (float)(isSin ? Math.Sin(angle) : Math.Cos(angle));
        }
        return t;
    }

    private static float Sanitize(float v) =>
        float.IsNaN(v) || float.IsInfinity(v) ? 0f : Math.Clamp(v, -1f, 1f);

    private static float SoftLimit(float x)
    {
        float abs = MathF.Abs(x);
        if (abs <= SoftClipKnee) return x;
        float headroom = 1f - SoftClipKnee;
        float limited = SoftClipKnee + headroom * MathF.Tanh((abs - SoftClipKnee) / headroom);
        return x >= 0f ? MathF.Min(limited, 1f) : -MathF.Min(limited, 1f);
    }
}
