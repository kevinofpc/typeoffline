using System.Runtime.InteropServices;
using VoiceInput.Core;

namespace VoiceInput.Platform;

/// <summary>
/// v2.2.0 纯 C# Windows Core Audio WASAPI 语音通信采集器（零第三方 NuGet 依赖）：
/// <list type="bullet">
/// <item>通过 <c>IAudioClient2.SetClientProperties(AudioCategory_Communications)</c> 激活 Windows 通信音频管线（APO），
/// 自动启用笔记本硬件双麦阵列波束成形（只拾取屏幕正前方近场人声、抑制侧后方同事说话）、硬件 AEC（消除电脑外放声音）与驱动级降噪；</item>
/// <item>使用 <c>AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM</c> + <c>EVENTCALLBACK</c> 由系统音频引擎零轮询高质量重采样输出 16kHz 单声道 float；</item>
/// <item>全部 COM 对象在独立 MTA 后台线程内创建、采集并释放，杜绝与 WPF STA 线程跨套间死锁；若设备或环境不支持，由上层无感回退 WinMM。</item>
/// </list>
/// </summary>
internal sealed class WasapiMicCapture : IDisposable
{
    private const uint CLSCTX_ALL = 23;
    private const uint DEVICE_STATE_ACTIVE = 0x00000001;
    private const uint STGM_READ = 0x00000000;
    private const int AudioCategory_Communications = 3;
    private const uint AUDCLNT_STREAMFLAGS_EVENTCALLBACK = 0x00040000;
    private const uint AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM = 0x80000000;
    private const uint AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY = 0x08000000;
    private const uint AUDCLNT_BUFFERFLAGS_SILENT = 0x00000002;
    private const long BufferDurationHns = 2_000_000; // 200ms（单位 100ns）

    private static readonly Guid CLSID_MMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IID_IAudioClient = new("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
    private static readonly Guid IID_IAudioCaptureClient = new("C8ADBD64-E71E-48a0-A4DE-185C395CD317");
    private static readonly PropertyKey PKEY_Device_FriendlyName = new(new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), 14);

    private readonly string _requestedDevice;
    private readonly Action<float[]> _onSamples;
    private readonly Action<Exception> _onError;
    private readonly ManualResetEventSlim _stopSignal = new(false);
    private readonly ManualResetEventSlim _readySignal = new(false);
    private readonly Thread _thread;
    private Exception? _startError;
    private string _resolvedFriendlyName = "default";
    private bool _communicationsCategoryApplied;
    private volatile bool _disposed;

    public string ResolvedDeviceName => _resolvedFriendlyName;
    public bool CommunicationsCategoryApplied => _communicationsCategoryApplied;

    public WasapiMicCapture(string requestedDevice, Action<float[]> onSamples, Action<Exception> onError)
    {
        _requestedDevice = string.IsNullOrWhiteSpace(requestedDevice) ? "default" : requestedDevice.Trim();
        _onSamples = onSamples;
        _onError = onError;
        _thread = new Thread(CaptureThreadMain)
        {
            IsBackground = true,
            Name = "WasapiMicCapture",
            Priority = ThreadPriority.AboveNormal,
        };
        _thread.SetApartmentState(ApartmentState.MTA);
    }

    /// <summary>启动 WASAPI 通信采集并等待音频客户端就绪；若初始化失败则抛出异常供上层回退 WinMM。</summary>
    public void Start()
    {
        _thread.Start();
        if (!_readySignal.Wait(2500))
        {
            StopAndJoin(500);
            throw new TimeoutException("WASAPI 通信音频采集启动超时");
        }
        if (_startError != null)
        {
            StopAndJoin(500);
            throw _startError;
        }
    }

    public void Stop(int joinTimeoutMs = 600)
    {
        StopAndJoin(joinTimeoutMs);
    }

    private void StopAndJoin(int timeoutMs)
    {
        try { _stopSignal.Set(); }
        catch (ObjectDisposedException) { /* 关闭竞态：停止信号已释放 */ }
        if (_thread.IsAlive && Thread.CurrentThread != _thread)
            _thread.Join(timeoutMs);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopAndJoin(600);
        try { _stopSignal.Dispose(); }
        catch (Exception ex) { Log.Debug($"WasapiMicCapture stopSignal dispose: {ex.GetType().Name}"); }
        try { _readySignal.Dispose(); }
        catch (Exception ex) { Log.Debug($"WasapiMicCapture readySignal dispose: {ex.GetType().Name}"); }
    }

