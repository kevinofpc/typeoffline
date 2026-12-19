using System.Diagnostics;
using VoiceInput.Text;

namespace VoiceInput.Core;

public sealed partial class StreamingLiveSession
{
    /// <summary>在当前未定稿区间寻找语义句末停顿或长气口安全切点（与 v1.9.0 轻声/嘈杂预处理同源）。</summary>
    internal int FindUtteranceCut(float[] region, double minSeconds, double pauseSeconds, double longBreathSeconds, bool requireEndAligned = false)
    {
        int minSamples = (int)(minSeconds * 16000);
        int maxSamples = (int)(HardMaxSegmentSeconds * 16000);
        int pauseSamples = (int)(pauseSeconds * 16000);
        int vadPad = (int)(_pipeline.Vad.PaddingSeconds * 16000);

        AudioPreprocessor.PreprocessStats preStats = default;
        float[] vadRegion = region;
        float? vadThreshold = null;
        float? vadMinSpeech = null;
        var mode = _pipeline.NoiseSuppression;
        if (_pipeline.AudioPreprocessEnabled)
        {
            preStats = AudioPreprocessor.ProcessWithStats(region, mode, _pipeline.Denoiser);
            vadRegion = preStats.Output;
            (vadThreshold, vadMinSpeech) = mode switch
            {
                NoiseSuppressionProfile.Quiet => (preStats.IsNoisy ? 0.55f : 0.45f, (float?)null),
                NoiseSuppressionProfile.Strong => (preStats.IsNoisy ? 0.72f : 0.66f, 0.22f),
                _ => (preStats.IsNoisy ? 0.62f : 0.54f, (float?)null),
            };
        }
        var spans = _pipeline.Vad.Detect(vadRegion, vadThreshold, vadMinSpeech);
        if (_pipeline.AudioPreprocessEnabled && mode == NoiseSuppressionProfile.Quiet && spans.Count == 0 && preStats.HasQuietSpeechCandidate)
        {
            var boosted = AudioPreprocessor.BoostForQuietFallback(vadRegion, preStats);
            spans = _pipeline.Vad.Detect(boosted, thresholdOverride: 0.28f, minSpeechOverride: 0.10f);
        }

        // 1) 优先取句间自然停顿（含真实双向 padding 还原）；若第一轨已出字（requireEndAligned），跳过中段早切以防孤立后半段初稿
        if (!requireEndAligned)
        {
            int best = 0;
            for (int i = 0; i + 1 < spans.Count; i++)
            {
                int gapStart = spans[i].End, gapEnd = spans[i + 1].Start;
                int trueGap = (gapEnd - gapStart) + 2 * vadPad;
                int mid = (gapStart + gapEnd) / 2;
                if (gapStart >= minSamples && mid <= maxSamples && trueGap >= pauseSamples)
                    best = mid;
            }
            if (best > 0) return best;
        }

        // 2) 末尾静音达到停顿阈值：刚说完一小句，对齐末尾完整提交
        if (spans.Count > 0)
        {
            int lastEnd = spans[^1].End;
            int trueTrail = (region.Length - lastEnd) + vadPad;
            if (lastEnd >= minSamples / 2 && lastEnd <= maxSamples && trueTrail >= pauseSamples)
                return requireEndAligned ? region.Length : Math.Min(region.Length, lastEnd + Math.Min(1600, (region.Length - lastEnd) / 2));
        }
        else if (region.Length >= maxSamples && !preStats.HasQuietSpeechCandidate)
        {
            // 一整段纯静音，直接推进游标跳过
            return region.Length;
        }

        // 3) 连续长气口不停顿：找最安静的短停顿切分（仅在未对齐约束或已超长时触发）
        if (!requireEndAligned && region.Length >= (int)(longBreathSeconds * 16000))
        {
            var pause = IncrementalSession.LongestPause(region, minSamples, Math.Min(maxSamples, region.Length - 4800));
            if (pause.Length >= (int)(0.15 * 16000))
                return pause.Start + pause.Length / 2;
        }

        // 4) 硬上限保底：在上限处切分（requireEndAligned 时完整覆盖当前缓冲防双写）
        if (region.Length > maxSamples)
        {
            if (requireEndAligned) return region.Length;
            int search = Math.Min(maxSamples / 2, (int)(_pipeline.Vad.CutSearchSeconds * 16000));
            return VadSegmenter.QuietestPoint(region, maxSamples - search, maxSamples);
        }

        return 0;
    }

