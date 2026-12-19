using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using VoiceInput.Core;
using VoiceInput.Platform;

namespace VoiceInput.App;

/// <summary>
/// v1.9.0 豆包 PC 端同款深黑极简精致悬浮录音胶囊（纯原生 WPF，零第三方依赖）：
/// <list type="bullet">
/// <item>精致小巧全圆角单胶囊（本体高度 32px，宽度约 110px，CornerRadius=16），低存在感零打扰；</item>
/// <item>始终固定在当前焦点所在显示器的正中间下方（任务栏上方约 40 DIP），状态切换围绕屏幕中轴线对称展开不乱飘；</item>
/// <item>阴影层（BitmapCache 静态分离）与 60fps 动画内容层解耦，20 柱彩色声波零 GC 分配；</item>
/// <item>焦点隔离红线：全程 WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TOPMOST | WS_EX_LAYERED | WS_EX_TRANSPARENT + WM_MOUSEACTIVATE=MA_NOACTIVATE。</item>
/// </list>
/// </summary>
public sealed class FloatWindow : Window
{
    private enum Mode { Hidden, Listening, Recognizing, Polishing, Message }

    private const double MinBarHeight = 2.8;
    private const double MaxBarHeight = 16.5;
    private const double BottomHoverDip = 22.0; // 叠加底部 18 DIP 透明阴影边距后，可见胶囊距任务栏约 40 DIP

    private readonly Grid _dotHost;
    private readonly Ellipse _dotHalo;
    private readonly Ellipse _dotCore;
    private readonly StackPanel _wavePanel;
    private readonly Rectangle[] _bars = new Rectangle[DoubaoWaveEnvelope.BarCount];
    private readonly double[] _barHeights = new double[DoubaoWaveEnvelope.BarCount]; // 预分配缓冲：60fps 零 GC
    private readonly StackPanel _pulsePanel;
    private readonly Ellipse[] _pulseDots = new Ellipse[3];
    private readonly TranslateTransform[] _pulseOffsets = new TranslateTransform[3];
    private readonly TextBlock _status;
    private readonly DispatcherTimer _hideTimer;
    private readonly DispatcherTimer _animTimer;
    private readonly DoubaoWaveEnvelope _envelope = new();
    private volatile float _level;
    private int _pulseTick;
    private Mode _mode = Mode.Hidden;
    private IntPtr _hwnd;

    // 保留事件签名以确保与 AppController 兼容（极简胶囊无悬浮按钮，始终鼠标穿透）
    public event Action? StopRequested { add { } remove { } }
    public event Action? CancelRequested { add { } remove { } }