    /// <summary>枚举当前处于激活状态的 WASAPI 录音设备完整名称（失败返回空表，交由 WinMM 兜底）。</summary>
    public static List<string> TryListDevices()
    {
        var list = new List<string>();
        var done = new ManualResetEventSlim(false);
        var t = new Thread(() =>
        {
            IMMDeviceEnumerator? enumerator = null;
            IMMDeviceCollection? collection = null;
            try
            {
                enumerator = CreateEnumerator();
                if (enumerator.EnumAudioEndpoints(EDataFlow.Capture, DEVICE_STATE_ACTIVE, out collection) == 0 && collection != null)
                {
                    if (collection.GetCount(out uint count) == 0)
                    {
                        for (uint i = 0; i < count; i++)
                        {
                            if (collection.Item(i, out var dev) == 0 && dev != null)
                            {
                                try
                                {
                                    var name = TryGetFriendlyName(dev);
                                    if (!string.IsNullOrWhiteSpace(name)) list.Add(name);
                                }
                                finally { SafeRelease(dev); }
                            }
                        }
                    }
                }
            }
            catch (Exception ex) { Log.Debug($"WasapiMicCapture.TryListDevices fallback: {ex.GetType().Name}"); }
            finally
            {
                SafeRelease(collection);
                SafeRelease(enumerator);
                done.Set();
            }
        }) { IsBackground = true, Name = "WasapiEnum" };
        t.SetApartmentState(ApartmentState.MTA);
        t.Start();
        done.Wait(1500);
        return list;
    }

    private void CaptureThreadMain()
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        IAudioClient? audioClient = null;
        IAudioCaptureClient? captureClient = null;
        AutoResetEvent? dataReadyEvent = null;
        IntPtr fmtPtr = IntPtr.Zero;
        bool started = false;

        try
        {
            enumerator = CreateEnumerator();
            device = ResolveDevice(enumerator, _requestedDevice, out _resolvedFriendlyName);
            if (device == null)
                throw new InvalidOperationException("未找到可用的 WASAPI 录音设备");

            var iid = IID_IAudioClient;
            int hr = device.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out object? rawClient);
            ThrowIfFailed(hr, "IMMDevice.Activate(IAudioClient)");
            audioClient = (IAudioClient)rawClient!;

            // 激活 Windows 语音通信音频管线（APO）：启用硬件双麦波束成形、硬件 AEC 回声消除与驱动降噪
            if (audioClient is IAudioClient2 client2)
            {
                var props = new AudioClientProperties
                {
                    cbSize = (uint)Marshal.SizeOf<AudioClientProperties>(),
                    bIsOffload = 0,
                    eCategory = AudioCategory_Communications,
                    Options = 0, // AUDCLNT_STREAMOPTIONS_NONE：保留系统通信 APO 语音增强
                };
                int hrProp = client2.SetClientProperties(ref props);
                _communicationsCategoryApplied = hrProp == 0;
            }

            // 直接请求 16kHz / 16-bit / 单声道 PCM，由 WASAPI 系统音频引擎高质量重采样
            var wfx = new WaveFormatEx
            {
                wFormatTag = 1, // WAVE_FORMAT_PCM
                nChannels = 1,
                nSamplesPerSec = MicrophoneCapture.SampleRate,
                wBitsPerSample = 16,
                nBlockAlign = 2,
                nAvgBytesPerSec = MicrophoneCapture.SampleRate * 2,
                cbSize = 0,
            };
            fmtPtr = Marshal.AllocCoTaskMem(Marshal.SizeOf<WaveFormatEx>());
            Marshal.StructureToPtr(wfx, fmtPtr, false);

            uint flags = AUDCLNT_STREAMFLAGS_EVENTCALLBACK | AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;
            hr = audioClient.Initialize(AudioClientShareMode.Shared, flags, BufferDurationHns, 0, fmtPtr, IntPtr.Zero);
            ThrowIfFailed(hr, "IAudioClient.Initialize");

