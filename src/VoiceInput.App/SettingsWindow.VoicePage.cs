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

public sealed partial class SettingsWindow
{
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

}