    public FloatWindow()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        Focusable = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        IsHitTestVisible = false;
        Title = Strings.AppNameShort;
        Left = -10000;
        Top = -10000;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Ideal);

        // 1. 提示态微光圆点（仅错误 / 剪贴板回退等非阻塞提示时可见）
        _dotHalo = new Ellipse { Width = 12, Height = 12, Fill = ThemeTokens.CapsuleErrorHalo };
        _dotCore = new Ellipse { Width = 5.5, Height = 5.5, Fill = ThemeTokens.CapsuleErrorDot };
        _dotHost = new Grid
        {
            Width = 12,
            Height = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 7, 0),
            Visibility = Visibility.Collapsed,
        };
        _dotHost.Children.Add(_dotHalo);
        _dotHost.Children.Add(_dotCore);

        // 2. 豆包同款 20 柱青→天蓝→宝蓝精致细声波（总宽 84px，录音态胶囊总尺寸约 110×32px）
        _wavePanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Height = 18,
        };
        var waveBrushes = ThemeTokens.BuildDoubaoWaveBrushes(DoubaoWaveEnvelope.BarCount);
        for (int i = 0; i < _bars.Length; i++)
        {
            _bars[i] = new Rectangle
            {
                Width = 2.0,
                Height = MinBarHeight,
                Fill = waveBrushes[i],
                RadiusX = 1.0,
                RadiusY = 1.0,
                Margin = new Thickness(1.1, 0, 1.1, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            _wavePanel.Children.Add(_bars[i]);
        }

        // 3. AI 思考流光三点（识别中 / 智能整理中）
        _pulsePanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 7, 0),
            Visibility = Visibility.Collapsed,
        };
        SolidColorBrush[] dotBrushes = { ThemeTokens.CapsuleDotCyan, ThemeTokens.CapsuleDotSky, ThemeTokens.CapsuleDotRoyal };
        for (int i = 0; i < _pulseDots.Length; i++)
        {
            var tf = new TranslateTransform(0, 0);
            _pulseOffsets[i] = tf;
            _pulseDots[i] = new Ellipse
            {
                Width = 4.5,
                Height = 4.5,
                Fill = dotBrushes[i],
                Margin = new Thickness(1.8, 0, 1.8, 0),
                Opacity = 0.45,
                VerticalAlignment = VerticalAlignment.Center,
                RenderTransform = tf,
            };
            _pulsePanel.Children.Add(_pulseDots[i]);
        }

        // 4. 状态文字（识别中 / 智能整理中 / 非阻塞提示；录音中隐藏）
        _status = new TextBlock
        {
            FontSize = 12,
            FontWeight = FontWeights.Medium,
            Foreground = ThemeTokens.CapsuleText,
            VerticalAlignment = VerticalAlignment.Center,
            FontFamily = ThemeTokens.UiFont,
            MaxWidth = 320,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Visibility = Visibility.Collapsed,
        };

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        row.Children.Add(_dotHost);
        row.Children.Add(_wavePanel);
        row.Children.Add(_pulsePanel);
        row.Children.Add(_status);

        // 阴影静态底板（BitmapCache 缓存，与 60fps 声波内容完全解耦）
        var shadowPlate = new Border
        {
            Background = ThemeTokens.CapsuleBg,
            CornerRadius = new CornerRadius(16),
            Effect = new DropShadowEffect
            {
                BlurRadius = 16,
                ShadowDepth = 4,
                Direction = 270,
                Opacity = 0.30,
                Color = Colors.Black,
            },
            CacheMode = new BitmapCache(),
        };

        // 表面微亮描边 + 动画内容层（精致 32px 胶囊本体高度）
        var contentLayer = new Border
        {
            Background = Brushes.Transparent,
            BorderBrush = ThemeTokens.CapsuleRim,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(16),
            Height = 32,
            MinWidth = 104,
            Padding = new Thickness(13, 0, 13, 0),
            Child = row,
        };

        // 外层预留透明安全边距（16px 左右、10px 上、18px 下），保证漫反射阴影零切边
        var capsuleRoot = new Grid
        {
            Margin = new Thickness(16, 10, 16, 18),
        };
        capsuleRoot.Children.Add(shadowPlate);
        capsuleRoot.Children.Add(contentLayer);
        Content = capsuleRoot;

        _hideTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _hideTimer.Tick += (_, _) => { _hideTimer.Stop(); HideNow(); };

        // 目标 ~60fps 丝滑声波与微动效
        _animTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(16) };
        _animTimer.Tick += (_, _) => OnAnimTick();

        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            ApplyExtendedStyle();
            HwndSource.FromHwnd(_hwnd)?.AddHook(WndProc);
        };
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_MOUSEACTIVATE)
        {
            handled = true;
            return new IntPtr(MA_NOACTIVATE);
        }
        return IntPtr.Zero;
    }

    private void ApplyExtendedStyle()
    {
        IsHitTestVisible = false;
        if (_hwnd == IntPtr.Zero) return;
        long ex = GetWindowLongPtr(_hwnd, GWL_EXSTYLE).ToInt64();
        ex |= WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TOPMOST | WS_EX_LAYERED | WS_EX_TRANSPARENT;
        SetWindowLongPtr(_hwnd, GWL_EXSTYLE, new IntPtr(ex));
        SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
    }

    /// <summary>预先创建窗口句柄，首次唤起零延迟无卡顿。</summary>
    public void Prepare()
    {
        Show();
        Hide();
    }

    public bool IsShowing => _mode != Mode.Hidden;

    /// <summary>进入录音态（长按与免按统一极简小胶囊：深黑底 + 20 柱彩色实时声波，固定于屏幕正中下方）。</summary>
    public void ShowListening(string status, bool showLevel = true, bool interactiveHandsFree = false)
    {
        _hideTimer.Stop();
        _mode = Mode.Listening;
        ApplyExtendedStyle();

        _dotHost.Visibility = Visibility.Collapsed;
        _pulsePanel.Visibility = Visibility.Collapsed;
        _status.Visibility = Visibility.Collapsed;
        _wavePanel.Visibility = Visibility.Visible;

        _level = 0f;
        _envelope.Reset();
        for (int i = 0; i < _bars.Length; i++) _bars[i].Height = MinBarHeight;

        _animTimer.Start();
        Present();
    }

    public void SetLevel(float rms) => _level = rms;

    /// <summary>保持接口兼容（极简胶囊不展示悬浮预览气泡）。</summary>
    public void SetPreview(string text) { }

    public void ShowRecognizing()
    {
        _hideTimer.Stop();
        _mode = Mode.Recognizing;
        ApplyExtendedStyle();

        _dotHost.Visibility = Visibility.Collapsed;
        _wavePanel.Visibility = Visibility.Collapsed;
        _pulsePanel.Visibility = Visibility.Visible;
        _status.Text = Strings.Recognizing;
        _status.Foreground = ThemeTokens.CapsuleText;
        _status.Visibility = Visibility.Visible;

        _pulseTick = 0;
        _animTimer.Start();
        Present();
    }

    public void ShowPolishing()
    {
        if (_mode == Mode.Listening) return;
        _hideTimer.Stop();
        bool wasBusy = _mode is Mode.Recognizing or Mode.Polishing;
        _mode = Mode.Polishing;
        ApplyExtendedStyle();

        _dotHost.Visibility = Visibility.Collapsed;
        _wavePanel.Visibility = Visibility.Collapsed;
        _pulsePanel.Visibility = Visibility.Visible;
        _status.Text = "智能整理中…";
        _status.Foreground = ThemeTokens.CapsuleText;
        _status.Visibility = Visibility.Visible;

        if (!wasBusy)
        {
            _pulseTick = 0;
            _animTimer.Start();
        }
        Present();
    }

    public void ShowMessage(string text, bool error = false, int ms = 2000)
    {
        _animTimer.Stop();
        _mode = Mode.Message;
        ApplyExtendedStyle();

        _wavePanel.Visibility = Visibility.Collapsed;
        _pulsePanel.Visibility = Visibility.Collapsed;

        bool isSuccess = !error && (text.Contains("复制") || text.Contains("成功"));
        _dotCore.Fill = error ? ThemeTokens.CapsuleErrorDot : isSuccess ? ThemeTokens.CapsuleSuccessDot : ThemeTokens.CapsuleNeutralDot;
        _dotHalo.Fill = error ? ThemeTokens.CapsuleErrorHalo : isSuccess ? ThemeTokens.CapsuleSuccessHalo : ThemeTokens.CapsuleNeutralHalo;
        _dotHost.Visibility = Visibility.Visible;

        _status.Text = text;
        _status.Foreground = ThemeTokens.CapsuleText;
        _status.Visibility = Visibility.Visible;

        Present();
        _hideTimer.Stop();
        _hideTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(800, ms));
        _hideTimer.Start();
    }

    public void HideNow()
    {
        _hideTimer.Stop();
        _animTimer.Stop();
        _mode = Mode.Hidden;
        _envelope.Reset();
        Hide();
    }

    private void OnAnimTick()
    {
        if (_mode == Mode.Listening)
        {
            _envelope.FillHeights(_level, _barHeights, minHeight: MinBarHeight, maxHeight: MaxBarHeight);
            for (int i = 0; i < _bars.Length; i++)
                _bars[i].Height = _barHeights[i];
        }
        else if (_mode is Mode.Recognizing or Mode.Polishing)
        {
            _pulseTick++;
            double speed = _mode == Mode.Polishing ? 0.16 : 0.13;
            double phase = _pulseTick * speed;
            for (int i = 0; i < _pulseDots.Length; i++)
            {
                double s = 0.5 + 0.5 * Math.Sin(phase - i * 0.95);
                _pulseDots[i].Opacity = 0.28 + 0.72 * s;
                _pulseOffsets[i].Y = -1.6 * s;
            }
        }
    }

    private void Present()
    {
        if (!IsVisible) Show();
        UpdateLayout();
        Reposition();
    }

    /// <summary>v1.9.0 固定居中于当前焦点所在显示器工作区正中间下方（完整兼容多屏与 100%–200% DPI）。</summary>
    private void Reposition()
    {
        if (_hwnd == IntPtr.Zero) return;
        IntPtr fgWin = IntPtr.Zero;
        try { fgWin = ForegroundWindow.Get().Window; }
        catch (Exception ex) { VoiceInput.Core.Log.Debug($"FloatWindow.Reposition foreground query failed: {ex.GetType().Name}"); }

        GetWindowRect(_hwnd, out var r);
        int w = Math.Max(1, r.Right - r.Left);
        int h = Math.Max(1, r.Bottom - r.Top);

        var rawArea = ForegroundWindow.CurrentWorkArea(fgWin);
        var area = new IntRect(rawArea.Left, rawArea.Top, rawArea.Right, rawArea.Bottom);

        double dpiScale = 1.0;
        try { dpiScale = Math.Max(1.0, VisualTreeHelper.GetDpi(this).DpiScaleY); }
        catch (Exception ex) { VoiceInput.Core.Log.Debug($"FloatWindow.Reposition DPI query failed: {ex.GetType().Name}"); }
        int bottomMarginPx = (int)Math.Round(BottomHoverDip * dpiScale);

        var (x, y) = FloatPositioner.ComputeBottomCenter(area, w, h, bottomMarginPx);
        SetWindowPos(_hwnd, HWND_TOPMOST, x, y, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
    }

    // ---- Win32 ----
    private const int GWL_EXSTYLE = -20;
    private const int WM_MOUSEACTIVATE = 0x0021;
    private const int MA_NOACTIVATE = 3;
    private const long WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80, WS_EX_TOPMOST = 0x8, WS_EX_NOACTIVATE = 0x08000000, WS_EX_LAYERED = 0x80000;
    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10, SWP_FRAMECHANGED = 0x20, SWP_SHOWWINDOW = 0x40;

    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr v);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int X, int Y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT r);
}
