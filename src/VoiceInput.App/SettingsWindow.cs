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
public sealed class SettingsWindow : Window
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

    // ================= Page 0: 语音输入（对标豆包一屏极简呼吸感） =================

    private UIElement BuildVoiceInputPage()
    {
        var eff = _c.Config.Effective;
        var page = new StackPanel();

        // Card 1: 豆包风纯白 Hero 概览卡
        page.Children.Add(BuildHeroBannerCard(eff));

        // Card 2: 语音输入模式（仅留长按 F1 + 免按右 Ctrl 两行核心）
        var modeStack = new StackPanel();
        modeStack.Children.Add(new TextBlock
        {
            Text = "语音输入模式",
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = TextPrimary,
            Margin = new Thickness(0, 0, 0, 2),
        });
        modeStack.Children.Add(CardDivider(10));

        var modeHint = new TextBlock
        {
            FontSize = 11.5,
            Foreground = DangerBrush,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 0),
            Visibility = Visibility.Collapsed,
        };

        var holdPill = new HotkeyRecorderPill(
            currentKey: eff.Hotkey,
            defaultKey: "F1",
            allowClear: !string.IsNullOrEmpty(eff.ToggleHotkey),
            locked: IsLocked("hotkey"),
            onCaptureBegin: BeginCapture,
            onCaptureEnd: EndCapture,
            onKeyRecorded: key =>
            {
                modeHint.Visibility = Visibility.Collapsed;
                if (key.Length > 0 && string.Equals(key, _c.Config.Effective.ToggleHotkey, StringComparison.OrdinalIgnoreCase))
                {
                    modeHint.Text = "长按模式与免按模式不能设为同一个快捷键，请选择其他按键。";
                    modeHint.Visibility = Visibility.Visible;
                    return false;
                }
                if (key.Length == 0 && string.IsNullOrEmpty(_c.Config.Effective.ToggleHotkey))
                {
                    modeHint.Text = "长按模式与免按模式至少需保留一种触发方式。";
                    modeHint.Visibility = Visibility.Visible;
                    return false;
                }
                ApplyConfig(u => u.Hotkey = key);
                _refreshCurrentPage?.Invoke();
                return true;
            },
            onUnsupportedKey: msg =>
            {
                modeHint.Text = msg;
                modeHint.Visibility = Visibility.Visible;
            });

        var togglePill = new HotkeyRecorderPill(
            currentKey: eff.ToggleHotkey,
            defaultKey: "RightCtrl",
            allowClear: !string.IsNullOrEmpty(eff.Hotkey),
            locked: IsLocked("toggleHotkey"),
            onCaptureBegin: BeginCapture,
            onCaptureEnd: EndCapture,
            onKeyRecorded: key =>
            {
                modeHint.Visibility = Visibility.Collapsed;
                if (key.Length > 0 && string.Equals(key, _c.Config.Effective.Hotkey, StringComparison.OrdinalIgnoreCase))
                {
                    modeHint.Text = "免按模式与长按模式不能设为同一个快捷键，请选择其他按键。";
                    modeHint.Visibility = Visibility.Visible;
                    return false;
                }
                if (key.Length == 0 && string.IsNullOrEmpty(_c.Config.Effective.Hotkey))
                {
                    modeHint.Text = "长按模式与免按模式至少需保留一种触发方式。";
                    modeHint.Visibility = Visibility.Visible;
                    return false;
                }
                ApplyConfig(u => u.ToggleHotkey = key);
                _refreshCurrentPage?.Invoke();
                return true;
            },
            onUnsupportedKey: msg =>
            {
                modeHint.Text = msg;
                modeHint.Visibility = Visibility.Visible;
            });

        modeStack.Children.Add(SettingRow("长按模式", "按住说话，松手结束", holdPill, IsLocked("hotkey")));
        modeStack.Children.Add(CardDivider(14));
        modeStack.Children.Add(SettingRow("免按模式", "按一次开始说话，再按快捷键结束", togglePill, IsLocked("toggleHotkey")));

        // 仅当用户手动清空免按键时，才露出“双击长按进入免按”兜底开关
        if (string.IsNullOrEmpty(eff.ToggleHotkey) && !string.IsNullOrEmpty(eff.Hotkey))
        {
            modeStack.Children.Add(CardDivider(14));
            var dblSwitch = new ToggleSwitch(eff.DoubleTapForToggle);
            dblSwitch.Toggled += on => ApplyConfig(u => u.DoubleTapForToggle = on);
            modeStack.Children.Add(SettingRow(
                "双击长按键进入免按模式",
                $"连按两次 {Strings.HotkeyDisplay(eff.Hotkey)} 开始连续说话，再按结束",
                dblSwitch, IsLocked("doubleTapForToggle")));
        }

        modeStack.Children.Add(modeHint);
        page.Children.Add(Card(modeStack, padding: new Thickness(20, 16, 20, 16)));

        // Card 3: 麦克风与办公抗干扰（麦克风选择 + 三档拾音抗干扰 + 按需 5 秒主说话人声纹锁）
        var micStack = new StackPanel();
        var mics = new List<Choice> { new("default", "自动检测") };
        mics.AddRange(MicrophoneCapture.ListDevices().Distinct().Select(n => new Choice(n, n)));
        if (eff.Microphone != "default" && mics.All(m => m.Value != eff.Microphone))
            mics.Add(new Choice(eff.Microphone, eff.Microphone + "（未连接）"));
        var micCombo = InlineCombo(mics, eff.Microphone, minWidth: 120, maxWidth: 280);
        micCombo.SelectionChanged += (_, _) => { var v = Value(micCombo); if (v != null) ApplyConfig(u => u.Microphone = v); };
        micStack.Children.Add(SettingRow("麦克风选择", null, micCombo, IsLocked("microphone")));
        micStack.Children.Add(CardDivider());

        var noiseCombo = InlineCombo(new[]
        {
            new Choice("office", "标准办公（推荐）"),
            new Choice("quiet", "安静环境（高灵敏）"),
            new Choice("strong", "强抗干扰（近场模式）"),
        }, eff.NoiseSuppressionMode, minWidth: 168);
        noiseCombo.SelectionChanged += (_, _) =>
        {
            var v = Value(noiseCombo);
            if (v != null) ApplyConfig(u => u.NoiseSuppressionMode = v);
        };
        micStack.Children.Add(SettingRow(
            "拾音抗干扰",
            "自动过滤键盘声、空调噪音与远场闲聊，安静不乱出字",
            noiseCombo, IsLocked("noiseSuppressionMode")));
        micStack.Children.Add(CardDivider());

        bool speakerActive = eff.SpeakerLockEnabled && _c.SpeakerGuard.HasProfile;
        bool speakerModelReady = _c.SpeakerGuard.IsModelAvailable;
        var speakerControlPanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (speakerActive && !IsLocked("speakerLockEnabled"))
        {
            var reEnrollBtn = IconButton(VectorIcons.Refresh, "重录", (_, _) =>
            {
                var dlg = new SpeakerEnrollWindow(_c) { Owner = this };
                if (dlg.ShowDialog() == true)
                {
                    ApplyConfig(u => u.SpeakerLockEnabled = true, "✓ 本机声纹已重新建档并生效");
                    _refreshCurrentPage?.Invoke();
                }
            }, ghost: true);
            reEnrollBtn.Margin = new Thickness(0, 0, 8, 0);
            speakerControlPanel.Children.Add(reEnrollBtn);
        }
        var speakerSwitch = new ToggleSwitch(speakerActive) { IsEnabled = speakerModelReady && !IsLocked("speakerLockEnabled") };
        speakerSwitch.Toggled += on =>
        {
            if (on)
            {
                if (!_c.SpeakerGuard.HasProfile)
                {
                    var dlg = new SpeakerEnrollWindow(_c) { Owner = this };
                    if (dlg.ShowDialog() == true)
                    {
                        ApplyConfig(u => u.SpeakerLockEnabled = true, "✓ 已开启“只听我的声音”");
                    }
                    _refreshCurrentPage?.Invoke();
                }
                else
                {
                    ApplyConfig(u => u.SpeakerLockEnabled = true, "✓ 已开启“只听我的声音”");
                    _refreshCurrentPage?.Invoke();
                }
            }
            else
            {
                _c.SpeakerGuard.Clear();
                ApplyConfig(u => u.SpeakerLockEnabled = false, "✓ 已关闭并物理删除本机声纹特征");
                _refreshCurrentPage?.Invoke();
            }
        };
        speakerControlPanel.Children.Add(speakerSwitch);
        string speakerDesc = !speakerModelReady
            ? "未检测到本地声纹模型，请联系管理员检查安装目录"
            : speakerActive
                ? $"已开启本机声纹锁定（有效样本 {_c.SpeakerGuard.ProfileSnapshot?.SampleSeconds:F1} 秒 · 仅存本机特征，关闭即删除）"
                : "默认关闭；花 5 秒录一段自己的声音，屏蔽旁边同事说话（不存录音）";
        micStack.Children.Add(SettingRow(
            "只听我的声音",
            speakerDesc,
            speakerControlPanel, IsLocked("speakerLockEnabled")));

        var micHealth = _c.GetMicHealth();
        if (micHealth.SuggestKeepMicOpen && !eff.KeepMicOpen && !IsLocked("keepMicOpen") && !string.IsNullOrEmpty(micHealth.AdviceMessage))
        {
            var advGrid = new Grid();
            advGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            advGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            advGrid.Children.Add(new TextBlock
            {
                Text = "⚠ " + micHealth.AdviceMessage,
                FontSize = 12,
                Foreground = ThemeTokens.Current.WarningText,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 10, 0),
            });
            var quickEnable = UiKit.Button("一键防吞字", (_, _) =>
            {
                ApplyConfig(u => u.KeepMicOpen = true, "✓ 已开启保持麦克风常开防吞字");
                _refreshCurrentPage?.Invoke();
            });
            quickEnable.Margin = new Thickness(0);
            Grid.SetColumn(quickEnable, 1);
            advGrid.Children.Add(quickEnable);
            micStack.Children.Add(new Border
            {
                Background = ThemeTokens.Current.WarningSoft,
                BorderBrush = ThemeTokens.Current.WarningBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = ThemeTokens.RadiusControl,
                Padding = new Thickness(12, 8, 12, 8),
                Margin = new Thickness(0, 12, 0, 0),
                Child = advGrid,
            });
        }
        page.Children.Add(Card(micStack, padding: new Thickness(20, 14, 20, 14)));

        // Card 4: 智能文字整理（主开关 + 默认折叠的「排版偏好」）
        var polishStack = new StackPanel();
        var polishToggle = new ToggleSwitch(eff.PolishEnabled != "off");
        polishToggle.Toggled += on =>
        {
            ApplyConfig(u => u.PolishEnabled = on ? "auto" : "off");
            _refreshCurrentPage?.Invoke();
        };
        polishStack.Children.Add(SettingRow(
            "智能文字整理",
            "自动纠错、去掉口吃语气词与补齐标点（右键托盘可随时复制原稿）",
            polishToggle, IsLocked("polishEnabled")));

        // 轻量可折叠「排版偏好」（默认收起，只放 3 个最高频排版项）
        var fmtContent = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        var punctCombo = InlineCombo(new[]
        {
            new Choice("full", "保留全量标点"),
            new Choice("scene_auto", "智能场景自适应"),
            new Choice("no_trailing", "句末不加标点"),
            new Choice("space_instead", "空格代替标点"),
        }, eff.PunctuationMode, minWidth: 148);
        punctCombo.SelectionChanged += (_, _) =>
        {
            var v = Value(punctCombo);
            if (v != null) ApplyConfig(u => { u.PunctuationMode = v; u.RemoveTrailingPeriod = v == "no_trailing"; });
        };
        fmtContent.Children.Add(SettingRow("标点风格", "智能场景自动按软件适配：聊天省句末句号、文档全标点、表格空格分隔", punctCombo, IsLocked("punctuationMode") || IsLocked("removeTrailingPeriod")));
        fmtContent.Children.Add(CardDivider(10));

        var paraCombo = InlineCombo(new[]
        {
            new Choice("compact", "紧凑连写"),
            new Choice("auto", "自动分段"),
        }, eff.ParagraphMode, minWidth: 120);
        paraCombo.SelectionChanged += (_, _) => { var v = Value(paraCombo); if (v != null) ApplyConfig(u => u.ParagraphMode = v); };
        fmtContent.Children.Add(SettingRow("长口述分段", "长段语音遇到条目词或长句群时自动换行", paraCombo, IsLocked("paragraphMode")));
        fmtContent.Children.Add(CardDivider(10));

        var spaceSwitch = new ToggleSwitch(eff.SpaceBetweenCjkAndLatin);
        spaceSwitch.Toggled += on => ApplyConfig(u => u.SpaceBetweenCjkAndLatin = on);
        fmtContent.Children.Add(SettingRow("中英文与数字间加空格", "公文排版默认关闭", spaceSwitch, IsLocked("spaceBetweenCjkAndLatin")));

        polishStack.Children.Add(CardDivider(11));
        polishStack.Children.Add(CreateCollapsibleSection(
            "排版偏好",
            "标点风格、自动分段与中英空格",
            fmtContent,
            _voiceFormattingExpanded,
            exp => _voiceFormattingExpanded = exp));

        page.Children.Add(Card(polishStack));
        return page;
    }

    private Border BuildHeroBannerCard(AppConfig eff)
    {
        bool ready = !_c.IsLoading && _c.CurrentModelName != null;
        var root = new StackPanel();

        // 顶部行：左（状态徽标 + 统一主口号 + 核心说明），右（专词认得准 / 去口吃语气词 切换胶囊）
        var topGrid = new Grid { Margin = new Thickness(0, 0, 0, 14) };
        topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var headerLeft = new StackPanel { Margin = new Thickness(0, 0, 14, 0) };
        var statusPill = StatusBadge(
            ready ? "本地离线引擎已就绪" : "正在后台加载模型…",
            ready ? ThemeTokens.Current.SuccessSoft : ThemeTokens.Current.WarningSoft,
            ready ? ThemeTokens.Current.SuccessBorder : ThemeTokens.Current.WarningBorder,
            ready ? ThemeTokens.Current.SuccessText : ThemeTokens.Current.WarningText,
            ready ? ThemeTokens.Current.Success : ThemeTokens.Freeze(0xF5, 0x9E, 0x0B));
        statusPill.HorizontalAlignment = HorizontalAlignment.Left;
        statusPill.Margin = new Thickness(0, 0, 0, 8);
        headerLeft.Children.Add(statusPill);

        headerLeft.Children.Add(new TextBlock
        {
            Text = "全本地语音输入，数据安全可控",
            FontSize = 17,
            FontWeight = FontWeights.SemiBold,
            Foreground = TextPrimary,
        });
        headerLeft.Children.Add(new TextBlock
        {
            Text = "全过程在本地电脑完成，不联网、不上传，数据始终留在自己电脑里",
            FontSize = 12,
            Foreground = Muted,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 0),
        });

        // 右上角场景切换胶囊（对齐官网：专词认得准 / 去口吃语气词）
        var tabShell = new Border
        {
            Background = ThemeTokens.Freeze(0xF4, 0xF7, 0xFC),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(3),
            VerticalAlignment = VerticalAlignment.Top,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        var tabRow = new StackPanel { Orientation = Orientation.Horizontal };

        // 演示内容区控件引用（点击切换实时刷新，零滚动抖动）
        var spokenText = new TextBlock
        {
            FontSize = 12,
            Foreground = Muted,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
        };
        var resultTitle = new TextBlock
        {
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = TextPrimary,
            Margin = new Thickness(0, 0, 0, 6),
        };
        var resultBody = new TextBlock
        {
            FontSize = 13.5,
            Foreground = TextPrimary,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 22,
        };
        var chipsPanel = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };

        Border? tab0 = null;
        Border? tab1 = null;

        Border MakeHlPill(string word) => new()
        {
            Background = ThemeTokens.Freeze(0xEA, 0xF1, 0xFF),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(5, 1, 5, 1.5),
            Margin = new Thickness(2, 2.5, 2, -2.5),
            Child = new TextBlock
            {
                Text = word,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = ThemeTokens.Current.Accent,
            },
        };

        Border MakeCaret() => new()
        {
            Width = 1.5,
            Height = 14,
            Background = ThemeTokens.Current.Accent,
            CornerRadius = new CornerRadius(1),
            Margin = new Thickness(3, 2, 0, -2),
            VerticalAlignment = VerticalAlignment.Center,
        };

        void ApplyHeroDemo(int idx)
        {
            _heroDemoTab = idx;
            void StyleTab(Border? b, bool active)
            {
                if (b == null) return;
                b.Background = active ? CardBg : Brushes.Transparent;
                b.Effect = active
                    ? new DropShadowEffect { BlurRadius = 5, ShadowDepth = 1, Opacity = 0.08, Color = Colors.Black }
                    : null;
                if (b.Child is TextBlock tb)
                {
                    tb.Foreground = active ? ThemeTokens.Current.Accent : TextSecondary;
                    tb.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
                }
            }
            StyleTab(tab0, idx == 0);
            StyleTab(tab1, idx == 1);

            resultBody.Inlines.Clear();
            chipsPanel.Children.Clear();
            string[] chips;
            if (idx == 0)
            {
                spokenText.Text = "把下午三点的会议通知，发到智慧通群里。";
                resultTitle.Text = "说完松手，文字准确上屏";
                resultBody.Inlines.Add(new Run("把下午 3 点的会议通知，发到"));
                resultBody.Inlines.Add(new InlineUIContainer(MakeHlPill("智汇通")) { BaselineAlignment = BaselineAlignment.Center });
                resultBody.Inlines.Add(new Run("群里。"));
                resultBody.Inlines.Add(new InlineUIContainer(MakeCaret()) { BaselineAlignment = BaselineAlignment.Center });
                chips = new[] { "专词自动改对", "数字自动规整", "全程本地完成" };
            }
            else
            {
                spokenText.Text = "嗯，那个，我我下午去趟办公室，顺便把这份pdf发到oa里。";
                resultTitle.Text = "自动去掉口吃语气词，写得更顺";
                resultBody.Inlines.Add(new Run("下午去趟办公室，顺便把这份"));
                resultBody.Inlines.Add(new InlineUIContainer(MakeHlPill("PDF")) { BaselineAlignment = BaselineAlignment.Center });
                resultBody.Inlines.Add(new Run("发到"));
                resultBody.Inlines.Add(new InlineUIContainer(MakeHlPill("OA")) { BaselineAlignment = BaselineAlignment.Center });
                resultBody.Inlines.Add(new Run("里。"));
                resultBody.Inlines.Add(new InlineUIContainer(MakeCaret()) { BaselineAlignment = BaselineAlignment.Center });
                chips = new[] { "自动去口吃", "英文自动大写", "全程本地完成" };
            }
            foreach (var c in chips)
            {
                chipsPanel.Children.Add(new Border
                {
                    Background = ThemeTokens.Freeze(0xEE, 0xF3, 0xFF),
                    CornerRadius = new CornerRadius(11),
                    Padding = new Thickness(9, 2.5, 9, 2.5),
                    Margin = new Thickness(0, 0, 6, 0),
                    Child = new TextBlock
                    {
                        Text = c,
                        FontSize = 11,
                        FontWeight = FontWeights.Medium,
                        Foreground = ThemeTokens.Current.Accent,
                    },
                });
            }
        }

        Border MakeDemoTab(string label, int tabIdx)
        {
            var b = new Border
            {
                CornerRadius = new CornerRadius(11),
                Padding = new Thickness(10, 4, 10, 4),
                Cursor = Cursors.Hand,
                Child = new TextBlock { Text = label, FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center },
            };
            b.MouseLeftButtonUp += (_, e) => { ApplyHeroDemo(tabIdx); e.Handled = true; };
            return b;
        }

        tab0 = MakeDemoTab("专词认得准", 0);
        tab1 = MakeDemoTab("去口吃语气词", 1);
        tabRow.Children.Add(tab0);
        tabRow.Children.Add(tab1);
        tabShell.Child = tabRow;

        Grid.SetColumn(headerLeft, 0);
        Grid.SetColumn(tabShell, 1);
        topGrid.Children.Add(headerLeft);
        topGrid.Children.Add(tabShell);
        root.Children.Add(topGrid);

        // 嵌入式官网同款轻蓝演示卡片
        var demoCard = new Border
        {
            Background = ThemeTokens.Freeze(0xF8, 0xFA, 0xFD),
            BorderBrush = ThemeTokens.Freeze(0xE6, 0xEC, 0xF5),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(14, 12, 14, 12),
        };
        var demoStack = new StackPanel();

        // 「刚才说」虚线提示条
        var spokenBar = new Border
        {
            Background = CardBg,
            BorderBrush = ThemeTokens.Freeze(0xDD, 0xE5, 0xF2),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(8, 5, 10, 5),
            Margin = new Thickness(0, 0, 0, 10),
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        var spokenRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        spokenRow.Children.Add(new Border
        {
            Background = ThemeTokens.Freeze(0xED, 0xF2, 0xF9),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(7, 1.5, 7, 1.5),
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = "刚才说", FontSize = 10.5, FontWeight = FontWeights.SemiBold, Foreground = Muted },
        });
        spokenRow.Children.Add(spokenText);
        spokenBar.Child = spokenRow;
        demoStack.Children.Add(spokenBar);

        demoStack.Children.Add(resultTitle);
        demoStack.Children.Add(resultBody);

        // 底部行：左（3 枚浅蓝能力标签），右（软件真实深黑声波小胶囊）
        var demoFooter = new Grid { Margin = new Thickness(0, 10, 0, 0) };
        demoFooter.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        demoFooter.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        string capsuleHint = !string.IsNullOrEmpty(eff.Hotkey) && !string.IsNullOrEmpty(eff.ToggleHotkey)
            ? $"按住 {Strings.HotkeyDisplay(eff.Hotkey)} · {Strings.HotkeyDisplay(eff.ToggleHotkey)} 免按"
            : !string.IsNullOrEmpty(eff.Hotkey)
                ? $"按住 {Strings.HotkeyDisplay(eff.Hotkey)} 说话"
                : $"单按 {Strings.HotkeyDisplay(eff.ToggleHotkey)} 免按说话";

        var miniCapsule = new Border
        {
            Background = ThemeTokens.CapsuleBg,
            BorderBrush = ThemeTokens.CapsuleRim,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Height = 24,
            Padding = new Thickness(9, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Effect = new DropShadowEffect { BlurRadius = 8, ShadowDepth = 2, Opacity = 0.20, Color = Colors.Black },
        };
        var capRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        capRow.Children.Add(new Ellipse
        {
            Width = 5.5,
            Height = 5.5,
            Fill = ThemeTokens.Freeze(0x38, 0xBD, 0xF8),
            Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center,
        });
        double[] sampleH = { 3, 6, 9, 5, 11, 7, 10, 5, 8, 4 };
        var miniBrushes = ThemeTokens.BuildDoubaoWaveBrushes(sampleH.Length);
        for (int i = 0; i < sampleH.Length; i++)
        {
            capRow.Children.Add(new Rectangle
            {
                Width = 1.6,
                Height = sampleH[i],
                RadiusX = 0.8,
                RadiusY = 0.8,
                Fill = miniBrushes[i],
                Margin = new Thickness(0.9, 0, 0.9, 0),
                VerticalAlignment = VerticalAlignment.Center,
            });
        }
        capRow.Children.Add(new TextBlock
        {
            Text = capsuleHint,
            FontSize = 10.5,
            Foreground = ThemeTokens.Freeze(0xE2, 0xE8, 0xF0),
            Margin = new Thickness(7, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        });
        miniCapsule.Child = capRow;

        Grid.SetColumn(chipsPanel, 0);
        Grid.SetColumn(miniCapsule, 1);
        demoFooter.Children.Add(chipsPanel);
        demoFooter.Children.Add(miniCapsule);
        demoStack.Children.Add(demoFooter);

        demoCard.Child = demoStack;
        root.Children.Add(demoCard);

        ApplyHeroDemo(_heroDemoTab);
        return Card(root, padding: new Thickness(20, 16, 20, 16));
    }

    // ================= Page 1: 个人词库（聚焦常用词 + 自动学习，极简降噪） =================

    private UIElement BuildLexiconPage()
    {
        var eff = _c.Config.Effective;
        var page = new StackPanel();

        // Card 1: 自动学习常用词（合并为单一清晰开关 + 词条胶囊）
        var learnStack = new StackPanel();
        var learnSwitch = new ToggleSwitch(eff.LocalLearningEnabled);
        learnSwitch.Toggled += on =>
        {
            ApplyConfig(u =>
            {
                u.LocalLearningEnabled = on;
                if (!IsLocked("dynamicCandidateInjection")) u.DynamicCandidateInjection = on;
            }, on ? "✓ 已开启自动学习常用词" : "✓ 已关闭并清除本地学习记录");
            _refreshCurrentPage?.Invoke();
        };
        learnStack.Children.Add(SettingRow(
            "自动学习常用词",
            "仅在本机记住你常说或手动改对的专词（不存整句与录音），关闭即物理删除",
            learnSwitch, IsLocked("localLearningEnabled")));

        if (eff.LocalLearningEnabled)
        {
            learnStack.Children.Add(CardDivider());
            var terms = _c.Learned.AllTerms;
            int activeCount = _c.Learned.ActiveTerms.Count;
            var memHeader = new Grid();
            memHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            memHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var memSummary = new TextBlock
            {
                Text = terms.Count > 0 ? $"已记住 {terms.Count} 个词条（已生效 {activeCount} 个）" : "暂无自动记忆词条，常用专词或改错后会自动出现在这里",
                FontSize = 12,
                Foreground = Muted,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 12, 0),
            };
            Grid.SetColumn(memSummary, 0);
            memHeader.Children.Add(memSummary);

            var memActions = new StackPanel { Orientation = Orientation.Horizontal };
            var quickAddBtn = IconButton(VectorIcons.Plus, "添加/改错", (_, _) => _c.ShowQuickCorrect());
            quickAddBtn.Margin = new Thickness(0, 0, 6, 0);
            var clearBtn = IconButton(VectorIcons.Trash, "清空", (_, _) =>
            {
                if (MessageBox.Show(this, "确定清空全部本机学到的个人专词记忆吗？（不影响下方自定义热词）", Strings.AppName, MessageBoxButton.OKCancel, MessageBoxImage.Question) == MessageBoxResult.OK)
                {
                    _c.Learned.Clear();
                    FlashSaved("✓ 已清空本地专词记忆");
                    _refreshCurrentPage?.Invoke();
                }
            }, danger: true);
            clearBtn.IsEnabled = terms.Count > 0;
            memActions.Children.Add(quickAddBtn);
            memActions.Children.Add(clearBtn);
            Grid.SetColumn(memActions, 1);
            memHeader.Children.Add(memActions);
            learnStack.Children.Add(memHeader);

            if (terms.Count > 0)
            {
                var wrap = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
                foreach (var t in terms.Take(40))
                {
                    bool active = t.Pinned || t.Count >= LearnedLexiconService.AutoPromoteMinCount;
                    var chip = new Border
                    {
                        Background = active ? AccentSoft : ControlFill,
                        BorderBrush = active ? AccentBorder : Brushes.Transparent,
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(14),
                        Padding = new Thickness(10, 4, 6, 4),
                        Margin = new Thickness(0, 0, 6, 6),
                    };
                    var sp = new StackPanel { Orientation = Orientation.Horizontal };
                    sp.Children.Add(new TextBlock
                    {
                        Text = t.Word,
                        FontSize = 12,
                        Foreground = active ? ThemeTokens.Current.AccentHover : TextPrimary,
                        FontWeight = active ? FontWeights.Medium : FontWeights.Normal,
                        VerticalAlignment = VerticalAlignment.Center,
                    });
                    var del = new TextBlock
                    {
                        Text = "×",
                        FontSize = 13,
                        Foreground = Muted,
                        Cursor = Cursors.Hand,
                        Padding = new Thickness(5, 0, 3, 0),
                        VerticalAlignment = VerticalAlignment.Center,
                        ToolTip = "移除该词条",
                    };
                    var wordCopy = t.Word;
                    del.MouseLeftButtonUp += (_, e) => { _c.Learned.Remove(wordCopy); FlashSaved($"✓ 已移除“{wordCopy}”"); e.Handled = true; };
                    sp.Children.Add(del);
                    chip.Child = sp;
                    wrap.Children.Add(chip);
                }
                learnStack.Children.Add(wrap);
            }
        }
        page.Children.Add(Card(learnStack));

        // Card 2: 自定义词库（分段切换：常用热词 / 强制替换规则，共用单编辑区，大幅降噪）
        var personalStack = new StackPanel();
        string hotwordsDraft = _c.Lexicon.ReadPersonalHotwords();
        string rulesDraft = _c.Lexicon.ReadPersonalRules();
        bool personalDirty = false;

        var editorBox = new TextBox
        {
            AcceptsReturn = true,
            Height = 165,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Text = _lexiconEditorTab == 0 ? hotwordsDraft : rulesDraft,
            FontFamily = Font,
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 8, 0, 12),
        };
        var editorHint = Note("");

        void SyncDraftFromEditor()
        {
            if (_lexiconEditorTab == 0) hotwordsDraft = editorBox.Text;
            else rulesDraft = editorBox.Text;
        }
        void SavePersonalNow(string? toast = null)
        {
            SyncDraftFromEditor();
            try
            {
                _c.Lexicon.SavePersonal(EnsureNewline(hotwordsDraft), EnsureNewline(rulesDraft));
                personalDirty = false;
                FlashSaved(toast ?? "✓ 个人词库已保存并生效");
            }
            catch (Exception ex) { Log.Error("保存热词失败", ex); FlashWarn("保存失败：" + ex.Message); }
        }
        editorBox.TextChanged += (_, _) => personalDirty = true;
        editorBox.LostFocus += (_, _) => { if (personalDirty) SavePersonalNow(); };
        _flushPendingEdits = () => { if (personalDirty) SavePersonalNow(); };

        // 顶部栏：分段切换胶囊 + 导入/导出幽灵按钮
        var topRow = new Grid { Margin = new Thickness(0, 0, 0, 2) };
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var segContainer = new Border
        {
            Background = ControlFill,
            CornerRadius = ThemeTokens.RadiusControl,
            Padding = new Thickness(3),
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        var segPanel = new StackPanel { Orientation = Orientation.Horizontal };
        Border MakeSegTab(string title, int tabIdx, Action onSelect)
        {
            var tb = new TextBlock { Text = title, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center };
            var b = new Border
            {
                CornerRadius = ThemeTokens.RadiusChip,
                Padding = new Thickness(12, 5, 12, 5),
                Cursor = Cursors.Hand,
                Child = tb,
            };
            b.MouseLeftButtonUp += (_, _) => onSelect();
            return b;
        }

        Border? tabHw = null;
        Border? tabRl = null;
        void UpdateEditorTabVisual()
        {
            if (tabHw != null)
            {
                bool on = _lexiconEditorTab == 0;
                tabHw.Background = on ? CardBg : Brushes.Transparent;
                if (tabHw.Child is TextBlock tb) { tb.Foreground = on ? TextPrimary : TextSecondary; tb.FontWeight = on ? FontWeights.SemiBold : FontWeights.Normal; }
            }
            if (tabRl != null)
            {
                bool on = _lexiconEditorTab == 1;
                tabRl.Background = on ? CardBg : Brushes.Transparent;
                if (tabRl.Child is TextBlock tb) { tb.Foreground = on ? TextPrimary : TextSecondary; tb.FontWeight = on ? FontWeights.SemiBold : FontWeights.Normal; }
            }
            editorHint.Text = _lexiconEditorTab == 0
                ? "一行一个人名或专词（支持直接导入 TXT / CSV，自动兼容 UTF-8 与 GBK）。"
                : "精确强制替换，每行“原词 = 目标词”（例如：智慧通 = 智汇通、毫安时 = mAh）。";
        }
        tabHw = MakeSegTab("常用热词", 0, () =>
        {
            if (_lexiconEditorTab == 0) return;
            SyncDraftFromEditor();
            _lexiconEditorTab = 0;
            bool wasDirty = personalDirty;
            editorBox.Text = hotwordsDraft;
            personalDirty = wasDirty;
            UpdateEditorTabVisual();
        });
        tabRl = MakeSegTab("替换规则", 1, () =>
        {
            if (_lexiconEditorTab == 1) return;
            SyncDraftFromEditor();
            _lexiconEditorTab = 1;
            bool wasDirty = personalDirty;
            editorBox.Text = rulesDraft;
            personalDirty = wasDirty;
            UpdateEditorTabVisual();
        });
        segPanel.Children.Add(tabHw);
        segPanel.Children.Add(tabRl);
        segContainer.Child = segPanel;
        UpdateEditorTabVisual();

        var ioActions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var importBtn = IconButton(VectorIcons.Import, "导入", (_, _) =>
        {
            SyncDraftFromEditor();
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = _lexiconEditorTab == 0 ? "批量导入常用热词（TXT / CSV / TSV）" : "批量导入替换规则（TXT / CSV / TSV）",
                Filter = "词表文件 (*.txt;*.csv;*.tsv)|*.txt;*.csv;*.tsv|所有文件 (*.*)|*.*",
            };
            if (dlg.ShowDialog(this) != true) return;
            try
            {
                var (rawText, enc) = VoiceInput.Text.LexiconIo.ReadFileAutoEncoding(dlg.FileName);
                if (_lexiconEditorTab == 0)
                {
                    bool isTab = dlg.FileName.EndsWith(".csv", StringComparison.OrdinalIgnoreCase) || dlg.FileName.EndsWith(".tsv", StringComparison.OrdinalIgnoreCase);
                    var res = VoiceInput.Text.LexiconIo.ImportHotwords(hotwordsDraft, rawText, isTabular: isTab, encodingName: enc);
                    hotwordsDraft = res.MergedContent;
                    editorBox.Text = hotwordsDraft;
                    SavePersonalNow($"✓ 已导入 {res.Added} 条热词（去重 {res.SkippedDuplicate}）");
                }
                else
                {
                    var res = VoiceInput.Text.LexiconIo.ImportRules(rulesDraft, rawText, encodingName: enc);
                    rulesDraft = res.MergedContent;
                    editorBox.Text = rulesDraft;
                    SavePersonalNow($"✓ 已导入 {res.Added} 条规则（去重 {res.SkippedDuplicate}）");
                }
            }
            catch (Exception ex) { FlashWarn("导入失败：" + ex.Message); }
        }, ghost: true);
        var exportBtn = IconButton(VectorIcons.Export, "导出", (_, _) =>
        {
            SyncDraftFromEditor();
            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                Title = _lexiconEditorTab == 0 ? "导出常用热词" : "导出替换规则",
                Filter = "文本文件 (*.txt)|*.txt",
                FileName = _lexiconEditorTab == 0 ? "typeoffline-hotwords.txt" : "typeoffline-rules.txt",
            };
            if (dlg.ShowDialog(this) != true) return;
            try
            {
                var content = _lexiconEditorTab == 0
                    ? VoiceInput.Text.LexiconIo.ExportHotwords(VoiceInput.Text.Lexicon.ParseHotwords(hotwordsDraft))
                    : VoiceInput.Text.LexiconIo.ExportRules(VoiceInput.Text.Lexicon.ParseRules(rulesDraft));
                File.WriteAllText(dlg.FileName, content, new System.Text.UTF8Encoding(false));
                FlashSaved("✓ 已导出词库文件");
            }
            catch (Exception ex) { FlashWarn("导出失败：" + ex.Message); }
        }, ghost: true);
        exportBtn.Margin = new Thickness(4, 0, 0, 0);
        ioActions.Children.Add(importBtn);
        ioActions.Children.Add(exportBtn);

        Grid.SetColumn(segContainer, 0);
        Grid.SetColumn(ioActions, 1);
        topRow.Children.Add(segContainer);
        topRow.Children.Add(ioActions);
        personalStack.Children.Add(topRow);
        personalStack.Children.Add(editorHint);
        personalStack.Children.Add(editorBox);

        var saveBar = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var saveBtn = UiKit.Button("保存词库", (_, _) => SavePersonalNow(), primary: true);
        saveBtn.Margin = new Thickness(0);
        saveBar.Children.Add(saveBtn);
        personalStack.Children.Add(saveBar);

        // 内置行业热词收口为卡片底部极简一行
        var builtinCount = _c.Lexicon.BuiltinHotwords.Count;
        if (builtinCount > 0)
        {
            personalStack.Children.Add(CardDivider());
            var builtinSwitch = new ToggleSwitch(eff.BuiltinLexiconEnabled);
            builtinSwitch.Toggled += on => ApplyConfig(u => u.BuiltinLexiconEnabled = on);
            personalStack.Children.Add(SettingRow(
                $"内置行业热词（{builtinCount} 条）",
                "涵盖金融与办公常用专词，优先级低于个人与企业词库",
                builtinSwitch, IsLocked("builtinLexiconEnabled")));
        }
        page.Children.Add(Card(personalStack));

        // 仅在配置了企业词库时才显示只读企业词库卡片（无内容时零占用）
        var ent = _c.Lexicon.EnterpriseHotwords;
        var entRules = _c.Lexicon.EnterpriseRules;
        if (ent.Count > 0 || entRules.Count > 0)
        {
            var entStack = new StackPanel();
            entStack.Children.Add(new TextBlock { Text = Strings.HotwordsEnterprise, FontSize = 14, FontWeight = FontWeights.Medium, Foreground = TextPrimary });
            if (_c.Lexicon.EnterpriseSyncStatus != null) entStack.Children.Add(Note(_c.Lexicon.EnterpriseSyncStatus));
            entStack.Children.Add(new TextBox
            {
                IsReadOnly = true,
                Height = 76,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                TextWrapping = TextWrapping.Wrap,
                Text = string.Join("、", ent) + (entRules.Count > 0 ? "\n" + string.Join("\n", entRules.Select(r => $"{r.From} = {r.To}")) : ""),
                Padding = new Thickness(10, 8, 10, 8),
                Margin = new Thickness(0, 6, 0, 0),
            });
            page.Children.Add(Card(entStack));
        }

        return page;
    }

    // ================= Page 2: 高级设置（极简 2 张核心卡 + 默认折叠「引擎与专家选项」） =================

    private UIElement BuildAdvancedPage()
    {
        var eff = _c.Config.Effective;
        var page = new StackPanel();

        // Card 1: 常规与性能（开机自启 + 本机性能自检）
        var genStack = new StackPanel();
        var startupSwitch = new ToggleSwitch(eff.StartWithWindows);
        startupSwitch.Toggled += on => ApplyConfig(u => u.StartWithWindows = on);
        genStack.Children.Add(SettingRow(Strings.SetStartup, "登录 Windows 后静默驻留托盘", startupSwitch, IsLocked("startWithWindows")));
        genStack.Children.Add(CardDivider());

        var selfTestText = Note(eff.SelfTestResults == null ? "尚未运行本机性能自检。" : DescribeSaved(eff));
        bool selfTestOk = eff.SelfTestResults != null && eff.AutoModel != null;
        var selfTestActions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (selfTestOk)
        {
            var okBadge = StatusBadge("离线自检达标", ThemeTokens.Current.SuccessSoft, ThemeTokens.Current.SuccessBorder, ThemeTokens.Current.SuccessText, ThemeTokens.Current.Success);
            okBadge.Margin = new Thickness(0, 0, 10, 0);
            selfTestActions.Children.Add(okBadge);
        }
        Button? selfTestBtn = null;
        selfTestBtn = IconButton(VectorIcons.Refresh, "重新自检", (_, _) =>
        {
            if (selfTestBtn == null) return;
            selfTestBtn.IsEnabled = false;
            Task.Run(() =>
            {
                var o = SelfTestRunner.Run(_c, msg => Dispatcher.BeginInvoke(() => selfTestText.Text = msg));
                Dispatcher.BeginInvoke(() =>
                {
                    selfTestText.Text = SelfTestRunner.Describe(o);
                    selfTestBtn.IsEnabled = true;
                    FlashSaved("✓ 性能自检已完成并应用推荐配置");
                    _refreshCurrentPage?.Invoke();
                });
            });
        });
        selfTestActions.Children.Add(selfTestBtn);
        genStack.Children.Add(SettingRow("本机性能自检", "实测本机速度与内存占用，自动匹配最佳离线组合", selfTestActions));
        if (eff.SelfTestResults != null) genStack.Children.Add(selfTestText);
        page.Children.Add(Card(genStack));

        // Card 2: 办公软件上屏兼容（默认上屏方式 + 可折叠按应用规则）
        var insertStack = new StackPanel();
        var insertCombo = InlineCombo(new[]
        {
            new Choice("clipboard", Strings.InsertClipboard),
            new Choice("typing", Strings.InsertTyping),
        }, eff.InsertMethod, minWidth: 140);
        insertCombo.SelectionChanged += (_, _) => { var v = Value(insertCombo); if (v != null) ApplyConfig(u => u.InsertMethod = v); };
        insertStack.Children.Add(SettingRow("文字上屏方式", "剪贴板粘贴兼容绝大多数软件且自动无损恢复原剪贴板", insertCombo, IsLocked("insertMethod")));
        insertStack.Children.Add(CardDivider(11));

        bool defaultOpenProc = _perProcessExpanded || eff.InsertMethodByProcess.Count > 0;
        insertStack.Children.Add(CreateCollapsibleSection(
            eff.InsertMethodByProcess.Count > 0 ? $"按应用单独指定（已配置 {eff.InsertMethodByProcess.Count} 项）" : "按应用单独指定上屏方式",
            "老旧 OA、远程桌面或终端粘贴失效时可单独设为逐字输入",
            BuildPerProcessInsertEditor(eff),
            defaultOpenProc,
            exp => _perProcessExpanded = exp));
        page.Children.Add(Card(insertStack));

        // Card 3: 引擎与专家选项（默认折叠，收口全部低频/专业/策略可控项）
        var expertBody = BuildExpertOptionsBody(eff);
        page.Children.Add(Card(CreateCollapsibleSection(
            "引擎与专家选项",
            "模型选择、识别语言、音频降噪、数字/缩写微调、原稿快捷键与线程数",
            expertBody,
            _expertOptionsExpanded,
            exp => _expertOptionsExpanded = exp)));

        return page;
    }

    private UIElement BuildExpertOptionsBody(AppConfig eff)
    {
        var s = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };

        var models = new List<Choice> { new("auto", Strings.SetModelAuto + (eff.AutoModel != null ? $"：{ModelCatalog.Find(eff.AutoModel)?.DisplayName}" : "")) };
        models.AddRange(ModelCatalog.Installed(_c.Paths.ModelsDir, ModelCatalog.ProductOffline).Select(m => new Choice(m.Id, m.DisplayName)));
        var modelCombo = InlineCombo(models, eff.Model, minWidth: 160, maxWidth: 280);
        modelCombo.SelectionChanged += (_, _) => { var v = Value(modelCombo); if (v != null) ApplyConfig(u => u.Model = v, "✓ 已切换识别模型，后台加载中"); };
        s.Children.Add(SettingRow(Strings.SetModel, "自动模式按本机性能自检选择最优模型", modelCombo, IsLocked("model")));
        s.Children.Add(CardDivider(10));

        var langCombo = InlineCombo(new[]
        {
            new Choice("zh", "中文及中英混合（默认）"),
            new Choice("auto", "多语种自动检测"),
        }, eff.RecognitionLanguage, minWidth: 160, maxWidth: 250);
        langCombo.SelectionChanged += (_, _) => { var v = Value(langCombo); if (v != null) ApplyConfig(u => u.RecognitionLanguage = v, "✓ 已切换识别语言，后台重新加载中"); };
        s.Children.Add(SettingRow("识别语言模式", "默认锁定中文及中英混合，防止短句误判成粤语/日韩语", langCombo, IsLocked("recognitionLanguage")));
        s.Children.Add(CardDivider(10));

        var polishModeCombo = InlineCombo(new[]
        {
            new Choice("auto", Strings.PolishAuto),
            new Choice("on", Strings.PolishOn),
            new Choice("off", Strings.PolishOff),
        }, eff.PolishEnabled, minWidth: 140, maxWidth: 220);
        polishModeCombo.SelectionChanged += (_, _) => { var v = Value(polishModeCombo); if (v != null) ApplyConfig(u => u.PolishEnabled = v); };
        s.Children.Add(SettingRow("智能整理模式", "自动模式按内存与耗时门槛自动决策", polishModeCombo, IsLocked("polishEnabled")));
        s.Children.Add(CardDivider(10));

        var installedPolish = PolishModelCatalog.Installed(_c.Paths.ModelsDir);
        var autoPolishName = eff.AutoPolishModel != null ? PolishModelCatalog.Resolve(_c.Paths.ModelsDir, eff.AutoPolishModel)?.DisplayName ?? eff.AutoPolishModel : null;
        var polishModels = new List<Choice>
        {
            new("auto", Strings.SetPolishModelAuto + (autoPolishName != null ? $"：{autoPolishName}" : installedPolish.Count == 0 ? $"（{Strings.PolishStatusNotInstalled}）" : "")),
        };
        polishModels.AddRange(installedPolish.Select(m => new Choice(m.Id, m.DisplayName)));
        if (eff.PolishModel != "auto" && polishModels.All(x => !string.Equals(x.Value, eff.PolishModel, StringComparison.OrdinalIgnoreCase)))
            polishModels.Add(new Choice(eff.PolishModel, eff.PolishModel + "（未安装）"));
        var polishModelCombo = InlineCombo(polishModels, eff.PolishModel, minWidth: 160, maxWidth: 280);
        polishModelCombo.SelectionChanged += (_, _) => { var v = Value(polishModelCombo); if (v != null) ApplyConfig(u => u.PolishModel = v); };
        s.Children.Add(SettingRow(Strings.SetPolishModel, null, polishModelCombo, IsLocked("polishModel")));
        s.Children.Add(CardDivider(10));

        var gpuCombo = InlineCombo(new[]
        {
            new Choice("auto", "自动（独显 Vulkan / 核显最优 CPU）"),
            new Choice("on", "优先 Vulkan GPU 加速"),
            new Choice("off", "仅使用 CPU（FlashAttn）"),
        }, eff.GpuAcceleration, minWidth: 180, maxWidth: 280);
        gpuCombo.SelectionChanged += (_, _) => { var v = Value(gpuCombo); if (v != null) ApplyConfig(u => u.GpuAcceleration = v, "✓ 已切换硬件加速策略，后台生效中"); };
        s.Children.Add(SettingRow("语义模型硬件加速", "检测到独立显卡自动开启 Vulkan 加速，共享内存核显自动走 CPU FlashAttn 防降速", gpuCombo, IsLocked("gpuAcceleration")));
        s.Children.Add(CardDivider(10));

        var cleanupCombo = InlineCombo(new[]
        {
            new Choice("standard", "标准（推荐）"),
            new Choice("concise", "精简（多删口头禅）"),
            new Choice("raw", "原样（仅热词替换）"),
        }, eff.CleanupLevel, minWidth: 140);
        cleanupCombo.SelectionChanged += (_, _) => { var v = Value(cleanupCombo); if (v != null) ApplyConfig(u => u.CleanupLevel = v); };
        s.Children.Add(SettingRow("整理强度", null, cleanupCombo, IsLocked("cleanupLevel")));
        s.Children.Add(CardDivider(10));

        var thrItems = new List<Choice>
        {
            new("0", "全部进入纠错"),
            new("4", "≤ 4 字直出（推荐）"),
            new("8", "≤ 8 字直出"),
            new("12", "≤ 12 字直出"),
        };
        var curThr = eff.PolishShortTextThreshold.ToString();
        if (thrItems.All(x => x.Value != curThr)) thrItems.Add(new Choice(curThr, $"≤ {curThr} 字直出"));
        var thrCombo = InlineCombo(thrItems, curThr, minWidth: 140);
        thrCombo.SelectionChanged += (_, _) => { if (int.TryParse(Value(thrCombo), out int v)) ApplyConfig(u => u.PolishShortTextThreshold = v); };
        s.Children.Add(SettingRow("短句直出阈值", "极短回复跳过模型 0 延迟直出", thrCombo, IsLocked("polishShortTextThreshold")));
        s.Children.Add(CardDivider(10));

        var rawDraftCombo = InlineCombo(new[]
        {
            new Choice("Ctrl+Alt+Z", "Ctrl+Alt+Z（推荐）"),
            new Choice("Ctrl+Shift+Z", "Ctrl+Shift+Z"),
            new Choice("Ctrl+Shift+Backspace", "Ctrl+Shift+Backspace"),
            new Choice("", "仅用托盘右键"),
        }, eff.RawDraftHotkey, minWidth: 150);
        rawDraftCombo.SelectionChanged += (_, _) => { var v = Value(rawDraftCombo); if (v != null) ApplyConfig(u => u.RawDraftHotkey = v); };
        s.Children.Add(SettingRow("快速复制未润色原稿快捷键", "一键复制纯规则原稿到剪贴板，绝不改写原文档", rawDraftCombo, IsLocked("rawDraftHotkey")));
        s.Children.Add(CardDivider(10));

        var keepMicSwitch = new ToggleSwitch(eff.KeepMicOpen);
        keepMicSwitch.Toggled += on => ApplyConfig(u => u.KeepMicOpen = on);
        s.Children.Add(SettingRow("保持麦克风常开（防蓝牙首字吞音）", "启用 300ms 纯内存环形预录缓冲，不保存录音", keepMicSwitch, IsLocked("keepMicOpen")));
        s.Children.Add(CardDivider(10));

        var preprocSwitch = new ToggleSwitch(eff.AudioPreprocessEnabled);
        preprocSwitch.Toggled += on => ApplyConfig(u => u.AudioPreprocessEnabled = on);
        s.Children.Add(SettingRow("嘈杂抑噪与轻声自适应增强", "60Hz 巴特沃斯高通 + 嘈杂频谱抑噪 + 轻声峰值安全增益与二次召回", preprocSwitch, IsLocked("audioPreprocessEnabled")));
        s.Children.Add(CardDivider(10));

        var numSwitch = new ToggleSwitch(eff.ConvertNumbers);
        numSwitch.Toggled += on => ApplyConfig(u => u.ConvertNumbers = on);
        s.Children.Add(SettingRow("中文数字与编号规整", "自动规整日期、金额、百分比、纯小数及口语“幺”", numSwitch, IsLocked("convertNumbers")));
        s.Children.Add(CardDivider(10));

        var numGroupSwitch = new ToggleSwitch(eff.FormatNumberGroups);
        numGroupSwitch.Toggled += on => ApplyConfig(u => u.FormatNumberGroups = on);
        s.Children.Add(SettingRow("手机号与身份证自动空格分段", "关闭时连写方便直接粘贴表单", numGroupSwitch, IsLocked("formatNumberGroups")));
        s.Children.Add(CardDivider(10));

        var enCaseSwitch = new ToggleSwitch(eff.NormalizeEnglishCase);
        enCaseSwitch.Toggled += on => ApplyConfig(u => u.NormalizeEnglishCase = on);
        s.Children.Add(SettingRow("常用英文缩写规范大小写", "自动规范 OA/WPS/PDF/LPR/Excel 等大小写", enCaseSwitch, IsLocked("normalizeEnglishCase")));
        s.Children.Add(CardDivider(10));

        var incSwitch = new ToggleSwitch(eff.IncrementalRecognition);
        incSwitch.Toggled += on => ApplyConfig(u => u.IncrementalRecognition = on);
        s.Children.Add(SettingRow("长段边说边识别", "长口述停顿时后台提前定稿，缩短松手等待", incSwitch, IsLocked("incrementalRecognition")));
        s.Children.Add(CardDivider(10));

        var ctxSwitch = new ToggleSwitch(eff.ContextFromCursor);
        ctxSwitch.Toggled += on => ApplyConfig(u => u.ContextFromCursor = on);
        s.Children.Add(SettingRow("读取语境与跨句记忆", "结合光标前文与同应用 5 分钟纯内存会话记忆提升消歧（跳过密码框，退出清零）", ctxSwitch, IsLocked("contextFromCursor")));
        s.Children.Add(CardDivider(10));

        var threads = new List<Choice> { new("0", string.Format(Strings.SetThreadsAuto, Hardware.DefaultThreads)) };
        for (int i = 1; i <= Math.Max(4, Environment.ProcessorCount); i++) threads.Add(new Choice(i.ToString(), i.ToString() + " 线程"));
        var threadCombo = InlineCombo(threads, eff.NumThreads.ToString(), minWidth: 120);
        threadCombo.SelectionChanged += (_, _) => { if (int.TryParse(Value(threadCombo), out int t)) ApplyConfig(u => u.NumThreads = t); };
        s.Children.Add(SettingRow(Strings.SetThreads, null, threadCombo, IsLocked("numThreads")));
        s.Children.Add(CardDivider(10));

        var streamChoices = new List<Choice>
        {
            new("off", "关闭（推荐 · 整段语义与抗噪最佳）"),
            new("segment", "意群分段直出（长口述零回删）"),
        };
        if (ModelCatalog.StreamingZipformer.IsInstalled(_c.Paths.ModelsDir) || eff.StreamingInputMode == "dual")
            streamChoices.Add(new("dual", "双轨极速流式（安静中文）"));
        var streamCombo = InlineCombo(streamChoices, eff.StreamingInputMode, minWidth: 200);
        streamCombo.SelectionChanged += (_, _) =>
        {
            var v = Value(streamCombo);
            if (v != null) ApplyConfig(u => u.StreamingInputMode = v);
        };
        s.Children.Add(SettingRow(
            "免按流式上屏",
            "推荐关闭：说话期间后台降噪与预识别，说完一次整段精修上屏，不因思考停顿切碎句子",
            streamCombo, IsLocked("streamingInputMode")));
        s.Children.Add(CardDivider(10));

        var previewCombo = InlineCombo(new[]
        {
            new Choice("auto", Strings.PreviewAuto),
            new Choice("on", Strings.PreviewOn),
            new Choice("off", Strings.PreviewOff),
        }, eff.PreviewEnabled, minWidth: 130);
        previewCombo.SelectionChanged += (_, _) => { var v = Value(previewCombo); if (v != null) ApplyConfig(u => u.PreviewEnabled = v); };
        s.Children.Add(SettingRow(Strings.SetPreview, "仅安装了流式预览模型时生效", previewCombo, IsLocked("previewEnabled")));

        return s;
    }

    // ================= Page 3: 关于与隐私 =================

    private UIElement BuildAboutPage()
    {
        var page = new StackPanel();

        var diagStack = new StackPanel();
        diagStack.Children.Add(new TextBlock
        {
            Text = "引擎与运行状态",
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = TextPrimary,
            Margin = new Thickness(0, 0, 0, 2),
        });
        diagStack.Children.Add(CardDivider(10));

        var polishStatus = _c.PolishModelName != null
            ? $"{_c.PolishModelName}（{_c.PolishComputeBackend ?? "CPU"} · Lookup {(_c.PolishLookupActive ? "开" : "关")}）"
            : _c.IsLoading ? Strings.LoadingModel
            : PolishModelCatalog.Installed(_c.Paths.ModelsDir).Count == 0 ? Strings.PolishStatusNotInstalled
            : Strings.PolishStatusOff;
        string lastText = Strings.AboutNone;
        if (_c.LastLatencyMs is { } ms)
        {
            var r = _c.LastResult;
            var polishPart = r == null ? ""
                : r.PolishMs > 0 ? $"，润色 {r.PolishMs / 1000:F2} 秒{(r.PolishFallback ? "（规则回退）" : "")}"
                : r.PolishNote == "short_direct" ? "（短句直出）"
                : "";
            lastText = $"{ms / 1000:F2} 秒（识别 {r?.AsrMs / 1000:F2} 秒{polishPart}，音频 {r?.AudioSeconds:F1} 秒）";
        }

        var streamStatus = _c.Config.Effective.EffectiveStreamingInputMode switch
        {
            StreamingInputMode.Off => "整段极速语义优化（推荐 · 零碎句）",
            StreamingInputMode.Segment => "意群分段直出（零回删 / 零额外内存）",
            _ => _c.PreviewModelName != null
                ? $"双轨流式已就绪（{_c.PreviewModelName} + 句末静默二修）"
                : _c.IsLoading ? Strings.LoadingModel : "意群分段直出（流式模型未加载，自动零回删降级）",
        };
        var noiseDesc = _c.Config.Effective.EffectiveNoiseSuppressionMode switch
        {
            NoiseSuppressionProfile.Quiet => "安静环境（高灵敏）",
            NoiseSuppressionProfile.Strong => "强抗干扰（近场模式）",
            _ => "标准办公（推荐）",
        };
        var audioFrontendStatus = $"{(_c.Denoiser != null ? "全时在线 GTCRN 神经降噪 + 流式 VAD" : "传统前级")} · {noiseDesc}" +
            (string.IsNullOrEmpty(_c.CaptureBackend) ? "" : $" · {_c.CaptureBackend}");
        var speakerStatus = _c.SpeakerGuard.IsActive
            ? $"已开启（本地 192 维特征，样本 {_c.SpeakerGuard.ProfileSnapshot?.SampleSeconds:F1} 秒）"
            : "已关闭（按需 5 秒建档）";
        var threadDesc = _c.CurrentThreads > 0
            ? (_c.CurrentPolishThreads > 0 && _c.CurrentPolishThreads != _c.CurrentThreads
                ? $"识别 {_c.CurrentThreads} 核 / 语义纠偏 {_c.CurrentPolishThreads} 线程"
                : _c.CurrentThreads.ToString())
            : Strings.AboutNone;
        var rows = new (string K, string V)[]
        {
            (Strings.AboutVersion, $"v{Program.Version}"),
            (Strings.AboutModel, _c.CurrentModelName ?? (_c.IsLoading ? Strings.LoadingModel : Strings.AboutNone)),
            (Strings.AboutPolish, polishStatus),
            ("音频抗干扰前端", audioFrontendStatus),
            ("只听我的声音", speakerStatus),
            ("上屏优化策略", streamStatus),
            (Strings.AboutThreads, threadDesc),
            (Strings.AboutLastLatency, lastText),
            (Strings.AboutMemory, $"{Hardware.PrivateBytes() / 1048576} MB"),
            ("处理器", $"{Hardware.CpuName()}（物理核心 {Hardware.PhysicalCores}）"),
        };
        for (int i = 0; i < rows.Length; i++)
        {
            if (i > 0) diagStack.Children.Add(CardDivider(9));
            var rg = new Grid();
            rg.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(172) });
            rg.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var lk = new TextBlock { Text = rows[i].K, FontSize = 13, Foreground = Muted, Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
            var lv = new TextBlock { Text = rows[i].V, FontSize = 13, Foreground = TextPrimary, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(lk, 0);
            Grid.SetColumn(lv, 1);
            rg.Children.Add(lk);
            rg.Children.Add(lv);
            diagStack.Children.Add(rg);
        }
        page.Children.Add(Card(diagStack));

        var privStack = new StackPanel();
        var privHeader = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
        privHeader.Children.Add(VectorIcons.Stroke(VectorIcons.Shield, 17, ThemeTokens.Current.Success, 1.9, new Thickness(0, 0, 7, 0)));
        privHeader.Children.Add(new TextBlock
        {
            Text = "全本地语音输入，数据安全可控",
            FontSize = 14.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = TextPrimary,
            VerticalAlignment = VerticalAlignment.Center,
        });
        privStack.Children.Add(privHeader);
        privStack.Children.Add(new TextBlock
        {
            Text = "全过程在本地电脑完成，不联网、不上传，数据始终留在自己电脑里。",
            FontSize = 12.5,
            Foreground = Muted,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12),
        });

        foreach (var line in new[]
        {
            "天生纯离线：不管是否离线、能否上网，软件都不含任何联网或上报功能，数据绝不上传。",
            "不监控键盘：快捷键检测不拦截键盘输入，不会读取你的密码，兼容企业与办公安全软件。",
            "默认不留痕：不保存语音录音和历史原文（可按需在托盘查看）；日志不含任何识别文字。",
            "词库与声纹透明可控：行业、企业、个人词库和本机声纹均只存在本机，关闭即物理清除。",
        })
        {
            var bulletRow = new Grid { Margin = new Thickness(0, 0, 0, 7) };
            bulletRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            bulletRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var dot = new Ellipse
            {
                Width = 5,
                Height = 5,
                Fill = ThemeTokens.Current.Success,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(2, 7, 9, 0),
            };
            var txt = new TextBlock
            {
                Text = line,
                FontSize = 12.5,
                Foreground = TextSecondary,
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 19,
            };
            Grid.SetColumn(dot, 0);
            Grid.SetColumn(txt, 1);
            bulletRow.Children.Add(dot);
            bulletRow.Children.Add(txt);
            privStack.Children.Add(bulletRow);
        }

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
        var logBtn = UiKit.Button(Strings.AboutLogs, (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo("explorer.exe", _c.Paths.LogDir) { UseShellExecute = true }); } catch { }
        });
        logBtn.Margin = new Thickness(0);
        actions.Children.Add(logBtn);
        privStack.Children.Add(actions);
        page.Children.Add(Card(privStack));

        return page;
    }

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
        try { selfName = Process.GetCurrentProcess().ProcessName + ".exe"; } catch { }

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
                catch { }
                finally { try { p.Dispose(); } catch { } }
            }
            running.Sort(StringComparer.OrdinalIgnoreCase);
            list.AddRange(running.Take(15));
        }
        catch { }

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
