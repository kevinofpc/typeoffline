using System.Diagnostics;
using Microsoft.Win32;
using NAudio.Wave;
using VoiceInput.Core;

namespace VoiceInput.Platform;

public enum MicStatus { Ok, NoDevice, PrivacyDenied, OpenFailed }

/// <summary>
/// 录音（FR-05、FR-06、FR-08、P1-3）：NAudio WaveIn 采集 16kHz、单声道、16-bit。
/// <list type="bullet">
/// <item>默认用系统默认麦克风（WAVE_MAPPER，会自动跟随系统默认设备）；指定设备拔掉后自动切回默认设备。</item>
/// <item>keepMicOpen = true 时程序运行期间保持打开，采用零分配定长环形缓冲（AudioPreRollRing，300ms / 19.2KB），避免开头的字被吞且不写磁盘（HC-4）；</item>
/// <item>自动监测冷启动打开耗时与首帧到达延迟、检测蓝牙耳麦与休眠断流假活并自动重建采集流。</item>
/// </list>
/// </summary>
public sealed class MicrophoneCapture : IAudioCaptureSource, IDisposable
{
    public const int SampleRate = 16000;
    public const int PreRollMs = 300;
    private static readonly TimeSpan StaleStreamTimeout = TimeSpan.FromSeconds(1.5);

    private readonly object _gate = new();
    private WasapiMicCapture? _wasapi;
    private WaveInEvent? _wave;
    private bool _preferWasapi = true;
    private string _captureBackend = "";
    private bool _recording;
    private bool _keepOpen;
    private bool _disposed;
    private string _device = "default";
    private string _resolvedDeviceName = "default";
    private readonly AudioBuffer _buffer = new();
    private readonly AudioPreRollRing _preRoll = new(SampleRate, PreRollMs);
    private readonly MicHealthMonitor _health = new();
    private long _openedTicks;
    private long _lastDataTicks;
    private long _recordStartTicks;
    private bool _gotFirstFrame;
    private Exception? _lastError;

    /// <summary>每块音频（约 20–50ms）到达时触发：电平 0–1 与样本（用于音量条和实时预览）。</summary>
    public event Action<float, float[]>? Data;
    /// <summary>录音中设备出错（例如拔掉耳麦）。</summary>
    public event Action<Exception>? DeviceError;

    public bool IsRecording { get { lock (_gate) return _recording; } }
    /// <summary>当前生效的底层录音后端（WASAPI-Communications / WASAPI / WinMM）。</summary>
    public string CaptureBackend { get { lock (_gate) return _captureBackend; } }
    /// <summary>是否优先启用 Windows WASAPI 语音通信管线（默认 true；失败自动回退 WinMM）。</summary>
    public bool PreferWasapi { get { lock (_gate) return _preferWasapi; } set { lock (_gate) _preferWasapi = value; } }
    public MicHealthSnapshot GetHealthSnapshot() { lock (_gate) return _health.Snapshot(_keepOpen); }

    /// <summary>所有录音设备名称（优先返回 WASAPI 完整设备名，避免 WinMM 31 字符截断）。</summary>
    public static List<string> ListDevices()
    {
        var wasapiList = WasapiMicCapture.TryListDevices();
        if (wasapiList.Count > 0) return wasapiList;
        var list = new List<string>();
        try
        {
            for (int i = 0; i < WaveInEvent.DeviceCount; i++) list.Add(WaveInEvent.GetCapabilities(i).ProductName);
        }
        catch (Exception e) { Log.Warn($"枚举录音设备失败: {e.GetType().Name}"); }
        return list;
    }

    /// <summary>FR-08 检查麦克风：有没有设备、是否被 Windows 隐私设置禁止桌面应用访问。</summary>
    public static MicStatus Check()
    {
        if (IsPrivacyDenied()) return MicStatus.PrivacyDenied;
        try
        {
            if (WaveInEvent.DeviceCount > 0) return MicStatus.Ok;
            if (WasapiMicCapture.TryListDevices().Count > 0) return MicStatus.Ok;
            return MicStatus.NoDevice;
        }
        catch { return MicStatus.NoDevice; }
    }

