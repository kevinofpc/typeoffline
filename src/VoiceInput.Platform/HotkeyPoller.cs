using System.Diagnostics;

using VoiceInput.Core;

namespace VoiceInput.Platform;

/// <summary>快捷键事件。</summary>
public enum HotkeyEvent
{
    /// <summary>按下长按快捷键：立即开始录音（FR-06 150ms 内）。</summary>
    PressStart,
    /// <summary>按住 ≥ 300ms 后松开：结束录音并识别。</summary>
    HoldReleased,
    /// <summary>按住不到 300ms 就松开：误触，丢弃本次录音（也可能是双击的第一下）。</summary>
    TapReleased,
    /// <summary>进入免按连续输入模式（R-02 独立免按快捷键单按，或 FR-03 双击长按快捷键）。</summary>
    ContinuousStart,
    /// <summary>免按模式中再按快捷键：结束并上屏。</summary>
    ContinuousStop,
    /// <summary>录音中按 Esc：取消。</summary>
    Cancel,
    /// <summary>v1.7.0 G-02 快捷复制最近一次未润色原稿（零键盘钩子轮询组合键）。</summary>
    CopyRawDraft,
}

/// <summary>
/// 快捷键（FR-01–FR-04 / R-02 双模式）：
/// 后台线程以 ≤ 20ms 的间隔轮询 GetAsyncKeyState，同时支持：
/// <list type="bullet">
/// <item>长按模式（默认右 Ctrl）：按住说话，松手结束；未设置独立免按快捷键时支持 300ms 内双击进入免按模式；</item>
/// <item>免按模式（独立单键，如右 Alt）：按一次开始说话，再按快捷键结束，Esc 取消；</item>
/// <item>全程不安装任何底层键盘钩子（硬约束 3），不触发安全软件告警。</item>
/// </list>
/// </summary>
public sealed class HotkeyPoller : IHotkeySource, IDisposable
{
    public const int PollIntervalMs = 15;           // FR-02 ≤ 20ms
    public const int HoldThresholdMs = 300;         // FR-03
    public const int DoubleTapWindowMs = 300;       // FR-03

    private readonly Thread _thread;
    private volatile bool _stop;
    private volatile int _holdVk;
    private volatile int _toggleVk;
    private volatile string _holdName = "F1";
    private volatile string _toggleName = "RightCtrl";
    private volatile string _rawDraftCombo = "Ctrl+Alt+Z";
    private volatile bool _paused;
    private volatile bool _suspendedForCapture;
    private volatile bool _active;          // 是否处于录音中（决定 Esc 是否生效）
    private volatile bool _continuousEnabled = true;
    private volatile bool _inContinuous;

    public event Action<HotkeyEvent>? Event;

    public HotkeyPoller(string holdHotkey = "F1", string toggleHotkey = "RightCtrl", bool doubleTapForToggle = true, string rawDraftHotkey = "Ctrl+Alt+Z")
    {
        SetHotkeys(holdHotkey, toggleHotkey, doubleTapForToggle, rawDraftHotkey);
        _thread = new Thread(Loop) { IsBackground = true, Name = "HotkeyPoller", Priority = ThreadPriority.AboveNormal };
    }

    public void Start() => _thread.Start();

    /// <summary>FR-01 可选快捷键：RightCtrl、RightAlt、CapsLock、F1–F12、MouseX1、MouseX2；空字符串返回 0（未设置）。</summary>
    public static int VirtualKeyOf(string? name) => (name ?? "") switch
    {
        "" => 0,
        "RightCtrl" => Native.VK_RCONTROL,
        "RightAlt" => Native.VK_RMENU,
        "CapsLock" => Native.VK_CAPITAL,
        "MouseX1" => Native.VK_XBUTTON1,
        "MouseX2" => Native.VK_XBUTTON2,
        var s when s.Length >= 2 && s[0] == 'F' && int.TryParse(s[1..], out var n) && n is >= 1 and <= 12 => Native.VK_F1 + n - 1,
        _ => Native.VK_RCONTROL,
    };

    /// <summary>将 Win32 虚拟键码反查为标准配置键名（供设置页录键胶囊使用）；不支持的键返回 null。</summary>
    public static string? KeyNameFromVirtualKey(int vk) => vk switch
    {
        Native.VK_RCONTROL => "RightCtrl",
        Native.VK_RMENU => "RightAlt",
        Native.VK_CAPITAL => "CapsLock",
        Native.VK_XBUTTON1 => "MouseX1",
        Native.VK_XBUTTON2 => "MouseX2",
        >= Native.VK_F1 and <= (Native.VK_F1 + 11) => $"F{vk - Native.VK_F1 + 1}",
        _ => null,
    };