            dataReadyEvent = new AutoResetEvent(false);
            hr = audioClient.SetEventHandle(dataReadyEvent.SafeWaitHandle.DangerousGetHandle());
            ThrowIfFailed(hr, "IAudioClient.SetEventHandle");

            var capIid = IID_IAudioCaptureClient;
            hr = audioClient.GetService(ref capIid, out object? rawCap);
            ThrowIfFailed(hr, "IAudioClient.GetService(IAudioCaptureClient)");
            captureClient = (IAudioCaptureClient)rawCap!;

            hr = audioClient.Start();
            ThrowIfFailed(hr, "IAudioClient.Start");
            started = true;
            _readySignal.Set();

            var waitHandles = new WaitHandle[] { _stopSignal.WaitHandle, dataReadyEvent };
            var pcmScratch = new byte[MicrophoneCapture.SampleRate * 2]; // 最大 1s 复用缓冲

            while (!_stopSignal.IsSet)
            {
                int idx = WaitHandle.WaitAny(waitHandles, 100);
                if (idx == 0) break;

                while (true)
                {
                    int hrNext = captureClient.GetNextPacketSize(out uint packetFrames);
                    if (hrNext < 0)
                        ThrowIfFailed(hrNext, "IAudioCaptureClient.GetNextPacketSize");
                    if (packetFrames == 0) break;

                    int hrBuf = captureClient.GetBuffer(out IntPtr dataPtr, out uint numFrames, out uint bufFlags, out _, out _);
                    if (hrBuf < 0)
                        ThrowIfFailed(hrBuf, "IAudioCaptureClient.GetBuffer");

                    float[]? samples = null;
                    try
                    {
                        if (numFrames > 0)
                        {
                            if ((bufFlags & AUDCLNT_BUFFERFLAGS_SILENT) != 0 || dataPtr == IntPtr.Zero)
                            {
                                samples = new float[numFrames];
                            }
                            else
                            {
                                int bytes = checked((int)numFrames * 2);
                                if (bytes > pcmScratch.Length) pcmScratch = new byte[bytes];
                                Marshal.Copy(dataPtr, pcmScratch, 0, bytes);
                                samples = AudioUtil.Pcm16ToFloat(pcmScratch, 0, bytes);
                            }
                        }
                    }
                    finally
                    {
                        captureClient.ReleaseBuffer(numFrames);
                    }

                    if (samples != null && samples.Length > 0)
                        _onSamples(samples);
                }
            }