    /// <summary>
    /// 读取 Windows“隐私 → 麦克风”设置：总开关（ConsentStore\microphone）和“允许桌面应用访问”（NonPackaged）。
    /// 组策略或 IT 在 HKLM 下的设置同样生效。
    /// </summary>
    public static bool IsPrivacyDenied()
    {
        const string key = @"SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone";
        try
        {
            foreach (var root in new[] { Registry.CurrentUser, Registry.LocalMachine })
            {
                using var k = root.OpenSubKey(key);
                if (string.Equals(k?.GetValue("Value") as string, "Deny", StringComparison.OrdinalIgnoreCase)) return true;
                using var np = root.OpenSubKey(key + @"\NonPackaged");
                if (string.Equals(np?.GetValue("Value") as string, "Deny", StringComparison.OrdinalIgnoreCase)) return true;
            }
        }
        catch (Exception ex) { Log.Debug($"Microphone.IsPrivacyDenied registry check skipped: {ex.GetType().Name}"); }
        return false;
    }

    /// <summary>应用设置：设备名与是否保持打开。</summary>
    public void Configure(string device, bool keepOpen)
    {
        WasapiMicCapture? oldWasapi = null;
        WaveInEvent? oldWave = null;
        bool shouldOpenAfter = false;
        lock (_gate)
        {
            if (_disposed) return;
            var norm = string.IsNullOrWhiteSpace(device) ? "default" : device;
            bool changed = norm != _device || keepOpen != _keepOpen;
            _device = norm;
            _keepOpen = keepOpen;
            _resolvedDeviceName = ResolveEffectiveDeviceName(norm);
            _health.UpdateDevice(_resolvedDeviceName);
            if (!changed) return;
            if (!_recording)
            {
                DetachDevicesUnlocked(out oldWasapi, out oldWave);
                shouldOpenAfter = _keepOpen;
            }
        }
        DisposeDetachedDevices(oldWasapi, oldWave);
        if (shouldOpenAfter)
        {
            lock (_gate)
            {
                if (!_disposed && _keepOpen && !_recording && !HasOpenDeviceUnlocked)
                {
                    try { OpenDeviceUnlocked(); } catch (Exception e) { Log.Warn($"保持麦克风打开失败: {e.Message}"); }
                }
            }
        }
    }

    private bool HasOpenDeviceUnlocked => _wasapi != null || _wave != null;

    private static string ResolveEffectiveDeviceName(string configured)
    {
        if (!string.Equals(configured, "default", StringComparison.OrdinalIgnoreCase)) return configured;
        var list = ListDevices();
        return list.Count > 0 ? list[0] : "default";
    }

    private int ResolveWinMmDeviceNumber()
    {
        if (_device == "default") return -1;
        var winmmList = new List<string>();
        try { for (int i = 0; i < WaveInEvent.DeviceCount; i++) winmmList.Add(WaveInEvent.GetCapabilities(i).ProductName); }
        catch (Exception ex) { Log.Debug($"Microphone.ResolveWinMmDeviceNumber enum failed: {ex.GetType().Name}"); }
        int idx = winmmList.FindIndex(n => string.Equals(n, _device, StringComparison.OrdinalIgnoreCase));
        if (idx < 0)
            idx = winmmList.FindIndex(n => !string.IsNullOrEmpty(n) && (_device.StartsWith(n, StringComparison.OrdinalIgnoreCase) || n.StartsWith(_device, StringComparison.OrdinalIgnoreCase)));
        if (idx < 0)
        {
            Log.Info("指定的麦克风不存在（可能已拔出），改用系统默认设备");
            return -1;
        }
        return idx;
    }

    private void OpenDeviceUnlocked()
    {
        if (HasOpenDeviceUnlocked) return;
        // 1) 优先尝试 Windows WASAPI 语音通信管线（唤醒笔记本硬件波束成形、硬件 AEC 回声消除与驱动降噪）
        if (_preferWasapi)
        {
            WasapiMicCapture? wasapi = null;
            try
            {
                wasapi = new WasapiMicCapture(_device, OnSamplesArrived, OnWasapiError);
                wasapi.Start();
                _wasapi = wasapi;
                _captureBackend = wasapi.CommunicationsCategoryApplied ? "WASAPI-Communications" : "WASAPI";
                if (!string.IsNullOrWhiteSpace(wasapi.ResolvedDeviceName))
                    _resolvedDeviceName = wasapi.ResolvedDeviceName;
                _openedTicks = Stopwatch.GetTimestamp();
                _lastDataTicks = 0;
                return;
            }
            catch (Exception ex)
            {
                Log.Warn($"WASAPI 语音通信采集不可用，自动回退 WinMM: {ex.GetType().Name}");
                try { wasapi?.Dispose(); }
                catch (Exception ex2) { Log.Debug($"Microphone WASAPI fallback dispose: {ex2.GetType().Name}"); }
            }
        }

        // 2) 兜底：WinMM WaveInEvent（兼容全部传统声卡与虚拟设备）
        var prevCtx = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try { OpenWinMmDeviceCoreUnlocked(); }
        finally { SynchronizationContext.SetSynchronizationContext(prevCtx); }
    }