    /// <summary>
    /// v2.1.1 实时流式声学防护器（零外部依赖，&lt; 0.2ms / 200ms 音频块）：
    /// 1) 连续有状态二阶巴特沃斯 60Hz 高通滤波（实时滤除 50Hz 工频与空调轰鸣，块间无缝无爆音）；
    /// 2) 10 秒滑动底噪分位估计（P10/P15/P90），实时判定高底噪环境并自动静默裸奔第一轨，守护抗噪识别质量。
    /// </summary>
    internal sealed class StreamingAudioGuard
    {
        private const int FrameSize = 320; // 20ms @ 16kHz
        private const int HistoryCapacity = 500; // 10.0s 滑动窗：连续说话数秒也不会把安静底噪挤出窗口造成误判

        private readonly double _b0, _b1, _b2, _a1, _a2;
        private double _x1, _x2, _y1, _y2;
        private bool _initialized;

        private readonly float[] _frameRmsHistory = new float[HistoryCapacity];
        private int _historyCount;
        private int _historyCursor;
        private int _quietStreakFrames;

        public float NoiseFloorRms { get; private set; }
        public bool IsNoisyEnvironment { get; private set; }

        public StreamingAudioGuard()
        {
            double omega = 2.0 * Math.PI * AudioPreprocessor.HighPassCutoffHz / AudioPreprocessor.SampleRate;
            double sn = Math.Sin(omega);
            double cs = Math.Cos(omega);
            double alpha = sn / Math.Sqrt(2.0);
            double a0 = 1.0 + alpha;
            _b0 = (1.0 + cs) / 2.0 / a0;
            _b1 = -(1.0 + cs) / a0;
            _b2 = (1.0 + cs) / 2.0 / a0;
            _a1 = -2.0 * cs / a0;
            _a2 = (1.0 - alpha) / a0;
        }

        public float[] ProcessChunk(float[] input, out float peakFrameRms)
        {
            peakFrameRms = 0f;
            if (input.Length == 0) return input;

            var output = new float[input.Length];
            for (int i = 0; i < input.Length; i++)
            {
                float raw = input[i];
                double x = float.IsFinite(raw) ? raw : 0.0;
                if (!_initialized)
                {
                    _x1 = x; _x2 = x; _y1 = 0.0; _y2 = 0.0;
                    _initialized = true;
                }
                double y = _b0 * x + _b1 * _x1 + _b2 * _x2 - _a1 * _y1 - _a2 * _y2;
                _x2 = _x1; _x1 = x;
                _y2 = _y1; _y1 = y;
                output[i] = (float)Math.Clamp(y, -1.0, 1.0);
            }

            // 按 20ms 帧统计能量并更新滑动底噪估计（P15）
            for (int off = 0; off + FrameSize <= output.Length; off += FrameSize)
            {
                double sumSq = 0;
                for (int k = 0; k < FrameSize; k++)
                {
                    float v = output[off + k];
                    sumSq += (double)v * v;
                }
                float rms = (float)Math.Sqrt(sumSq / FrameSize);
                if (rms > peakFrameRms) peakFrameRms = rms;

                _frameRmsHistory[_historyCursor] = rms;
                _historyCursor = (_historyCursor + 1) % HistoryCapacity;
                if (_historyCount < HistoryCapacity) _historyCount++;
            }

            if (_historyCount >= 15)
            {
                var copy = new float[_historyCount];
                Array.Copy(_frameRmsHistory, 0, copy, 0, _historyCount);
                Array.Sort(copy);
                float p10 = copy[(int)(_historyCount * 0.10)];
                float p15 = copy[(int)(_historyCount * 0.15)];
                float p90 = copy[(int)(_historyCount * 0.90)];
                NoiseFloorRms = _historyCount >= 40 ? p10 : p15;

                // 条件 1（300ms 极速检出平稳底噪）：底噪偏高且动态比 < 1.9（区分平稳环境噪 vs 开口即说的干净人声）
                bool flatSteadyNoise = p15 >= 0.012f && (p90 / MathF.Max(p15, 1e-5f)) < 1.9f;
                // 条件 2（800ms 跨音节底噪判定）：跨越多个音节间隙后 P10 仍居高不下，确认处于强噪环境
                bool sustainedHighFloor = _historyCount >= 40 && p10 >= 0.014f;

                if (flatSteadyNoise || sustainedHighFloor)
                {
                    IsNoisyEnvironment = true;
                    _quietStreakFrames = 0;
                }
                else if (IsNoisyEnvironment && NoiseFloorRms < AudioPreprocessor.NoisyFloorThreshold * 0.65f)
                {
                    _quietStreakFrames += Math.Max(1, output.Length / FrameSize);
                    if (_quietStreakFrames >= 100) // 连续 2 秒低底噪才解除嘈杂锁定
                        IsNoisyEnvironment = false;
                }
            }
            return output;
        }
    }

