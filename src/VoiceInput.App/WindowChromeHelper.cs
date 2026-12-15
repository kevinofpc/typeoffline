using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace VoiceInput.App;

/// <summary>
/// v1.8.0 Windows 11 原生 DWM 窗口外观定制（dwmapi.dll）：
/// 自动同步浅色标题栏背景色、细腻窗口边框色与 Win11 原生圆角；
/// 在 Windows 10 上自动静默降级，绝不抛异常或引入任何第三方依赖。
/// </summary>
public static class WindowChromeHelper
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_BORDER_COLOR = 34;
    private const int DWMWA_CAPTION_COLOR = 35;
    private const int DWMWA_TEXT_COLOR = 36;
    private const int DWMWCP_ROUND = 2;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    /// <summary>在窗口句柄创建后应用现代 Windows 11 原生 DWM 浅色/深色标题栏与圆角。</summary>
    public static void ApplyModernChrome(Window window, Color? captionColor = null, Color? borderColor = null)
    {
        void Apply()
        {
            try
            {
                var hwnd = new WindowInteropHelper(window).Handle;
                if (hwnd == IntPtr.Zero) return;

                var pal = ThemeTokens.Current;
                int darkMode = pal.IsDark ? 1 : 0;
                _ = DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkMode, sizeof(int));

                int corner = DWMWCP_ROUND;
                _ = DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));

                int cap = ToColorRef(captionColor ?? pal.DwmCaptionColor);
                _ = DwmSetWindowAttribute(hwnd, DWMWA_CAPTION_COLOR, ref cap, sizeof(int));

                int bdr = ToColorRef(borderColor ?? pal.DwmBorderColor);
                _ = DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref bdr, sizeof(int));

                int txt = ToColorRef(pal.TextPrimary.Color);
                _ = DwmSetWindowAttribute(hwnd, DWMWA_TEXT_COLOR, ref txt, sizeof(int));
            }
            catch
            {
                // Windows 10 旧版本不支持部分属性时静默忽略
            }
        }

        if (new WindowInteropHelper(window).Handle != IntPtr.Zero) Apply();
        else window.SourceInitialized += (_, _) => Apply();
    }

    private static int ToColorRef(Color c) => c.R | (c.G << 8) | (c.B << 16);
}