    public void SetHotkey(string name) => SetHotkeys(name, _toggleName, _continuousEnabled, _rawDraftCombo);

    public void SetHotkeys(string holdName, string toggleName, bool doubleTapForToggle, string? rawDraftHotkey = null)
    {
        _holdName = holdName ?? "";
        _toggleName = toggleName ?? "";
        _holdVk = VirtualKeyOf(_holdName);
        _toggleVk = VirtualKeyOf(_toggleName);
        if (_holdVk != 0 && _holdVk == _toggleVk) { _toggleVk = 0; _toggleName = ""; }
        _continuousEnabled = doubleTapForToggle;
        if (rawDraftHotkey != null) _rawDraftCombo = rawDraftHotkey;
    }

    public string Hotkey => _holdName;
    public string ToggleHotkey => _toggleName;
    public string RawDraftHotkey => _rawDraftCombo;

    /// <summary>v1.7.0 G-02 纯函数判断未润色原稿快捷组合键是否被按下（便于确定性单元测试，零键盘钩子）。</summary>
    public static bool IsRawDraftComboDown(string? combo, Func<int, bool> isDown) => combo switch
    {
        "Ctrl+Alt+Z" => isDown(Native.VK_CONTROL) && isDown(Native.VK_MENU) && !isDown(Native.VK_SHIFT) && isDown(Native.VK_Z),
        "Ctrl+Shift+Z" => isDown(Native.VK_CONTROL) && isDown(Native.VK_SHIFT) && !isDown(Native.VK_MENU) && isDown(Native.VK_Z),
        "Ctrl+Shift+Backspace" => isDown(Native.VK_CONTROL) && isDown(Native.VK_SHIFT) && !isDown(Native.VK_MENU) && isDown(Native.VK_BACK),
        _ => false,
    };

    /// <summary>FR-04 托盘菜单“暂停”后快捷键失效。</summary>
    public bool Paused { get => _paused; set => _paused = value; }

    /// <summary>设置页正在录制新快捷键时临时挂起轮询，避免录键误触发录音。</summary>
    public bool SuspendedForCapture { get => _suspendedForCapture; set => _suspendedForCapture = value; }

    /// <summary>由控制器告知当前是否在录音（Esc 只在录音中生效）。</summary>
    public bool RecordingActive { get => _active; set => _active = value; }

    /// <summary>未绑定独立免按快捷键时，是否允许双击长按快捷键进入免按模式。</summary>
    public bool ContinuousEnabled { get => _continuousEnabled; set => _continuousEnabled = value; }

    private static bool Down(int vk) => vk != 0 && (Native.GetAsyncKeyState(vk) & 0x8000) != 0;