    private string BuildRunningContext()
    {
        if (!_enableContext) return "";
        string initial = Volatile.Read(ref _initialUiaContext);
        if (_sessionMemory != null)
            return _sessionMemory.ComposeContext(initial, _anchorTarget.ProcessName, LlamaTextPolisher.MaxPolisherContextChars);
        return SessionContextMemory.TrimContext(
            string.IsNullOrEmpty(_totalCommittedText) ? initial : initial + " " + _totalCommittedText,
            LlamaTextPolisher.MaxPolisherContextChars);
    }

    private bool IsSameTargetWindow(StreamingTargetSnapshot cur) =>
        cur.WindowHandle != 0 &&
        cur.WindowHandle == _anchorTarget.WindowHandle &&
        cur.ProcessId == _anchorTarget.ProcessId;

    private void AppendSamples(float[] fresh)
    {
        if (_receivedSamples + fresh.Length > _buf.Length)
            Array.Resize(ref _buf, Math.Max(_buf.Length * 2, _receivedSamples + fresh.Length));
        Array.Copy(fresh, 0, _buf, _receivedSamples, fresh.Length);
        _receivedSamples += fresh.Length;
    }

    /// <summary>用户停止免按录音后调用：收口最后一段音频并执行最终校准，返回整场汇总结果。</summary>
    public StreamingSessionResult Finish(float[] fullAudio, CancellationToken ct = default)
    {
        _cts.Cancel();
        if (_thread.IsAlive) _thread.Join();
        _streamingPreview?.End();

        // 把完整录音补齐到内部缓冲区（确保收口不漏最后几百毫秒）
        if (fullAudio.Length > _receivedSamples)
        {
            if (fullAudio.Length > _buf.Length) Array.Resize(ref _buf, fullAudio.Length);
            Array.Copy(fullAudio, _receivedSamples, _buf, _receivedSamples, fullAudio.Length - _receivedSamples);
            _receivedSamples = fullAudio.Length;
        }

        string remainder = "";
        int tailSamples = fullAudio.Length - _utteranceStartSample;
        if (!ct.IsCancellationRequested && (tailSamples > 800 || _currentSentenceEmitted.Length > 0))
        {
            // 若录音未超过 50ms 音频却有第一轨输出，仍用完整段兜底
            if (fullAudio.Length > _utteranceStartSample)
                remainder = CommitCalibratedSegment(fullAudio.Length, isFinalFlush: true, ct);
        }

        string finalAll = JoinParts(_finalParts);
        string rawAll = JoinParts(_rawParts);
        string ruleAll = JoinParts(_ruleParts);

        return new StreamingSessionResult
        {
            Status = finalAll.Length == 0 ? RecognitionStatus.NoSpeech : RecognitionStatus.Ok,
            TrackUsed = _track,
            RawText = rawAll,
            RuleDraftText = ruleAll,
            FinalText = finalAll,
            UnemittedRemainder = remainder,
            AnyEmittedLive = _anyEmittedLive,
            SegmentsCommitted = _segmentsCommitted,
            Track1DeltasEmitted = _track1Deltas,
            CorrectionsApplied = _correctionsApplied,
            CorrectionsSkippedBySafety = _correctionsSkipped,
            AudioSeconds = fullAudio.Length / 16000.0,
            AsrMs = _totalAsrMs,
            PolishMs = _totalPolishMs,
        };
    }

    private string JoinParts(List<string> parts)
    {
        if (parts.Count == 0) return "";
        string acc = parts[0];
        for (int i = 1; i < parts.Count; i++)
            acc += StreamingDiffPlanner.FormatNextSegmentJoin(acc, parts[i], _punctMode, _scene);
        return acc;
    }

    public void Cancel()
    {
        _cts.Cancel();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        if (_thread.IsAlive && Thread.CurrentThread != _thread) _thread.Join(2000);
        _streamingPreview?.End();
        try { _onlineDenoiser?.Dispose(); }
        catch (Exception ex) { Log.Debug($"StreamingLiveSession denoiser dispose: {ex.GetType().Name}"); }
        _onlineDenoiser = null;
        _cts.Dispose();
    }
}
