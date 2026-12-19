using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using VoiceInput.Core;
using VoiceInput.Platform;
using static VoiceInput.App.UiKit;

namespace VoiceInput.App;

/// <summary>
/// v1.9.0 豆包 PC 端极简 4 栏设置中心（纯原生 WPF，零第三方依赖）：
/// <list type="bullet">
/// <item>左侧 4 项清晰导航（语音输入 / 个人词库 / 高级设置 / 关于与隐私；历史记录收归托盘右键，不打扰设置主界）；</item>
/// <item>首屏「语音输入」极致减法，对标豆包一屏看清（Hero 概览 + 长按 F1 / 免按右 Ctrl + 麦克风选择 + 智能文字整理开关，低频排版折入「排版偏好」）；</item>
/// <item>高级页只露常规核心项，全部引擎与专业微调收口在「引擎与专家选项」折叠面板中，100% 保留企业 policy.json 策略锁定兼容。</item>
/// </list>
/// </summary>
public sealed partial class SettingsWindow : Window
{
    private sealed record NavItem(Border Container, Viewbox Icon, TextBlock Label);

    private readonly AppController _c;
    private readonly List<NavItem> _navItems = new();
    private readonly ContentControl _pageHost = new();
    private readonly TextBlock _pageTitle;
    private readonly Border _toastPill;
    private readonly TextBlock _savedToast;
    private readonly DispatcherTimer _toastTimer;
    private int _currentTab;
    private HotkeyRecorderPill? _activeCapture;

    // 跨刷新保持折叠/子标签状态，避免调整子项时意外收起
    private int _heroDemoTab; // 0 = 专词认得准, 1 = 去口吃语气词
    private bool _voiceFormattingExpanded;
    private int _lexiconEditorTab; // 0 = 常用热词, 1 = 强制替换规则
    private bool _perProcessExpanded;
    private bool _expertOptionsExpanded;

    private Action? _refreshCurrentPage;
    private Action? _flushPendingEdits;

    public SettingsWindow(AppController c, int initialTab = 0)
    {
        _c = c;
        double maxW = Math.Max(780, SystemParameters.WorkArea.Width - 48);
        double maxH = Math.Max(600, SystemParameters.WorkArea.Height - 48);
        Style(this, Strings.SettingsTitle, Math.Min(860, maxW), Math.Min(752, maxH));
        // 取消标题栏最大化（全屏）按钮，锁定舒适黄金比例版面，仅保留最小化与关闭
        ResizeMode = ResizeMode.CanMinimize;
        Background = CanvasBg;

        _savedToast = new TextBlock
        {
            Text = "✓ 已自动保存并生效",
            FontSize = 12,
            FontWeight = FontWeights.Medium,
            Foreground = ThemeTokens.Current.SuccessText,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _toastPill = new Border
        {
            Background = ThemeTokens.Current.SuccessSoft,
            BorderBrush = ThemeTokens.Current.SuccessBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(10, 3.5, 10, 3.5),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            Child = _savedToast,
        };
        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2000) };
        _toastTimer.Tick += (_, _) => { _toastTimer.Stop(); _toastPill.Visibility = Visibility.Collapsed; };

        var root = new Grid();
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(196) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // ================= 左侧无缝柔灰导航栏（4 项） =================
        var sidebar = new Border
        {
            Background = SidebarBg,
            Padding = new Thickness(12, 20, 12, 16),
        };
        var sideDock = new DockPanel();