    private void OpenWinMmDeviceCoreUnlocked()
    {
        var w = new WaveInEvent
        {
            DeviceNumber = ResolveWinMmDeviceNumber(),
            WaveFormat = new WaveFormat(SampleRate, 16, 1),
            BufferMilliseconds = 50,
            NumberOfBuffers = 4,
        };
        w.DataAvailable += OnData;
        w.RecordingStopped += OnStopped;
        try
        {
            w.StartRecording();
        }
        catch
        {
            w.Dispose();
            if (_device != "default")
            {
                w = new WaveInEvent { DeviceNumber = -1, WaveFormat = new WaveFormat(SampleRate, 16, 1), BufferMilliseconds = 50, NumberOfBuffers = 4 };
                w.DataAvailable += OnData;
                w.RecordingStopped += OnStopped;
                w.StartRecording();
            }
            else throw;
        }
        _wave = w;
        _captureBackend = "WinMM";
        _openedTicks = Stopwatch.GetTimestamp();
        _lastDataTicks = 0;
    }

    private void DetachDevicesUnlocked(out WasapiMicCapture? oldWasapi, out WaveInEvent? oldWave)
    {
        oldWasapi = _wasapi;
        oldWave = _wave;
        _wasapi = null;
        _wave = null;
        _openedTicks = 0;
        _lastDataTicks = 0;
        _preRoll.Clear();
    }

    private void DisposeDetachedDevices(WasapiMicCapture? wasapi, WaveInEvent? wave)
    {
        if (wasapi != null)
        {
            try { wasapi.Dispose(); }
            catch (Exception ex) { Log.Debug($"Microphone detached WASAPI dispose: {ex.GetType().Name}"); }
        }
        if (wave != null)
        {
            wave.DataAvailable -= OnData;
            wave.RecordingStopped -= OnStopped;
            try { wave.StopRecording(); }
            catch (Exception ex) { Log.Debug($"Microphone detached WinMM stop: {ex.GetType().Name}"); }
            try { wave.Dispose(); }
            catch (Exception ex) { Log.Debug($"Microphone detached WinMM dispose: {ex.GetType().Name}"); }
        }
    }

    /// <summary>开始录音。返回错误状态（OK 表示已开始）。</summary>
    /// <summary>录音批次号：每次开始录音加一，用于边说边识别时确认读到的是同一次录音。</summary>
    public int Generation { get { lock (_gate) return _generation; } }
    private int _generation;

    /// <summary>
    /// 边说边识别：读取本次录音从样本位置 from 开始的新音频。
    /// 录音已结束或已开始下一次录音（批次号不同）时返回 null。
    /// </summary>
    public float[]? ReadFrom(int generation, int from)
    {
        lock (_gate)
        {
            if (generation != _generation || !_recording) return null;
            return _buffer.CopyFrom(from);
        }
    }