    private void Loop()
    {
        bool holdWasDown = false;
        bool toggleWasDown = false;
        bool escWasDown = false;
        bool rawDraftWasDown = false;
        bool ignoreHoldRelease = false;
        long downAt = 0;
        long lastTapDownAt = -10_000;
        long lastRawDraftAt = -10_000;
        bool capsBefore = false;
        bool capsIdle = CapsToggled();
        long suppressUntil = 0;
        var clock = Stopwatch.StartNew();

        while (!_stop)
        {
            Thread.Sleep(PollIntervalMs);
            try
            {
                long now = clock.ElapsedMilliseconds;
                int holdVk = _holdVk;
                int toggleVk = _toggleVk;

                if (_paused || _suspendedForCapture)
                {
                    holdWasDown = Down(holdVk);
                    toggleWasDown = Down(toggleVk);
                    escWasDown = Down(Native.VK_ESCAPE);
                    rawDraftWasDown = false;
                    if (_paused) _inContinuous = false;
                    continue;
                }
                if (now < suppressUntil)
                {
                    holdWasDown = Down(holdVk);
                    toggleWasDown = Down(toggleVk);
                    continue;
                }

                bool holdDown = Down(holdVk);
                bool toggleDown = Down(toggleVk);

                // 空闲时采样 CapsLock 状态
                if (!holdDown && !holdWasDown && !toggleDown && !toggleWasDown &&
                    (holdVk == Native.VK_CAPITAL || toggleVk == Native.VK_CAPITAL))
                    capsIdle = CapsToggled();

                // ================= 1. 免按模式独立快捷键（按一次开始，再按一次结束） =================
                if (toggleVk != 0)
                {
                    if (toggleDown && !toggleWasDown)
                    {
                        if (toggleVk == Native.VK_CAPITAL) capsBefore = capsIdle;
                        if (toggleVk == Native.VK_RMENU) InjectDummyKey();
                        if (_inContinuous)
                        {
                            _inContinuous = false;
                            Raise(HotkeyEvent.ContinuousStop);
                        }
                        else
                        {
                            _inContinuous = true;
                            lastTapDownAt = -10_000;
                            Raise(HotkeyEvent.ContinuousStart);
                        }
                    }
                    else if (!toggleDown && toggleWasDown && toggleVk == Native.VK_CAPITAL)
                    {
                        Thread.Sleep(30);
                        if (CapsToggled() != capsBefore) { ToggleCaps(); suppressUntil = clock.ElapsedMilliseconds + 150; }
                        capsIdle = capsBefore;
                    }
                }
                toggleWasDown = toggleDown;

                // ================= 2. 长按模式快捷键（默认右 Ctrl） =================
                if (holdVk != 0)
                {
                    if (holdDown && !holdWasDown)
                    {
                        if (holdVk == Native.VK_CAPITAL) capsBefore = capsIdle;
                        if (holdVk == Native.VK_RMENU) InjectDummyKey();
                        if (_inContinuous)
                        {
                            // 免按录音中再按长按快捷键也能立即结束上屏
                            _inContinuous = false;
                            ignoreHoldRelease = true;
                            Raise(HotkeyEvent.ContinuousStop);
                        }
                        else if (toggleVk == 0 && _continuousEnabled && now - lastTapDownAt <= DoubleTapWindowMs)
                        {
                            // 未绑定独立免按键时，兼容双击长按键进入免按模式
                            _inContinuous = true;
                            ignoreHoldRelease = true;
                            lastTapDownAt = -10_000;
                            Raise(HotkeyEvent.ContinuousStart);
                        }
                        else
                        {
                            downAt = now;
                            ignoreHoldRelease = false;
                            Raise(HotkeyEvent.PressStart);
                        }
                    }
                    else if (!holdDown && holdWasDown)
                    {
                        if (holdVk == Native.VK_CAPITAL)
                        {
                            Thread.Sleep(30);
                            if (CapsToggled() != capsBefore) { ToggleCaps(); suppressUntil = clock.ElapsedMilliseconds + 150; }
                            capsIdle = capsBefore;
                        }
                        if (!ignoreHoldRelease)
                        {
                            long held = now - downAt;
                            if (held >= HoldThresholdMs) { lastTapDownAt = -10_000; Raise(HotkeyEvent.HoldReleased); }
                            else { lastTapDownAt = downAt; Raise(HotkeyEvent.TapReleased); }
                        }
                        ignoreHoldRelease = false;
                    }
                }
                holdWasDown = holdDown;

                // ================= 3. Esc 取消本次录音 =================
                bool esc = Down(Native.VK_ESCAPE);
                if (esc && !escWasDown && (_active || _inContinuous))
                {
                    _inContinuous = false;
                    ignoreHoldRelease = holdWasDown;
                    Raise(HotkeyEvent.Cancel);
                }
                escWasDown = esc;

                // ================= 4. v1.7.0 G-02 快捷复制最近一次未润色原稿（仅非录音态，500ms 防抖） =================
                bool rawDraftDown = !_active && !_inContinuous && IsRawDraftComboDown(_rawDraftCombo, Down);
                if (rawDraftDown && !rawDraftWasDown && now - lastRawDraftAt >= 500)
                {
                    lastRawDraftAt = now;
                    Raise(HotkeyEvent.CopyRawDraft);
                }
                rawDraftWasDown = rawDraftDown;
            }
            catch (Exception e)
            {
                Core.Log.Error("快捷键轮询出错", e);
            }
        }
    }

    /// <summary>外部（例如 5 分钟超时）结束了连续模式时调用，同步内部状态。</summary>
    public void ResetState() => _inContinuous = false;

    private void Raise(HotkeyEvent e)
    {
        try { Event?.Invoke(e); } catch (Exception ex) { Core.Log.Error("快捷键事件处理出错", ex); }
    }

    private static bool CapsToggled() => (Native.GetKeyState(Native.VK_CAPITAL) & 1) != 0;

    private static void ToggleCaps()
    {
        var inputs = new[] { Native.Key(Native.VK_CAPITAL, false), Native.Key(Native.VK_CAPITAL, true) };
        _ = Native.SendInput((uint)inputs.Length, inputs, System.Runtime.InteropServices.Marshal.SizeOf<Native.INPUT>());
    }

    private static void InjectDummyKey()
    {
        var inputs = new[] { Native.Key(Native.VK_NONAME_DUMMY, false), Native.Key(Native.VK_NONAME_DUMMY, true) };
        _ = Native.SendInput((uint)inputs.Length, inputs, System.Runtime.InteropServices.Marshal.SizeOf<Native.INPUT>());
    }

    public void Dispose()
    {
        _stop = true;
        if (_thread.IsAlive) _thread.Join(200);
    }
}