            // 停止前把驱动最后残留的半包音频排空，避免吞掉尾音
            if (started)
            {
                try { audioClient.Stop(); }
                catch (Exception ex) { Log.Debug($"WasapiMicCapture audioClient.Stop cleanup: {ex.GetType().Name}"); }
                DrainRemaining(captureClient, ref pcmScratch);
            }
        }
        catch (Exception ex)
        {
            if (!_readySignal.IsSet)
            {
                _startError = ex;
                _readySignal.Set();
            }
            else if (!_stopSignal.IsSet && !_disposed)
            {
                try { _onError(ex); }
                catch (Exception ex2) { Log.Debug($"WasapiMicCapture error callback failed: {ex2.GetType().Name}"); }
            }
        }
        finally
        {
            if (fmtPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(fmtPtr);
            try { dataReadyEvent?.Dispose(); }
            catch (Exception ex) { Log.Debug($"WasapiMicCapture dataReadyEvent dispose: {ex.GetType().Name}"); }
            SafeRelease(captureClient);
            SafeRelease(audioClient);
            SafeRelease(device);
            SafeRelease(enumerator);
        }
    }

    private void DrainRemaining(IAudioCaptureClient captureClient, ref byte[] pcmScratch)
    {
        try
        {
            for (int guard = 0; guard < 16; guard++)
            {
                if (captureClient.GetNextPacketSize(out uint packetFrames) != 0 || packetFrames == 0) break;
                if (captureClient.GetBuffer(out IntPtr dataPtr, out uint numFrames, out uint bufFlags, out _, out _) != 0) break;
                float[]? samples = null;
                try
                {
                    if (numFrames > 0)
                    {
                        if ((bufFlags & AUDCLNT_BUFFERFLAGS_SILENT) != 0 || dataPtr == IntPtr.Zero)
                            samples = new float[numFrames];
                        else
                        {
                            int bytes = checked((int)numFrames * 2);
                            if (bytes > pcmScratch.Length) pcmScratch = new byte[bytes];
                            Marshal.Copy(dataPtr, pcmScratch, 0, bytes);
                            samples = AudioUtil.Pcm16ToFloat(pcmScratch, 0, bytes);
                        }
                    }
                }
                finally { captureClient.ReleaseBuffer(numFrames); }
                if (samples != null && samples.Length > 0) _onSamples(samples);
            }
        }
        catch (Exception ex) { Log.Debug($"WasapiMicCapture.DrainRemaining stopped: {ex.GetType().Name}"); }
    }

    private static IMMDeviceEnumerator CreateEnumerator()
    {
        var type = Type.GetTypeFromCLSID(CLSID_MMDeviceEnumerator, throwOnError: true)!;
        return (IMMDeviceEnumerator)Activator.CreateInstance(type)!;
    }

    private static IMMDevice? ResolveDevice(IMMDeviceEnumerator enumerator, string requested, out string friendlyName)
    {
        friendlyName = "default";
        if (!string.Equals(requested, "default", StringComparison.OrdinalIgnoreCase))
        {
            // 按完整友好名匹配；兼容 WinMM 31 字符截断后的老配置前缀匹配
            if (enumerator.EnumAudioEndpoints(EDataFlow.Capture, DEVICE_STATE_ACTIVE, out var col) == 0 && col != null)
            {
                try
                {
                    if (col.GetCount(out uint count) == 0)
                    {
                        IMMDevice? prefixMatch = null;
                        string prefixName = "";
                        for (uint i = 0; i < count; i++)
                        {
                            if (col.Item(i, out var d) != 0 || d == null) continue;
                            var name = TryGetFriendlyName(d);
                            if (string.Equals(name, requested, StringComparison.OrdinalIgnoreCase))
                            {
                                SafeRelease(prefixMatch);
                                friendlyName = name;
                                return d;
                            }
                            if (prefixMatch == null && !string.IsNullOrEmpty(name) &&
                                (name.StartsWith(requested, StringComparison.OrdinalIgnoreCase) ||
                                 requested.StartsWith(name, StringComparison.OrdinalIgnoreCase)))
                            {
                                prefixMatch = d;
                                prefixName = name;
                            }
                            else
                            {
                                SafeRelease(d);
                            }
                        }
                        if (prefixMatch != null)
                        {
                            friendlyName = prefixName;
                            return prefixMatch;
                        }
                    }
                }
                finally { SafeRelease(col); }
            }
            Log.Info("WASAPI 未找到指定麦克风，自动切回系统默认通信设备");
        }

        // 优先系统默认“通信”录音设备（更易命中耳麦/笔记本阵列通信麦），不存在则退回默认控制台设备
        if (enumerator.GetDefaultAudioEndpoint(EDataFlow.Capture, ERole.Communications, out var comm) == 0 && comm != null)
        {
            friendlyName = TryGetFriendlyName(comm);
            return comm;
        }
        if (enumerator.GetDefaultAudioEndpoint(EDataFlow.Capture, ERole.Console, out var cons) == 0 && cons != null)
        {
            friendlyName = TryGetFriendlyName(cons);
            return cons;
        }
        return null;
    }

    private static string TryGetFriendlyName(IMMDevice dev)
    {
        IPropertyStore? store = null;
        try
        {
            if (dev.OpenPropertyStore(STGM_READ, out store) != 0 || store == null) return "";
            var key = PKEY_Device_FriendlyName;
            if (store.GetValue(ref key, out var pv) != 0) return "";
            try
            {
                // VT_LPWSTR = 31
                if (pv.vt == 31 && pv.data1 != IntPtr.Zero)
                    return Marshal.PtrToStringUni(pv.data1) ?? "";
                return "";
            }
            finally { _ = PropVariantClear(ref pv); }
        }
        catch { return ""; }
        finally { SafeRelease(store); }
    }

    private static void ThrowIfFailed(int hr, string op)
    {
        if (hr < 0)
            throw new InvalidOperationException($"{op} failed: 0x{hr:X8}");
    }

    private static void SafeRelease(object? comObj)
    {
        if (comObj != null)
        {
            try { Marshal.ReleaseComObject(comObj); }
            catch (Exception ex) { Log.Debug($"WasapiMicCapture COM release cleanup: {ex.GetType().Name}"); }
        }
    }

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant pvar);

    private enum EDataFlow { Render = 0, Capture = 1, All = 2 }
    private enum ERole { Console = 0, Multimedia = 1, Communications = 2 }
    private enum AudioClientShareMode { Shared = 0, Exclusive = 1 }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey
    {
        public Guid fmtid;
        public uint pid;
        public PropertyKey(Guid g, uint p) { fmtid = g; pid = p; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariant
    {
        public ushort vt;
        public ushort wReserved1;
        public ushort wReserved2;
        public ushort wReserved3;
        public IntPtr data1;
        public IntPtr data2;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct WaveFormatEx
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AudioClientProperties
    {
        public uint cbSize;
        public int bIsOffload;
        public int eCategory;
        public int Options;
    }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(EDataFlow dataFlow, uint dwStateMask, out IMMDeviceCollection ppDevices);
        [PreserveSig] int GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, out IMMDevice ppEndpoint);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string pwstrId, out IMMDevice ppDevice);
        [PreserveSig] int RegisterEndpointNotificationCallback(IntPtr pClient);
        [PreserveSig] int UnregisterEndpointNotificationCallback(IntPtr pClient);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint pcDevices);
        [PreserveSig] int Item(uint nDevice, out IMMDevice ppDevice);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, uint dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
        [PreserveSig] int OpenPropertyStore(uint stgmAccess, out IPropertyStore ppProperties);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string ppstrId);
        [PreserveSig] int GetState(out uint pdwState);
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint cProps);
        [PreserveSig] int GetAt(uint iProp, out PropertyKey pkey);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant pv);
        [PreserveSig] int SetValue(ref PropertyKey key, ref PropVariant propvar);
        [PreserveSig] int Commit();
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig] int Initialize(AudioClientShareMode shareMode, uint streamFlags, long hnsBufferDuration, long hnsPeriodicity, IntPtr pFormat, IntPtr audioSessionGuid);
        [PreserveSig] int GetBufferSize(out uint pNumBufferFrames);
        [PreserveSig] int GetStreamLatency(out long phnsLatency);
        [PreserveSig] int GetCurrentPadding(out uint pNumPaddingFrames);
        [PreserveSig] int IsFormatSupported(AudioClientShareMode shareMode, IntPtr pFormat, out IntPtr ppClosestMatch);
        [PreserveSig] int GetMixFormat(out IntPtr ppDeviceFormat);
        [PreserveSig] int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr eventHandle);
        [PreserveSig] int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
    }

    [ComImport, Guid("726778CD-F60A-4eda-82DE-E47610CD78AA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient2
    {
        [PreserveSig] int Initialize(AudioClientShareMode shareMode, uint streamFlags, long hnsBufferDuration, long hnsPeriodicity, IntPtr pFormat, IntPtr audioSessionGuid);
        [PreserveSig] int GetBufferSize(out uint pNumBufferFrames);
        [PreserveSig] int GetStreamLatency(out long phnsLatency);
        [PreserveSig] int GetCurrentPadding(out uint pNumPaddingFrames);
        [PreserveSig] int IsFormatSupported(AudioClientShareMode shareMode, IntPtr pFormat, out IntPtr ppClosestMatch);
        [PreserveSig] int GetMixFormat(out IntPtr ppDeviceFormat);
        [PreserveSig] int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr eventHandle);
        [PreserveSig] int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
        [PreserveSig] int IsOffloadCapable(int category, out bool pbOffloadCapable);
        [PreserveSig] int SetClientProperties(ref AudioClientProperties pProperties);
        [PreserveSig] int GetBufferSizeLimits(IntPtr pFormat, bool bEventDriven, out long phnsMinBufferDuration, out long phnsMaxBufferDuration);
    }

    [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out IntPtr ppData, out uint pNumFramesToRead, out uint pdwFlags, out ulong pu64DevicePosition, out ulong pu64QPCPosition);
        [PreserveSig] int ReleaseBuffer(uint numFramesRead);
        [PreserveSig] int GetNextPacketSize(out uint pNumFramesInNextPacket);
    }
}
