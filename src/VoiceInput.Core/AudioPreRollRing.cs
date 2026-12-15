namespace VoiceInput.Core;

/// <summary>
/// P1-3 零分配定长环形音频预缓冲（纯内存，300ms 16kHz 仅占 19.2 KB，绝不写盘，遵守 HC-4）：
/// 解决保持麦克风常开模式下空闲期每秒 20 次小数组 GC 分配问题，并在清空/释放时物理擦零内存。
/// </summary>
public sealed class AudioPreRollRing
{
    private readonly float[] _ring;
    private readonly int _sampleRate;
    private int _writePos;
    private int _count;

    public int Capacity => _ring.Length;
    public int Count => _count;
    public double BufferedMs => _sampleRate > 0 ? _count * 1000.0 / _sampleRate : 0;

    public AudioPreRollRing(int sampleRate = 16000, int preRollMs = 300)
    {
        if (sampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(sampleRate));
        if (preRollMs <= 0) throw new ArgumentOutOfRangeException(nameof(preRollMs));
        _sampleRate = sampleRate;
        _ring = new float[Math.Max(1, (int)((long)sampleRate * preRollMs / 1000))];
    }

    /// <summary>向环形缓冲区写入音频块；若单次写入超过容量，仅保留最新 Capacity 个样本。</summary>
    public void Write(ReadOnlySpan<float> samples)
    {
        if (samples.IsEmpty) return;
        int cap = _ring.Length;
        if (samples.Length >= cap)
        {
            samples.Slice(samples.Length - cap, cap).CopyTo(_ring);
            _writePos = 0;
            _count = cap;
            return;
        }

        int firstPart = Math.Min(samples.Length, cap - _writePos);
        samples.Slice(0, firstPart).CopyTo(_ring.AsSpan(_writePos, firstPart));
        int remain = samples.Length - firstPart;
        if (remain > 0)
            samples.Slice(firstPart, remain).CopyTo(_ring.AsSpan(0, remain));

        _writePos = (_writePos + samples.Length) % cap;
        _count = Math.Min(cap, _count + samples.Length);
    }

    /// <summary>按时间先后顺序导出全部缓冲样本并立即擦零清空（防止上一段录音残留混入下一段）。</summary>
    public float[] DrainToArray()
    {
        if (_count == 0) return Array.Empty<float>();
        int cap = _ring.Length;
        var outArr = new float[_count];
        int start = (_writePos - _count + cap) % cap;
        int firstPart = Math.Min(_count, cap - start);
        Array.Copy(_ring, start, outArr, 0, firstPart);
        int remain = _count - firstPart;
        if (remain > 0)
            Array.Copy(_ring, 0, outArr, firstPart, remain);
        Clear();
        return outArr;
    }

    /// <summary>物理擦零环形缓冲区并复位游标（HC-4 内存不留音频残影）。</summary>
    public void Clear()
    {
        Array.Clear(_ring, 0, _ring.Length);
        _writePos = 0;
        _count = 0;
    }
}

/// <summary>P1-3 麦克风启动健康度与蓝牙/慢启动诊断快照（仅含设备名与数值耗时，不含任何音频/文本）。</summary>
public sealed record MicHealthSnapshot(
    string ActiveDevice,
    bool IsLikelyBluetooth,
    double LastOpenMs,
    double LastFirstFrameMs,
    int SlowColdStartCount,
    bool SuggestKeepMicOpen,
    string? AdviceMessage);

/// <summary>
/// P1-3 麦克风冷启动与蓝牙耳麦适配监测器（纯逻辑可单测）：
/// 自动识别蓝牙 HFP/Hands-Free 设备特征及实测冷启动超时（打开 ≥120ms 或首帧到达 ≥160ms），
/// 为设置页提供精准的非打扰式“开启保持常开防吞字”建议。
/// </summary>
public sealed class MicHealthMonitor
{
    public const double SlowOpenThresholdMs = 120.0;
    public const double SlowFirstFrameThresholdMs = 160.0;
    public const double SevereFirstFrameThresholdMs = 220.0;

    private static readonly string[] BluetoothMarkers =
    {
        "hands-free", "bluetooth", "蓝牙", "hfp", "ag audio",
        "airpods", "freebuds", "earbuds", "galaxy buds",
        "wh-1000", "wf-1000", "bose", "jabra", "plantronics", "poly ", "shokz",
    };

    private readonly object _gate = new();
    private string _activeDevice = "default";
    private double _lastOpenMs;
    private double _lastFirstFrameMs;
    private int _slowColdStarts;
    private bool _lastStartWasCold;

    public static bool IsLikelyBluetoothDevice(string? deviceName)
    {
        if (string.IsNullOrWhiteSpace(deviceName)) return false;
        var lower = deviceName.ToLowerInvariant();
        foreach (var marker in BluetoothMarkers)
            if (lower.Contains(marker, StringComparison.Ordinal)) return true;
        return false;
    }

    public void UpdateDevice(string? resolvedDeviceName)
    {
        lock (_gate)
        {
            var next = string.IsNullOrWhiteSpace(resolvedDeviceName) ? "default" : resolvedDeviceName.Trim();
            if (!string.Equals(_activeDevice, next, StringComparison.OrdinalIgnoreCase))
            {
                _activeDevice = next;
                _lastOpenMs = 0;
                _lastFirstFrameMs = 0;
                _slowColdStarts = 0;
            }
        }
    }

    public void RecordStart(string? resolvedDeviceName, double openMs, bool coldStart)
    {
        lock (_gate)
        {
            if (!string.IsNullOrWhiteSpace(resolvedDeviceName)) _activeDevice = resolvedDeviceName.Trim();
            _lastOpenMs = Math.Max(0, openMs);
            _lastStartWasCold = coldStart;
            if (coldStart && openMs >= SlowOpenThresholdMs) _slowColdStarts++;
        }
    }

    public void RecordFirstFrame(double elapsedFromStartMs)
    {
        lock (_gate)
        {
            _lastFirstFrameMs = Math.Max(0, elapsedFromStartMs);
            if (_lastStartWasCold && elapsedFromStartMs >= SlowFirstFrameThresholdMs && _lastOpenMs < SlowOpenThresholdMs)
                _slowColdStarts++;
        }
    }

    public MicHealthSnapshot Snapshot(bool keepMicOpen)
    {
        lock (_gate)
        {
            bool bt = IsLikelyBluetoothDevice(_activeDevice);
            bool suggest = !keepMicOpen && (bt || _slowColdStarts >= 2 || _lastFirstFrameMs >= SevereFirstFrameThresholdMs);
            string? advice = null;
            if (suggest)
            {
                if (bt)
                {
                    advice = _lastFirstFrameMs >= SlowFirstFrameThresholdMs
                        ? $"检测到蓝牙耳麦（首帧延迟约 {_lastFirstFrameMs:F0}ms），建议开启“保持麦克风常开”以启用 300ms 防吞字缓冲。"
                        : "检测到当前可能使用蓝牙耳麦，蓝牙冷启动容易吞掉开头第一个字，建议开启“保持麦克风常开”。";
                }
                else
                {
                    double showMs = Math.Max(_lastFirstFrameMs, _lastOpenMs);
                    advice = $"检测到当前麦克风冷启动偏慢（约 {showMs:F0}ms），建议开启“保持麦克风常开”启用 300ms 预录防吞字。";
                }
            }
            return new MicHealthSnapshot(_activeDevice, bt, _lastOpenMs, _lastFirstFrameMs, _slowColdStarts, suggest, advice);
        }
    }
}
