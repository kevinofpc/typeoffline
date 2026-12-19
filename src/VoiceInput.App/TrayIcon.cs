using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using VoiceInput.Core;

namespace VoiceInput.App;

public enum TrayState { Normal, Paused, Loading, Error }

/// <summary>
/// FR-30 / v2.3.0 纯 Win32 Shell_NotifyIconW + 原生 WPF 托盘菜单（彻底移除 WinForms 与 System.Drawing，立省 ~23 MB 体积与启动内存）：
/// <list type="bullet">
/// <item>支持高分屏（100%–200% DPI）自动匹配系统小图标尺寸；</item>
/// <item>监听 TaskbarCreated 广播，Windows 资源管理器重启后自动无感恢复托盘图标；</item>
/// <item>右键弹出与主设置页一致的现代 WPF 菜单，左键单击打开设置。</item>
/// </list>
/// </summary>
public sealed class TrayIcon : IDisposable
{
    private const int WM_APP = 0x8000;
    private const int WM_TRAYICON = WM_APP + 1;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_CONTEXTMENU = 0x007B;

    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_MODIFY = 0x00000001;
    private const uint NIM_DELETE = 0x00000002;
    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;
    private const int SM_CXSMICON = 49;
    private const int SM_CYSMICON = 50;

    private readonly AppController _c;
    private readonly HwndSource _hwndSource;
    private readonly uint _taskbarCreatedMsg;
    private readonly ContextMenu _menu;
    private readonly MenuItem _pause;
    private readonly MenuItem _copyRawDraft;
    private readonly MenuItem _replacePronoun;
    private readonly IntPtr _normal, _paused, _loadingIcon;
    private readonly bool _ownNormal, _ownPaused, _ownLoading;
    private NOTIFYICONDATAW _nid;
    private TrayState _state;
    private bool _added;
    private bool _disposed;