    public MicStatus Start()
    {
        var st = Check();
        if (st != MicStatus.Ok) return st;

        // 若常开流假活超时，先在锁外安全释放旧设备再重建
        WasapiMicCapture? staleWasapi = null;
        WaveInEvent? staleWave = null;
        lock (_gate)
        {
            if (_disposed) return MicStatus.OpenFailed;
            if (HasOpenDeviceUnlocked && _keepOpen)
            {
                long refTick = _lastDataTicks != 0 ? _lastDataTicks : _openedTicks;
                if (refTick != 0 && Stopwatch.GetElapsedTime(refTick) > StaleStreamTimeout)
                {
                    Log.Warn("常开麦克风流已超时无数据（疑似蓝牙休眠或设备切流），自动重建采集器");
                    DetachDevicesUnlocked(out staleWasapi, out staleWave);
                }
            }
        }
        DisposeDetachedDevices(staleWasapi, staleWave);

        WasapiMicCapture? failWasapi = null;
        WaveInEvent? failWave = null;
        lock (_gate)
        {
            if (_disposed) return MicStatus.OpenFailed;
            _generation++;
            _buffer.Clear();
            _lastError = null;
            _resolvedDeviceName = ResolveEffectiveDeviceName(_device);
            try
            {
                bool coldStart = !HasOpenDeviceUnlocked;
                var swOpen = Stopwatch.StartNew();
                if (coldStart)
                {
                    OpenDeviceUnlocked();
                }
                else if (_keepOpen)
                {
                    var pre = _preRoll.DrainToArray();
                    if (pre.Length > 0) _buffer.Append(pre);
                }
                swOpen.Stop();
                _preRoll.Clear();
                _recordStartTicks = Stopwatch.GetTimestamp();
                _gotFirstFrame = false;
                _health.RecordStart(_resolvedDeviceName, swOpen.Elapsed.TotalMilliseconds, coldStart);
                if (coldStart && swOpen.Elapsed.TotalMilliseconds >= MicHealthMonitor.SlowOpenThresholdMs)
                    Log.Info($"麦克风冷启动偏慢: open={swOpen.Elapsed.TotalMilliseconds:F0}ms backend={_captureBackend}");
                _recording = true;
                return MicStatus.Ok;
            }
            catch (Exception e)
            {
                Log.Error("打开麦克风失败", e);
                DetachDevicesUnlocked(out failWasapi, out failWave);
            }
        }
        DisposeDetachedDevices(failWasapi, failWave);
        return MicStatus.OpenFailed;
    }

    /// <summary>松开快捷键后再多录的时长，避免最后一个字的尾音被截掉。</summary>
    public const int TailMs = 100;

    /// <summary>结束录音，返回本次音频（16kHz float）。不要在 UI 线程调用（会等待设备把缓冲区交回）。</summary>
    public float[] Stop(bool keepTail = true) => Stop(keepTail ? TailMs : 0);

    /// <summary>v2.3.0 支持动态尾静音收口（录音期流式 VAD 确认已有 ≥120ms 尾静音时传 0ms，瞬间结束零盲等）。</summary>
    public float[] Stop(int tailMs)
    {
        int clampedTail = Math.Clamp(tailMs, 0, 250);
        if (clampedTail > 0) Thread.Sleep(clampedTail);
        WasapiMicCapture? wasapi = null;
        WaveInEvent? w = null;
        lock (_gate)
        {
            if (!_recording) return Array.Empty<float>();
            if (_keepOpen)
            {
                _recording = false;
                return _buffer.ToArray();
            }
            wasapi = _wasapi;
            _wasapi = null;
            w = _wave;
            _wave = null;
        }
        if (wasapi != null)
        {
            try { wasapi.Stop(600); }
            catch (Exception ex) { Log.Debug($"Microphone WASAPI stop cleanup: {ex.GetType().Name}"); }
            try { wasapi.Dispose(); }
            catch (Exception ex) { Log.Debug($"Microphone WASAPI dispose cleanup: {ex.GetType().Name}"); }
        }
        if (w != null)
        {
            // 先停止设备并等待驱动交回尚未填满的缓冲区（它们仍会触发 DataAvailable），再释放
            using var done = new ManualResetEventSlim();
            EventHandler<StoppedEventArgs> h = (_, _) => done.Set();
            w.RecordingStopped += h;
            try { w.StopRecording(); } catch { done.Set(); }
            done.Wait(500);
            w.DataAvailable -= OnData;
            w.RecordingStopped -= OnStopped;
            w.RecordingStopped -= h;
            try { w.Dispose(); }
            catch (Exception ex) { Log.Debug($"Microphone WinMM dispose cleanup: {ex.GetType().Name}"); }
        }
        lock (_gate)
        {
            _recording = false;
            return _buffer.ToArray();
        }
    }

    /// <summary>当前已录到的秒数。</summary>
    public double RecordedSeconds => _buffer.Seconds;

    /// <summary>录音是否出过错（例如中途拔出设备）。</summary>
    public Exception? LastError => _lastError;

    /// <summary>取消录音并丢弃数据。</summary>
    public void Cancel()
    {
        Stop(keepTail: false);
        lock (_gate) _generation++;
        _buffer.Clear();
    }