        var brand = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(10, 0, 8, 22) };
        var brandMark = VectorIcons.BrandMark(28);
        brandMark.Margin = new Thickness(0, 0, 10, 0);
        brand.Children.Add(brandMark);
        brand.Children.Add(new TextBlock
        {
            Text = Strings.AppName,
            FontSize = 16.5,
            FontWeight = FontWeights.Bold,
            Foreground = TextPrimary,
            VerticalAlignment = VerticalAlignment.Center,
        });
        DockPanel.SetDock(brand, Dock.Top);
        sideDock.Children.Add(brand);

        // 底部纯白离线信任胶囊
        var offlineBadge = new Border
        {
            Background = CardBg,
            BorderBrush = CardBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = ThemeTokens.RadiusNavPill,
            Padding = new Thickness(12, 10, 12, 10),
            Margin = new Thickness(2, 12, 2, 0),
        };
        var badgeStack = new StackPanel();
        var badgeTop = new StackPanel { Orientation = Orientation.Horizontal };
        badgeTop.Children.Add(new Ellipse
        {
            Width = 7,
            Height = 7,
            Fill = SuccessBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 7, 0),
        });
        badgeTop.Children.Add(new TextBlock
        {
            Text = "全本地 · 数据可控",
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = TextPrimary,
        });
        badgeStack.Children.Add(badgeTop);
        badgeStack.Children.Add(new TextBlock
        {
            Text = $"版本 v{Program.Version}",
            FontSize = 11,
            Foreground = Muted,
            Margin = new Thickness(14, 3, 0, 0),
        });
        offlineBadge.Child = badgeStack;
        DockPanel.SetDock(offlineBadge, Dock.Bottom);
        sideDock.Children.Add(offlineBadge);

        var navStack = new StackPanel();
        var defs = new (Geometry Icon, string Title)[]
        {
            (VectorIcons.Mic, "语音输入"),
            (VectorIcons.Book, "个人词库"),
            (VectorIcons.Sliders, "高级设置"),
            (VectorIcons.Shield, "关于与隐私"),
        };
        for (int i = 0; i < defs.Length; i++)
        {
            int idx = i;
            var item = CreateNavItem(defs[i].Icon, defs[i].Title, idx, () => SelectTab(idx));
            _navItems.Add(item);
            navStack.Children.Add(item.Container);
        }
        sideDock.Children.Add(navStack);
        sidebar.Child = sideDock;
        Grid.SetColumn(sidebar, 0);
        root.Children.Add(sidebar);

        // ================= 右侧亮白内容区 =================
        var rightDock = new DockPanel { Margin = new Thickness(28, 22, 24, 16) };
        var headerGrid = new Grid { Margin = new Thickness(0, 0, 0, 16) };
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _pageTitle = new TextBlock
        {
            FontSize = 20,
            FontWeight = FontWeights.SemiBold,
            Foreground = TextPrimary,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(_pageTitle, 0);
        Grid.SetColumn(_toastPill, 1);
        headerGrid.Children.Add(_pageTitle);
        headerGrid.Children.Add(_toastPill);
        DockPanel.SetDock(headerGrid, Dock.Top);
        rightDock.Children.Add(headerGrid);

        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _pageHost,
            Padding = new Thickness(0, 0, 6, 4),
        };
        rightDock.Children.Add(scroll);
        Grid.SetColumn(rightDock, 1);
        root.Children.Add(rightDock);

        Content = root;

        Action onLearnedChanged = () => Dispatcher.BeginInvoke(() => { if (_currentTab == 1) _refreshCurrentPage?.Invoke(); });
        _c.Learned.Changed += onLearnedChanged;
        Closed += (_, _) =>
        {
            _flushPendingEdits?.Invoke();
            CancelActiveCapture();
            _c.Learned.Changed -= onLearnedChanged;
        };

        SelectTab(Math.Clamp(initialTab, 0, _navItems.Count - 1));
    }

    public void SelectTab(int index)
    {
        _flushPendingEdits?.Invoke();
        _flushPendingEdits = null;
        CancelActiveCapture();
        _currentTab = Math.Clamp(index, 0, _navItems.Count - 1);

        for (int i = 0; i < _navItems.Count; i++)
            ApplyNavVisual(_navItems[i], active: i == _currentTab, hovered: false);

        switch (_currentTab)
        {
            case 0:
                _pageTitle.Text = "语音输入";
                _refreshCurrentPage = () => _pageHost.Content = BuildVoiceInputPage();
                break;
            case 1:
                _pageTitle.Text = "个人词库";
                _refreshCurrentPage = () => _pageHost.Content = BuildLexiconPage();
                break;
            case 2:
                _pageTitle.Text = "高级设置";
                _refreshCurrentPage = () => _pageHost.Content = BuildAdvancedPage();
                break;
            default:
                _pageTitle.Text = "关于与隐私";
                _refreshCurrentPage = () => _pageHost.Content = BuildAboutPage();
                break;
        }
        _refreshCurrentPage?.Invoke();
    }

    private void FlashSaved(string text = "✓ 已自动保存并生效")
    {
        _savedToast.Text = text;
        _savedToast.Foreground = ThemeTokens.Current.SuccessText;
        _toastPill.Background = ThemeTokens.Current.SuccessSoft;
        _toastPill.BorderBrush = ThemeTokens.Current.SuccessBorder;
        _toastPill.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private void FlashWarn(string text)
    {
        _savedToast.Text = text;
        _savedToast.Foreground = DangerBrush;
        _toastPill.Background = ThemeTokens.Current.DangerSoft;
        _toastPill.BorderBrush = ThemeTokens.Current.Danger;
        _toastPill.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private void ApplyConfig(Action<AppConfig> change, string? toast = null)
    {
        _c.Config.Update(change);
        FlashSaved(toast ?? "✓ 已自动保存并生效");
    }

    private bool IsLocked(string key) => _c.Config.IsLocked(key);

    // ================= 折叠容器 & 导航辅助 =================

    private static StackPanel CreateCollapsibleSection(
        string title,
        string? subtitle,
        UIElement content,
        bool initialExpanded,
        Action<bool> onChanged)
    {
        bool expanded = initialExpanded;
        var root = new StackPanel();

        var chevron = VectorIcons.Stroke(VectorIcons.ChevronRight, 14, ThemeTokens.Current.TextMuted, 2.0);
        var rotate = new RotateTransform(expanded ? 90 : 0);
        chevron.RenderTransformOrigin = new Point(0.5, 0.5);
        chevron.RenderTransform = rotate;

        var headerGrid = new Grid();
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var left = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
        left.Children.Add(new TextBlock { Text = title, FontSize = 13.5, FontWeight = FontWeights.Medium, Foreground = TextPrimary });
        if (!string.IsNullOrEmpty(subtitle))
            left.Children.Add(new TextBlock { Text = subtitle, FontSize = 12, Foreground = Muted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) });

        var rightRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var toggleHint = new TextBlock
        {
            Text = expanded ? "收起" : "展开",
            FontSize = 12,
            Foreground = Muted,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 5, 0),
        };
        rightRow.Children.Add(toggleHint);
        rightRow.Children.Add(chevron);

        Grid.SetColumn(left, 0);
        Grid.SetColumn(rightRow, 1);
        headerGrid.Children.Add(left);
        headerGrid.Children.Add(rightRow);

        var headerBtn = new Border
        {
            Background = Brushes.Transparent,
            CornerRadius = ThemeTokens.RadiusControl,
            Padding = new Thickness(4, 3, 6, 3),
            Margin = new Thickness(-4, -3, -6, -3),
            Cursor = Cursors.Hand,
            Child = headerGrid,
        };
        headerBtn.MouseEnter += (_, _) => headerBtn.Background = ThemeTokens.Current.CanvasBg;
        headerBtn.MouseLeave += (_, _) => headerBtn.Background = Brushes.Transparent;

        var bodyHost = new Border
        {
            Visibility = expanded ? Visibility.Visible : Visibility.Collapsed,
            Child = content,
        };

        headerBtn.MouseLeftButtonUp += (_, e) =>
        {
            expanded = !expanded;
            bodyHost.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
            rotate.Angle = expanded ? 90 : 0;
            toggleHint.Text = expanded ? "收起" : "展开";
            onChanged(expanded);
            e.Handled = true;
        };

        root.Children.Add(headerBtn);
        root.Children.Add(bodyHost);
        return root;
    }

    private void BeginCapture(HotkeyRecorderPill pill)
    {
        if (_activeCapture != null && _activeCapture != pill) _activeCapture.CancelCapture();
        _activeCapture = pill;
        _c.Hotkey.SuspendedForCapture = true;
    }

    private void EndCapture(HotkeyRecorderPill pill)
    {
        if (_activeCapture == pill) _activeCapture = null;
        if (_activeCapture == null) _c.Hotkey.SuspendedForCapture = false;
    }

    private void CancelActiveCapture()
    {
        _activeCapture?.CancelCapture();
        _activeCapture = null;
        _c.Hotkey.SuspendedForCapture = false;
    }

    private NavItem CreateNavItem(Geometry iconData, string title, int idx, Action onClick)
    {
        var icon = VectorIcons.Stroke(iconData, 17, ThemeTokens.Current.TextSecondary, 1.8, new Thickness(0, 0, 10, 0));
        var label = new TextBlock
        {
            Text = title,
            FontSize = 14,
            Foreground = TextSecondary,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(icon);
        row.Children.Add(label);

        var border = new Border
        {
            CornerRadius = ThemeTokens.RadiusNavPill,
            Background = Brushes.Transparent,
            Padding = new Thickness(12, 10, 12, 10),
            Margin = new Thickness(0, 0, 0, 4),
            Cursor = Cursors.Hand,
            Child = row,
        };
        var item = new NavItem(border, icon, label);
        border.MouseEnter += (_, _) => { if (_currentTab != idx) ApplyNavVisual(item, active: false, hovered: true); };
        border.MouseLeave += (_, _) => { if (_currentTab != idx) ApplyNavVisual(item, active: false, hovered: false); };
        border.MouseLeftButtonUp += (_, _) => onClick();
        return item;
    }

    private static void ApplyNavVisual(NavItem item, bool active, bool hovered)
    {
        item.Container.Background = active
            ? ThemeTokens.Current.SidebarActiveBg
            : hovered ? ThemeTokens.Current.SidebarHoverBg : Brushes.Transparent;
        item.Label.Foreground = active ? ThemeTokens.Current.TextPrimary : ThemeTokens.Current.TextSecondary;
        item.Label.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        VectorIcons.SetStrokeBrush(item.Icon, active ? ThemeTokens.Current.TextPrimary : ThemeTokens.Current.TextSecondary);
    }

    private static string EnsureNewline(string s) => s.Length > 0 && !s.EndsWith('\n') ? s + "\n" : s;

}
