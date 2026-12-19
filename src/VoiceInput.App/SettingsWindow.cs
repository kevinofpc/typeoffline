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

    private UIElement BuildPerProcessInsertEditor(AppConfig eff)
    {
        bool locked = IsLocked("insertMethodByProcess");
        var root = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };

        var rules = eff.InsertMethodByProcess.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase).ToList();
        if (rules.Count > 0)
        {
            var listBox = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
            foreach (var kv in rules)
            {
                string proc = kv.Key;
                var rowBorder = new Border
                {
                    Background = ThemeTokens.Current.CanvasBg,
                    BorderBrush = CardBorder,
                    BorderThickness = new Thickness(1),
                    CornerRadius = ThemeTokens.RadiusControl,
                    Padding = new Thickness(12, 5, 8, 5),
                    Margin = new Thickness(0, 0, 0, 6),
                };
                var rg = new Grid();
                rg.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                rg.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                rg.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var nameTb = new TextBlock
                {
                    Text = proc,
                    FontSize = 13,
                    FontWeight = FontWeights.Medium,
                    Foreground = TextPrimary,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                var modeCb = InlineCombo(new[]
                {
                    new Choice("clipboard", Strings.InsertClipboard),
                    new Choice("typing", Strings.InsertTyping),
                }, kv.Value, minWidth: 112);
                modeCb.IsEnabled = !locked;
                modeCb.SelectionChanged += (_, _) =>
                {
                    var v = Value(modeCb);
                    if (v != null) ApplyConfig(u => u.InsertMethodByProcess[proc] = v, $"✓ 已更新 {proc} 上屏方式");
                };

                var delBtn = GhostButton("移除", (_, _) =>
                {
                    ApplyConfig(u => u.InsertMethodByProcess.Remove(proc), $"✓ 已移除 {proc} 规则");
                    _refreshCurrentPage?.Invoke();
                }, danger: true);
                delBtn.IsEnabled = !locked;
                delBtn.Margin = new Thickness(6, 0, 0, 0);

                Grid.SetColumn(nameTb, 0);
                Grid.SetColumn(modeCb, 1);
                Grid.SetColumn(delBtn, 2);
                rg.Children.Add(nameTb);
                rg.Children.Add(modeCb);
                rg.Children.Add(delBtn);
                rowBorder.Child = rg;
                listBox.Children.Add(rowBorder);
            }
            root.Children.Add(listBox);
        }

        if (!locked)
        {
            var addGrid = new Grid();
            addGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            addGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            addGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var procBox = new ComboBox
            {
                IsEditable = true,
                Height = 32,
                VerticalContentAlignment = VerticalAlignment.Center,
                ToolTip = "选择运行中的程序或直接输入进程名（例如 wps.exe、oa-client.exe）",
            };
            foreach (var p in SuggestProcessNames(eff.InsertMethodByProcess.Keys))
                procBox.Items.Add(p);

            var newMethodCb = Combo(new[]
            {
                new Choice("typing", Strings.InsertTyping),
                new Choice("clipboard", Strings.InsertClipboard),
            }, eff.InsertMethod == "typing" ? "clipboard" : "typing");
            newMethodCb.MinWidth = 124;
            newMethodCb.Margin = new Thickness(8, 0, 8, 0);

            var addBtn = IconButton(VectorIcons.Plus, "添加规则", (_, _) =>
            {
                var norm = AppConfig.NormalizeProcessName(procBox.Text);
                if (norm == null)
                {
                    FlashWarn("请输入合法的进程名（例如 wps.exe，不含路径符号）");
                    return;
                }
                var m = Value(newMethodCb) ?? "typing";
                _perProcessExpanded = true;
                ApplyConfig(u => u.InsertMethodByProcess[norm] = m, $"✓ 已为 {norm} 指定上屏方式");
                _refreshCurrentPage?.Invoke();
            });

            Grid.SetColumn(procBox, 0);
            Grid.SetColumn(newMethodCb, 1);
            Grid.SetColumn(addBtn, 2);
            addGrid.Children.Add(procBox);
            addGrid.Children.Add(newMethodCb);
            addGrid.Children.Add(addBtn);
            root.Children.Add(addGrid);
        }

        return root;
    }

    private static List<string> SuggestProcessNames(IEnumerable<string> existing)
    {
        var seen = new HashSet<string>(existing, StringComparer.OrdinalIgnoreCase);
        var list = new List<string>();
        string selfName = "";
        try { selfName = Process.GetCurrentProcess().ProcessName + ".exe"; }
        catch (Exception ex) { Log.Debug($"SuggestProcessNames self-process lookup failed: {ex.GetType().Name}"); }

        try
        {
            var running = new List<string>();
            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    if (p.MainWindowHandle == IntPtr.Zero) continue;
                    var norm = AppConfig.NormalizeProcessName(p.ProcessName);
                    if (norm == null || string.Equals(norm, selfName, StringComparison.OrdinalIgnoreCase)) continue;
                    if (seen.Add(norm)) running.Add(norm);
                }
                catch (Exception ex) { Log.Debug($"SuggestProcessNames skipped process: {ex.GetType().Name}"); }
                finally
                {
                    try { p.Dispose(); }
                    catch (Exception ex) { Log.Debug($"SuggestProcessNames process dispose failed: {ex.GetType().Name}"); }
                }
            }
            running.Sort(StringComparer.OrdinalIgnoreCase);
            list.AddRange(running.Take(15));
        }
        catch (Exception ex) { Log.Debug($"SuggestProcessNames process enumeration failed: {ex.GetType().Name}"); }

        foreach (var preset in new[]
        {
            "wps.exe", "et.exe", "wpp.exe", "WINWORD.EXE", "EXCEL.EXE",
            "WXWork.exe", "WeChat.exe", "DingTalk.exe", "msedge.exe", "chrome.exe",
            "mstsc.exe", "WindowsTerminal.exe", "cmd.exe",
        })
        {
            if (seen.Add(preset)) list.Add(preset);
        }
        return list;
    }

    private static string DescribeSaved(AppConfig eff) =>
        SelfTestRunner.Describe(new SelfTestRunner.Outcome(
            eff.SelfTestResults ?? new(), eff.AutoModel,
            eff.PreviewTestResults ?? new(), eff.AutoPreview == true ? eff.AutoPreviewModel : null,
            eff.PolishTestResults ?? new(), eff.AutoPolish == true ? eff.AutoPolishModel : null,
            PreviewDowngradedForPolish: false));

    /// <summary>豆包 PC 端风格无边框柔灰录键胶囊。</summary>
    private sealed class HotkeyRecorderPill : Border
    {
        private readonly string _defaultKey;
        private readonly bool _allowClear;
        private readonly bool _locked;
        private readonly Action<HotkeyRecorderPill> _onBegin;
        private readonly Action<HotkeyRecorderPill> _onEnd;
        private readonly Func<string, bool> _onRecorded;
        private readonly Action<string> _onUnsupported;
        private readonly TextBlock _label;
        private readonly Border _actionBtn;
        private readonly Viewbox _resetIcon;
        private readonly Viewbox _clearIcon;
        private string _currentKey;
        private bool _capturing;
        private bool _hovered;

        public HotkeyRecorderPill(
            string currentKey,
            string defaultKey,
            bool allowClear,
            bool locked,
            Action<HotkeyRecorderPill> onCaptureBegin,
            Action<HotkeyRecorderPill> onCaptureEnd,
            Func<string, bool> onKeyRecorded,
            Action<string> onUnsupportedKey)
        {
            _currentKey = currentKey ?? "";
            _defaultKey = defaultKey;
            _allowClear = allowClear;
            _locked = locked;
            _onBegin = onCaptureBegin;
            _onEnd = onCaptureEnd;
            _onRecorded = onKeyRecorded;
            _onUnsupported = onUnsupportedKey;

            MinWidth = 176;
            Height = 36;
            CornerRadius = ThemeTokens.RadiusControl;
            BorderThickness = new Thickness(1);
            Padding = new Thickness(14, 0, 10, 0);
            Focusable = !locked;
            Cursor = locked ? Cursors.Arrow : Cursors.Hand;
            SnapsToDevicePixels = true;

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            _label = new TextBlock { FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
            _resetIcon = VectorIcons.Stroke(VectorIcons.Refresh, 13.5, ThemeTokens.Current.TextMuted, 1.9);
            _clearIcon = VectorIcons.Stroke(VectorIcons.Close, 13, ThemeTokens.Current.TextMuted, 2.0);
            _actionBtn = new Border
            {
                Background = Brushes.Transparent,
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(5, 4, 5, 4),
                VerticalAlignment = VerticalAlignment.Center,
                Cursor = Cursors.Hand,
            };
            Grid.SetColumn(_label, 0);
            Grid.SetColumn(_actionBtn, 1);
            grid.Children.Add(_label);
            grid.Children.Add(_actionBtn);
            Child = grid;

            _actionBtn.MouseEnter += (_, _) => _actionBtn.Background = ThemeTokens.Current.ControlHoverFill;
            _actionBtn.MouseLeave += (_, _) => _actionBtn.Background = Brushes.Transparent;
            _actionBtn.MouseLeftButtonDown += (_, e) =>
            {
                if (_locked) return;
                e.Handled = true;
                CancelCapture();
                string target = _currentKey.Length > 0 && _allowClear ? "" : _defaultKey;
                if (target != _currentKey && _onRecorded(target))
                {
                    _currentKey = target;
                    UpdateVisual();
                }
            };

            MouseEnter += (_, _) => { _hovered = true; if (!_capturing) UpdateVisual(); };
            MouseLeave += (_, _) => { _hovered = false; if (!_capturing) UpdateVisual(); };
            MouseLeftButtonDown += (_, e) =>
            {
                if (_locked) return;
                if (!_capturing) StartCapture();
                e.Handled = true;
            };

            PreviewKeyDown += OnPillKeyDown;
            PreviewMouseDown += OnPillMouseDown;
            LostKeyboardFocus += (_, _) => { if (_capturing) CancelCapture(); };

            UpdateVisual();
        }

        private void StartCapture()
        {
            _capturing = true;
            _onBegin(this);
            UpdateVisual();
            Keyboard.Focus(this);
        }

        public void CancelCapture()
        {
            if (!_capturing) return;
            _capturing = false;
            _onEnd(this);
            UpdateVisual();
        }

        private void OnPillKeyDown(object sender, KeyEventArgs e)
        {
            if (!_capturing) return;
            e.Handled = true;
            var key = e.Key == Key.System ? e.SystemKey : e.Key;
            if (key == Key.Escape) { CancelCapture(); return; }

            var mapped = MapWpfKey(key);
            if (mapped == null)
            {
                _onUnsupported("支持：F1–F12、右 Ctrl、右 Alt、CapsLock、鼠标侧键 X1/X2（按 Esc 取消）");
                return;
            }
            FinishWithKey(mapped);
        }

        private void OnPillMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (!_capturing) return;
            if (e.ChangedButton == MouseButton.XButton1) { e.Handled = true; FinishWithKey("MouseX1"); }
            else if (e.ChangedButton == MouseButton.XButton2) { e.Handled = true; FinishWithKey("MouseX2"); }
        }

        private void FinishWithKey(string keyName)
        {
            _capturing = false;
            _onEnd(this);
            if (_onRecorded(keyName)) _currentKey = keyName;
            UpdateVisual();
        }

        private void UpdateVisual()
        {
            Opacity = _locked ? 0.5 : 1.0;
            if (_capturing)
            {
                Background = AccentSoft;
                BorderBrush = Accent;
                _label.Text = "请按下快捷键…";
                _label.Foreground = Accent;
                _actionBtn.Visibility = Visibility.Collapsed;
                return;
            }
            Background = _hovered && !_locked ? ControlHoverFill : ControlFill;
            BorderBrush = Brushes.Transparent;
            bool empty = string.IsNullOrEmpty(_currentKey);
            _label.Text = Strings.HotkeyDisplay(_currentKey);
            _label.Foreground = empty ? Muted : TextPrimary;
            _label.FontWeight = empty ? FontWeights.Normal : FontWeights.Medium;

            if (_locked)
            {
                _actionBtn.Visibility = Visibility.Collapsed;
            }
            else if (empty && _defaultKey.Length > 0)
            {
                _actionBtn.Child = _resetIcon;
                _actionBtn.ToolTip = $"恢复默认（{Strings.HotkeyDisplay(_defaultKey)}）";
                _actionBtn.Visibility = Visibility.Visible;
            }
            else if (!empty && _hovered && _allowClear)
            {
                _actionBtn.Child = _clearIcon;
                _actionBtn.ToolTip = "清除该快捷键";
                _actionBtn.Visibility = Visibility.Visible;
            }
            else if (!empty && _hovered && _defaultKey.Length > 0 && _currentKey != _defaultKey)
            {
                _actionBtn.Child = _resetIcon;
                _actionBtn.ToolTip = $"恢复默认（{Strings.HotkeyDisplay(_defaultKey)}）";
                _actionBtn.Visibility = Visibility.Visible;
            }
            else
            {
                _actionBtn.Visibility = Visibility.Collapsed;
            }
        }

        private static string? MapWpfKey(Key key) => key switch
        {
            Key.RightCtrl => "RightCtrl",
            Key.RightAlt => "RightAlt",
            Key.Capital => "CapsLock",
            >= Key.F1 and <= Key.F12 => $"F{key - Key.F1 + 1}",
            _ => null,
        };
    }
}