    public TrayIcon(AppController c)
    {
        _c = c;
        (_normal, _ownNormal) = LoadEmbeddedIcon("tray_normal.ico");
        (_paused, _ownPaused) = LoadEmbeddedIcon("tray_paused.ico");
        (_loadingIcon, _ownLoading) = LoadEmbeddedIcon("tray_loading.ico");

        // 创建隐藏顶层消息窗口（顶层窗口才能接收 Explorer 重启时的 TaskbarCreated 广播）
        var hp = new HwndSourceParameters("typeoffline_tray_host")
        {
            Width = 0,
            Height = 0,
            PositionX = 0,
            PositionY = 0,
            WindowStyle = 0,
        };
        _hwndSource = new HwndSource(hp);
        _hwndSource.AddHook(WndProc);
        _taskbarCreatedMsg = RegisterWindowMessageW("TaskbarCreated");

        _menu = BuildMenu(out _pause, out _copyRawDraft, out _replacePronoun);

        _nid = new NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
            hWnd = _hwndSource.Handle,
            uID = 1,
            uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
            uCallbackMessage = WM_TRAYICON,
            hIcon = _loadingIcon,
            szTip = TruncateTip(Strings.TrayTipLoading),
        };
        _added = Shell_NotifyIconW(NIM_ADD, ref _nid);
        if (!_added)
            Log.Warn($"注册托盘图标失败 err={Marshal.GetLastWin32Error()}");
    }

    private ContextMenu BuildMenu(out MenuItem pause, out MenuItem copyRawDraft, out MenuItem replacePronoun)
    {
        var menu = new ContextMenu
        {
            FontFamily = ThemeTokens.UiFont,
            FontSize = 13,
            Placement = PlacementMode.MousePoint,
        };

        pause = MakeItem(Strings.TrayPause, () => _c.SetPaused(!_c.Paused));
        copyRawDraft = MakeItem(Strings.TrayCopyRawDraft, () => _c.CopyLastRuleDraft());
        var quickCorrect = MakeItem(Strings.TrayQuickCorrect, () => _c.ShowQuickCorrect());

        replacePronoun = new MenuItem { Header = Strings.TrayReplacePronoun };
        replacePronoun.Items.Add(MakeItem("全部改为“他”并复制", () => _c.CopyLastWithPronoun('他')));
        replacePronoun.Items.Add(MakeItem("全部改为“她”并复制", () => _c.CopyLastWithPronoun('她')));
        replacePronoun.Items.Add(MakeItem("全部改为“它”并复制", () => _c.CopyLastWithPronoun('它')));

        menu.Items.Add(pause);
        menu.Items.Add(copyRawDraft);
        menu.Items.Add(quickCorrect);
        menu.Items.Add(replacePronoun);
        menu.Items.Add(new Separator());
        menu.Items.Add(MakeItem(Strings.TrayHotwords, () => _c.ShowHotwords()));
        menu.Items.Add(MakeItem(Strings.TrayHistory, () => _c.ShowHistory()));
        menu.Items.Add(MakeItem(Strings.TraySettings, () => _c.ShowSettings()));
        menu.Items.Add(MakeItem(Strings.TrayAbout, () => _c.ShowAbout()));
        menu.Items.Add(new Separator());
        menu.Items.Add(MakeItem(Strings.TrayExit, () => _c.Exit()));

        return menu;
    }

    private static MenuItem MakeItem(string header, Action onClick)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => onClick();
        return item;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_disposed) return IntPtr.Zero;

        if (_taskbarCreatedMsg != 0 && (uint)msg == _taskbarCreatedMsg)
        {
            _added = Shell_NotifyIconW(NIM_ADD, ref _nid);
            handled = true;
            return IntPtr.Zero;
        }

        if (msg == WM_TRAYICON)
        {
            int mouseMsg = unchecked((int)(lParam.ToInt64() & 0xFFFF));
            if (mouseMsg == WM_LBUTTONUP)
            {
                _c.ShowSettings();
                handled = true;
            }
            else if (mouseMsg is WM_RBUTTONUP or WM_CONTEXTMENU)
            {
                ShowContextMenu();
                handled = true;
            }
        }
        return IntPtr.Zero;
    }

    private void ShowContextMenu()
    {
        _pause.Header = _c.Paused ? Strings.TrayResume : Strings.TrayPause;
        var rawKey = _c.Config.Effective.RawDraftHotkey;
        _copyRawDraft.Header = string.IsNullOrEmpty(rawKey)
            ? Strings.TrayCopyRawDraft
            : $"{Strings.TrayCopyRawDraft}（{rawKey}）";
        _copyRawDraft.IsEnabled = _c.HasLastRuleDraft;
        _replacePronoun.IsEnabled = _c.HasLastFinalPronoun;

        // Win32 标准做法：先激活隐藏宿主窗口再弹菜单，保证点击桌面空白处时菜单自动关闭
        SetForegroundWindow(_hwndSource.Handle);
        _menu.IsOpen = true;
    }

    public void SetState(TrayState s)
    {
        if (_disposed) return;
        _state = s;
        _nid.hIcon = s switch
        {
            TrayState.Paused => _paused,
            TrayState.Loading => _loadingIcon,
            TrayState.Error => _paused,
            _ => _normal,
        };
        UpdateTooltip();
    }

    public void UpdateTooltip()
    {
        if (_disposed) return;
        var eff = _c.Config.Effective;
        string keyHint = !string.IsNullOrEmpty(eff.Hotkey)
            ? $"按住 {Strings.HotkeyDisplay(eff.Hotkey)} 说话"
            : $"按 {Strings.HotkeyDisplay(eff.ToggleHotkey)} 说话";
        if (!string.IsNullOrEmpty(eff.Hotkey) && !string.IsNullOrEmpty(eff.ToggleHotkey))
            keyHint = $"长按 {Strings.HotkeyDisplay(eff.Hotkey)} / 免按 {Strings.HotkeyDisplay(eff.ToggleHotkey)}";
        string t = _state switch
        {
            TrayState.Paused => Strings.TrayTipPaused,
            TrayState.Loading => Strings.TrayTipLoading,
            TrayState.Error => Strings.AppNameShort + "：" + Strings.ModelLoadFailed,
            _ => $"{Strings.AppNameShort}：{keyHint}",
        };
        _nid.szTip = TruncateTip(t);
        _nid.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP;
        if (_added)
            Shell_NotifyIconW(NIM_MODIFY, ref _nid);
        else
            _added = Shell_NotifyIconW(NIM_ADD, ref _nid);
    }

    private static string TruncateTip(string s) => s.Length > 127 ? s[..127] : s;

    /// <summary>纯 Win32 从嵌入 .ico 资源加载匹配当前系统 DPI 的小图标（零 System.Drawing 依赖）。</summary>
    internal static (IntPtr Handle, bool Owned) LoadEmbeddedIcon(string resourceName)
    {
        try
        {
            using var s = typeof(TrayIcon).Assembly.GetManifestResourceStream(resourceName);
            if (s != null)
            {
                using var ms = new MemoryStream((int)Math.Max(256, s.Length));
                s.CopyTo(ms);
                var bytes = ms.ToArray();
                IntPtr hIcon = CreateIconFromIcoBytes(bytes);
                if (hIcon != IntPtr.Zero) return (hIcon, true);
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"加载托盘图标 {resourceName} 失败，使用系统默认图标: {ex.GetType().Name}");
        }
        return (LoadIconW(IntPtr.Zero, new IntPtr(32512 /* IDI_APPLICATION */)), false);
    }

    /// <summary>解析标准 Windows ICO 二进制并创建匹配系统 SM_CXSMICON 的 HICON。</summary>
    internal static IntPtr CreateIconFromIcoBytes(byte[] icoBytes)
    {
        if (icoBytes == null || icoBytes.Length < 22) return IntPtr.Zero;
        ushort reserved = BitConverter.ToUInt16(icoBytes, 0);
        ushort type = BitConverter.ToUInt16(icoBytes, 2);
        ushort count = BitConverter.ToUInt16(icoBytes, 4);
        if (reserved != 0 || type != 1 || count == 0) return IntPtr.Zero;

        int desiredW = Math.Max(16, GetSystemMetrics(SM_CXSMICON));
        int desiredH = Math.Max(16, GetSystemMetrics(SM_CYSMICON));

        int bestIdx = -1;
        int bestScore = int.MaxValue;
        for (int i = 0; i < count; i++)
        {
            int off = 6 + i * 16;
            if (off + 16 > icoBytes.Length) break;
            int w = icoBytes[off] == 0 ? 256 : icoBytes[off];
            int h = icoBytes[off + 1] == 0 ? 256 : icoBytes[off + 1];
            int bpp = BitConverter.ToUInt16(icoBytes, off + 6);
            int size = BitConverter.ToInt32(icoBytes, off + 8);
            int imgOff = BitConverter.ToInt32(icoBytes, off + 12);
            if (size <= 0 || imgOff < 0 || imgOff + size > icoBytes.Length) continue;
            int score = Math.Abs(w - desiredW) * 10 + Math.Abs(h - desiredH) * 10 - Math.Min(32, bpp);
            if (score < bestScore) { bestScore = score; bestIdx = i; }
        }
        if (bestIdx < 0) return IntPtr.Zero;

        int chosen = 6 + bestIdx * 16;
        int bytesInRes = BitConverter.ToInt32(icoBytes, chosen + 8);
        int imageOffset = BitConverter.ToInt32(icoBytes, chosen + 12);
        var slice = new byte[bytesInRes];
        Buffer.BlockCopy(icoBytes, imageOffset, slice, 0, bytesInRes);
        return CreateIconFromResourceEx(slice, (uint)slice.Length, fIcon: true, dwVer: 0x00030000, desiredW, desiredH, 0);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            _menu.IsOpen = false;
            if (_added)
            {
                Shell_NotifyIconW(NIM_DELETE, ref _nid);
                _added = false;
            }
        }
        catch (Exception ex) { VoiceInput.Core.Log.Debug($"TrayIcon.Dispose notify cleanup failed: {ex.GetType().Name}"); }
        try { _hwndSource.Dispose(); }
        catch (Exception ex) { VoiceInput.Core.Log.Debug($"TrayIcon.Dispose hwnd cleanup failed: {ex.GetType().Name}"); }
        if (_ownNormal && _normal != IntPtr.Zero) DestroyIcon(_normal);
        if (_ownPaused && _paused != IntPtr.Zero) DestroyIcon(_paused);
        if (_ownLoading && _loadingIcon != IntPtr.Zero) DestroyIcon(_loadingIcon);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATAW lpData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CreateIconFromResourceEx(
        byte[] presbits, uint dwResSize, [MarshalAs(UnmanagedType.Bool)] bool fIcon,
        uint dwVer, int cxDesired, int cyDesired, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadIconW(IntPtr hInstance, IntPtr lpIconName);
}