    private void OnData(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded <= 0) return;
        OnSamplesArrived(AudioUtil.Pcm16ToFloat(e.Buffer, 0, e.BytesRecorded));
    }

    private void OnSamplesArrived(float[] samples)
    {
        if (samples.Length == 0) return;
        long nowTicks = Stopwatch.GetTimestamp();
        bool rec;
        double firstFrameMs = -1;
        lock (_gate)
        {
            if (_disposed) return;
            _lastDataTicks = nowTicks;
            rec = _recording;
            if (rec)
            {
                _buffer.Append(samples);
                if (!_gotFirstFrame && _recordStartTicks != 0)
                {
                    _gotFirstFrame = true;
                    firstFrameMs = Stopwatch.GetElapsedTime(_recordStartTicks, nowTicks).TotalMilliseconds;
                    _health.RecordFirstFrame(firstFrameMs);
                }
            }
            else if (_keepOpen)
            {
                _preRoll.Write(samples);
            }
        }
        if (firstFrameMs >= MicHealthMonitor.SlowFirstFrameThresholdMs)
            Log.Info($"麦克风首帧延迟偏高: firstFrame={firstFrameMs:F0}ms backend={_captureBackend}");
        if (rec)
        {
            try { Data?.Invoke(AudioUtil.Rms(samples), samples); } catch (Exception ex) { Log.Error("音频回调出错", ex); }
        }
    }

    private void OnWasapiError(Exception ex)
    {
        Log.Warn($"WASAPI 录音设备出错（可能已拔出或切流）: {ex.GetType().Name}");
        WasapiMicCapture? oldWasapi;
        bool shouldReconnect;
        lock (_gate)
        {
            _lastError = ex;
            oldWasapi = _wasapi;
            _wasapi = null;
            _openedTicks = 0;
            _lastDataTicks = 0;
            _preRoll.Clear();
            shouldReconnect = !_disposed && _keepOpen;
        }
        if (oldWasapi != null)
        {
            try { oldWasapi.Dispose(); }
            catch (Exception ex2) { Log.Debug($"Microphone error-path WASAPI dispose: {ex2.GetType().Name}"); }
        }
        try { DeviceError?.Invoke(ex); }
        catch (Exception ex2) { Log.Debug($"Microphone DeviceError handler failed: {ex2.GetType().Name}"); }
        if (shouldReconnect) ScheduleReconnect();
    }

    private void OnStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception == null) return;
        Log.Warn($"录音设备出错（可能已拔出）: {e.Exception.GetType().Name}");
        WaveInEvent? oldWave;
        bool shouldReconnect;
        lock (_gate)
        {
            _lastError = e.Exception;
            oldWave = _wave;
            _wave = null;
            _openedTicks = 0;
            _lastDataTicks = 0;
            _preRoll.Clear();
            shouldReconnect = !_disposed && _keepOpen;
        }
        DisposeDetachedDevices(null, oldWave);
        try { DeviceError?.Invoke(e.Exception); }
        catch (Exception ex2) { Log.Debug($"Microphone DeviceError handler failed: {ex2.GetType().Name}"); }
        if (shouldReconnect) ScheduleReconnect();
    }

    private void ScheduleReconnect()
    {
        ThreadPool.QueueUserWorkItem(_ =>
        {
            Thread.Sleep(1000);
            lock (_gate)
            {
                try { if (!_disposed && !HasOpenDeviceUnlocked && _keepOpen) OpenDeviceUnlocked(); }
                catch (Exception ex) { Log.Debug($"Microphone reconnect retry failed: {ex.GetType().Name}"); }
            }
        });
    }

    AudioStartStatus IAudioCaptureSource.StartCapture() => Start() switch
    {
        MicStatus.Ok => AudioStartStatus.Ok,
        MicStatus.NoDevice => AudioStartStatus.NoDevice,
        MicStatus.PrivacyDenied => AudioStartStatus.PrivacyDenied,
        _ => AudioStartStatus.OpenFailed,
    };

    float[] IAudioCaptureSource.StopCapture(int tailMs) => Stop(tailMs);

    void IAudioCaptureSource.CancelCapture() => Cancel();

    public void Dispose()
    {
        WasapiMicCapture? oldWasapi;
        WaveInEvent? oldWave;
        lock (_gate)
        {
            _disposed = true;
            _keepOpen = false;
            _recording = false;
            DetachDevicesUnlocked(out oldWasapi, out oldWave);
            _buffer.Clear();
        }
        DisposeDetachedDevices(oldWasapi, oldWave);
    }
}
