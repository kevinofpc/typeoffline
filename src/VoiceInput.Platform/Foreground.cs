using System.Runtime.InteropServices;
using System.Text;

namespace VoiceInput.Platform;

/// <summary>当前焦点窗口信息（FR-28：输入到上屏那一刻的焦点位置）。</summary>
public sealed record ForegroundInfo(
    IntPtr Window,
    IntPtr Focus,
    IntPtr CaretWindow,
    string ClassName,
    uint ProcessId,
    string? ProcessName,
    bool IsElevated,
    (int X, int Y, int H)? CaretScreen)
{
    /// <summary>没有可输入的焦点：没有前台窗口、前台是桌面/任务栏，或前台窗口里没有焦点控件。</summary>
    public bool HasInputFocus =>
        Window != IntPtr.Zero && Focus != IntPtr.Zero &&
        ClassName is not ("Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "NotifyIconOverflowWindow" or "TaskListThumbnailWnd");
}

public static class ForegroundWindow
{
    public static ForegroundInfo Get()
    {
        IntPtr fg = Native.GetForegroundWindow();
        string cls = ClassOf(fg);
        uint tid = fg == IntPtr.Zero ? 0 : Native.GetWindowThreadProcessId(fg, out uint pid0);
        uint pid = 0;
        if (fg != IntPtr.Zero) Native.GetWindowThreadProcessId(fg, out pid);
        var gti = new Native.GUITHREADINFO { cbSize = Marshal.SizeOf<Native.GUITHREADINFO>() };
        IntPtr focus = IntPtr.Zero, caretWnd = IntPtr.Zero;
        (int, int, int)? caret = null;
        if (tid != 0 && Native.GetGUIThreadInfo(tid, ref gti))
        {
            focus = gti.hwndFocus;
            caretWnd = gti.hwndCaret;
            var r = gti.rcCaret;
            if (caretWnd != IntPtr.Zero && (r.Bottom - r.Top) > 0)
            {
                // PRD 6.5：rcCaret 是客户区坐标，换算成屏幕坐标
                var pt = new Native.POINT { X = r.Left, Y = r.Bottom };
                if (Native.ClientToScreen(caretWnd, ref pt)) caret = (pt.X, pt.Y, r.Bottom - r.Top);
            }
        }
        // 有些程序（部分浏览器、Electron）GUITHREADINFO 里没有焦点控件，但前台窗口本身可以接收输入
        if (focus == IntPtr.Zero && fg != IntPtr.Zero && IsKnownSelfFocusClass(cls)) focus = fg;
        string? name = ProcessNameOf(pid);
        return new ForegroundInfo(fg, focus, caretWnd, cls, pid, name, IsProcessElevated(pid), caret);
    }

    private static bool IsKnownSelfFocusClass(string cls) =>
        cls.StartsWith("Chrome_WidgetWin", StringComparison.Ordinal) || cls == "MozillaWindowClass" ||
        cls.StartsWith("ApplicationFrameWindow", StringComparison.Ordinal) || cls.StartsWith("Windows.UI.Core", StringComparison.Ordinal);

    public static string ClassOf(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return "";
        var sb = new StringBuilder(256);
        return Native.GetClassName(hwnd, sb, sb.Capacity) > 0 ? sb.ToString() : "";
    }

    public static string? ProcessNameOf(uint pid)
    {
        if (pid == 0) return null;
        IntPtr h = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            var sb = new StringBuilder(1024);
            int size = sb.Capacity;
            return Native.QueryFullProcessImageName(h, 0, sb, ref size) ? Path.GetFileName(sb.ToString()) : null;
        }
        finally { Native.CloseHandle(h); }
    }

    /// <summary>当前进程的完整性级别（RID）。</summary>
    public static int CurrentIntegrity => _currentIntegrity.Value;
    private static readonly Lazy<int> _currentIntegrity = new(() => IntegrityOf(Native.GetCurrentProcess(), owned: false) ?? 0x2000);

    /// <summary>
    /// FR-29 目标进程是否比本程序权限高（以管理员身份运行）。打不开目标进程令牌时（受保护进程），也按“更高”处理。
    /// </summary>
    public static bool IsProcessElevated(uint pid)
    {
        if (pid == 0) return false;
        IntPtr h = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return Marshal.GetLastWin32Error() == 5; // ERROR_ACCESS_DENIED
        int? il = IntegrityOf(h, owned: true);
        if (il == null) return true;
        return il.Value > CurrentIntegrity;
    }

    private static int? IntegrityOf(IntPtr process, bool owned)
    {
        try
        {
            if (!Native.OpenProcessToken(process, Native.TOKEN_QUERY, out IntPtr token)) return null;
            try
            {
                Native.GetTokenInformation(token, Native.TokenIntegrityLevel, IntPtr.Zero, 0, out int len);
                if (len <= 0) return null;
                IntPtr buf = Marshal.AllocHGlobal(len);
                try
                {
                    if (!Native.GetTokenInformation(token, Native.TokenIntegrityLevel, buf, len, out _)) return null;
                    IntPtr sid = Marshal.ReadIntPtr(buf); // TOKEN_MANDATORY_LABEL.Label.Sid
                    int count = Marshal.ReadByte(Native.GetSidSubAuthorityCount(sid));
                    return Marshal.ReadInt32(Native.GetSidSubAuthority(sid, (uint)(count - 1)));
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
            finally { Native.CloseHandle(token); }
        }
        finally { if (owned) Native.CloseHandle(process); }
    }

    /// <summary>鼠标所在屏幕的工作区（物理像素）。</summary>
    public static (int Left, int Top, int Right, int Bottom) WorkAreaAt(int x, int y)
    {
        var mon = Native.MonitorFromPoint(new Native.POINT { X = x, Y = y }, 2 /* MONITOR_DEFAULTTONEAREST */);
        var mi = new Native.MONITORINFO { cbSize = Marshal.SizeOf<Native.MONITORINFO>() };
        if (Native.GetMonitorInfo(mon, ref mi)) return (mi.rcWork.Left, mi.rcWork.Top, mi.rcWork.Right, mi.rcWork.Bottom);
        return (0, 0, 1920, 1080);
    }

    /// <summary>当前屏幕：前台窗口所在屏幕，没有前台窗口时用鼠标所在屏幕。</summary>
    public static (int Left, int Top, int Right, int Bottom) CurrentWorkArea(IntPtr fg)
    {
        IntPtr mon = fg != IntPtr.Zero ? Native.MonitorFromWindow(fg, 2) : IntPtr.Zero;
        if (mon == IntPtr.Zero) { Native.GetCursorPos(out var p); return WorkAreaAt(p.X, p.Y); }
        var mi = new Native.MONITORINFO { cbSize = Marshal.SizeOf<Native.MONITORINFO>() };
        if (Native.GetMonitorInfo(mon, ref mi)) return (mi.rcWork.Left, mi.rcWork.Top, mi.rcWork.Right, mi.rcWork.Bottom);
        return (0, 0, 1920, 1080);
    }
}
