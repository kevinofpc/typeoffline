using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using VoiceInput.Core;
using static VoiceInput.App.UiKit;

namespace VoiceInput.App;

/// <summary>
/// v1.8.0 集成于主窗口的历史记录与原文对比页（零外部依赖）：
/// 顶部简洁搜索栏 + 清空/保存开关；轻量化圆角卡片列表（高留白自动换行不截断）；
/// 悬停优雅浮现操作栏（复制 / 对比原文 / 改错学习 / 删除），支持原地展开对比口语原文与改错沉淀热词。
/// </summary>
public sealed class HistoryPageBuilder
{
    private readonly Window _owner;
    private readonly AppController _c;
    private readonly Action<string> _flashSaved;
    private readonly Action<string> _flashWarn;
    private readonly Action<Action<AppConfig>, string?> _applyConfig;
    private readonly StackPanel _listHost = new();
    private readonly Button _clearBtn;
    private readonly TextBox _searchBox;
    private readonly ToggleSwitch _historySwitch;
    private string _query = "";

    public UIElement Root { get; }

    public HistoryPageBuilder(
        Window owner,
        AppController controller,
        Action<string> flashSaved,
        Action<string> flashWarn,
        Action<Action<AppConfig>, string?> applyConfig)
    {
        _owner = owner;
        _c = controller;
        _flashSaved = flashSaved;
        _flashWarn = flashWarn;
        _applyConfig = applyConfig;

        var eff = _c.Config.Effective;
        var page = new StackPanel();

        // 顶部工具栏：搜索框 + 清空 + 保存开关
        var topBar = new Grid { Margin = new Thickness(0, 0, 0, 14) };
        topBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // 搜索输入胶囊
        var searchBorder = new Border
        {
            Background = CardBg,
            BorderBrush = CardBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Height = 36,
            Padding = new Thickness(11, 0, 8, 0),
            Margin = new Thickness(0, 0, 12, 0),
        };
        var searchGrid = new Grid();
        searchGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        searchGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        searchGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var searchIcon = VectorIcons.Stroke(VectorIcons.Search, 15, ThemeTokens.Current.TextMuted, 1.8, new Thickness(0, 0, 8, 0));
        var placeholder = new TextBlock
        {
            Text = "搜索历史成文或口语原文…",
            FontSize = 13,
            Foreground = Muted,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            Margin = new Thickness(2, 0, 0, 0),
        };
        _searchBox = new TextBox
        {
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            VerticalContentAlignment = VerticalAlignment.Center,
            FontSize = 13,
            Foreground = TextPrimary,
            FontFamily = Font,
            IsEnabled = _c.History.Enabled,
        };
        var clearSearchBtn = GhostButton("×", (_, _) => { _searchBox.Text = ""; _searchBox.Focus(); });
        clearSearchBtn.Padding = new Thickness(6, 2, 6, 2);
        clearSearchBtn.Visibility = Visibility.Collapsed;

        _searchBox.GotKeyboardFocus += (_, _) => searchBorder.BorderBrush = ThemeTokens.Current.Accent;
        _searchBox.LostKeyboardFocus += (_, _) => searchBorder.BorderBrush = CardBorder;
        _searchBox.TextChanged += (_, _) =>
        {
            _query = (_searchBox.Text ?? "").Trim();
            placeholder.Visibility = string.IsNullOrEmpty(_searchBox.Text) ? Visibility.Visible : Visibility.Collapsed;
            clearSearchBtn.Visibility = string.IsNullOrEmpty(_searchBox.Text) ? Visibility.Collapsed : Visibility.Visible;
            RebuildList();
        };

        Grid.SetColumn(searchIcon, 0);
        Grid.SetColumn(placeholder, 1);
        Grid.SetColumn(_searchBox, 1);
        Grid.SetColumn(clearSearchBtn, 2);
        searchGrid.Children.Add(searchIcon);
        searchGrid.Children.Add(placeholder);
        searchGrid.Children.Add(_searchBox);
        searchGrid.Children.Add(clearSearchBtn);
        searchBorder.Child = searchGrid;

        // 右侧控制区（清空 + 保存历史开关）
        var rightTools = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _clearBtn = IconButton(VectorIcons.Trash, "清空", (_, _) =>
        {
            if (MessageBox.Show(_owner, Strings.HistoryClearConfirm, Strings.AppName, MessageBoxButton.OKCancel, MessageBoxImage.Question) == MessageBoxResult.OK)
            {
                _c.History.Clear();
                _flashSaved("✓ 已清空全部历史记录");
            }
        }, danger: true);
        _clearBtn.Margin = new Thickness(0, 0, 12, 0);
        rightTools.Children.Add(_clearBtn);

        bool historyLocked = _c.Config.IsLocked("historyEnabled");
        var toggleLabel = new TextBlock
        {
            Text = "保存历史",
            FontSize = 12.5,
            Foreground = TextSecondary,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
        };
        _historySwitch = new ToggleSwitch(eff.HistoryEnabled) { Locked = historyLocked };
        _historySwitch.Toggled += on =>
        {
            if (!on && _c.Config.Effective.HistoryEnabled)
            {
                if (MessageBox.Show(_owner, Strings.HistoryOffConfirm, Strings.AppName, MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
                {
                    _historySwitch.IsOn = true;
                    return;
                }
            }
            _applyConfig(u => u.HistoryEnabled = on, on ? "✓ 已开启本地历史记录" : "✓ 已关闭并物理删除历史记录");
            RebuildList();
        };
        rightTools.Children.Add(toggleLabel);
        rightTools.Children.Add(_historySwitch);

        Grid.SetColumn(searchBorder, 0);
        Grid.SetColumn(rightTools, 1);
        topBar.Children.Add(searchBorder);
        topBar.Children.Add(rightTools);

        page.Children.Add(topBar);
        page.Children.Add(_listHost);
        Root = page;
        RebuildList();
    }

    public void RebuildList()
    {
        _listHost.Children.Clear();
        bool enabled = _c.History.Enabled;
        var items = _c.History.Items;
        _historySwitch.IsOn = enabled;
        _searchBox.IsEnabled = enabled;
        _clearBtn.IsEnabled = enabled && items.Count > 0;

        if (!enabled)
        {
            _listHost.Children.Add(BuildDisabledCard());
            return;
        }

        var indexed = new List<(int OrigIndex, HistoryEntry Entry)>(items.Count);
        for (int i = items.Count - 1; i >= 0; i--)
        {
            var e = items[i];
            if (_query.Length == 0 ||
                e.FinalText.Contains(_query, StringComparison.OrdinalIgnoreCase) ||
                e.RawText.Contains(_query, StringComparison.OrdinalIgnoreCase))
            {
                indexed.Add((i, e));
            }
        }

        if (indexed.Count == 0)
        {
            _listHost.Children.Add(BuildEmptyCard(_query.Length > 0));
            return;
        }

        // 统计提示行
        _listHost.Children.Add(new TextBlock
        {
            Text = _query.Length > 0
                ? $"匹配到 {indexed.Count} 条记录（共保存 {items.Count} / {HistoryStore.MaxEntries} 条，仅存本机）"
                : $"共保存 {items.Count} 条记录（最多保留最近 {HistoryStore.MaxEntries} 条，纯本机存储不上传）",
            FontSize = 12,
            Foreground = Muted,
            Margin = new Thickness(2, 0, 0, 10),
        });

        foreach (var (origIndex, entry) in indexed)
            _listHost.Children.Add(BuildEntryCard(origIndex, entry));
    }

    private Border BuildDisabledCard()
    {
        var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 18, 0, 18), MaxWidth = 440 };
        var iconPill = new Border
        {
            Width = 44,
            Height = 44,
            CornerRadius = new CornerRadius(12),
            Background = ThemeTokens.Current.ControlFill,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 12),
            Child = VectorIcons.Stroke(VectorIcons.Shield, 22, ThemeTokens.Current.TextSecondary, 1.8),
        };
        stack.Children.Add(iconPill);
        stack.Children.Add(new TextBlock
        {
            Text = "本地历史记录默认关闭",
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            Foreground = TextPrimary,
            HorizontalAlignment = HorizontalAlignment.Center,
        });
        stack.Children.Add(new TextBlock
        {
            Text = "为保障内网隐私，识别文字默认不落盘。开启后仅在本机保存最近 200 条记录（含口语原文与整理成文），方便一键复制、展开对比或改错学习；随时关闭将立即物理删除文件。",
            FontSize = 12.5,
            Foreground = Muted,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            LineHeight = 20,
            Margin = new Thickness(0, 8, 0, 16),
        });
        if (!_c.Config.IsLocked("historyEnabled"))
        {
            var enableBtn = UiKit.Button("开启本地历史记录", (_, _) =>
            {
                _applyConfig(u => u.HistoryEnabled = true, "✓ 已开启本地历史记录");
            }, primary: true);
            enableBtn.HorizontalAlignment = HorizontalAlignment.Center;
            enableBtn.Margin = new Thickness(0);
            stack.Children.Add(enableBtn);
        }
        return Card(stack, padding: new Thickness(24, 24, 24, 24));
    }

    private Border BuildEmptyCard(bool isSearch)
    {
        var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 22, 0, 22) };
        stack.Children.Add(new Border
        {
            Width = 40,
            Height = 40,
            CornerRadius = new CornerRadius(10),
            Background = ThemeTokens.Current.ControlFill,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 10),
            Child = VectorIcons.Stroke(isSearch ? VectorIcons.Search : VectorIcons.Clock, 20, ThemeTokens.Current.TextMuted, 1.8),
        });
        stack.Children.Add(new TextBlock
        {
            Text = isSearch ? $"未找到包含“{_query}”的历史记录" : "暂无历史转写记录",
            FontSize = 14,
            FontWeight = FontWeights.Medium,
            Foreground = TextPrimary,
            HorizontalAlignment = HorizontalAlignment.Center,
        });
        stack.Children.Add(new TextBlock
        {
            Text = isSearch ? "试试换个关键词，或清空搜索框查看全部记录。" : "使用快捷键说一段话，整理成文后会自动显示在这里。",
            FontSize = 12,
            Foreground = Muted,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 4, 0, 0),
        });
        return Card(stack, padding: new Thickness(20, 20, 20, 20));
    }

    private Border BuildEntryCard(int origIndex, HistoryEntry entry)
    {
        bool hasRawDiff = !string.IsNullOrWhiteSpace(entry.RawText) &&
                          !string.Equals(entry.RawText.Trim(), entry.FinalText.Trim(), StringComparison.Ordinal);

        var body = new StackPanel();

        // 顶部元信息与悬停操作栏
        var header = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var meta = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        meta.Children.Add(new TextBlock
        {
            Text = FormatTime(entry.Time),
            FontSize = 12,
            Foreground = Muted,
            VerticalAlignment = VerticalAlignment.Center,
        });
        if (hasRawDiff)
        {
            meta.Children.Add(new Border
            {
                Background = ThemeTokens.Current.AccentSoft,
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 1.5, 6, 1.5),
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = "智能整理",
                    FontSize = 11,
                    Foreground = ThemeTokens.Current.Accent,
                    FontWeight = FontWeights.Medium,
                },
            });
        }

        // 口语原文展开容器（默认折叠）
        Border? rawPanel = null;
        if (hasRawDiff)
        {
            var rawStack = new StackPanel();
            var rawHeader = new Grid { Margin = new Thickness(0, 0, 0, 5) };
            rawHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            rawHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            rawHeader.Children.Add(new Border
            {
                Background = CardBg,
                BorderBrush = CardBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 1, 6, 1),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = "口语原文", FontSize = 11, Foreground = Muted },
            });
            var copyRawBtn = GhostButton("复制原文", (_, _) =>
            {
                CopyText(entry.RawText, "✓ 已复制口语原文");
            });
            copyRawBtn.FontSize = 11.5;
            copyRawBtn.Padding = new Thickness(7, 2, 7, 2);
            Grid.SetColumn(copyRawBtn, 1);
            rawHeader.Children.Add(copyRawBtn);
            rawStack.Children.Add(rawHeader);
            rawStack.Children.Add(new TextBlock
            {
                Text = entry.RawText,
                FontSize = 12.5,
                Foreground = TextSecondary,
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 20,
            });
            rawPanel = new Border
            {
                Background = ThemeTokens.Current.CanvasBg,
                BorderBrush = CardBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12, 9, 12, 9),
                Margin = new Thickness(0, 10, 0, 0),
                Visibility = Visibility.Collapsed,
                Child = rawStack,
            };
        }

        // 悬停浮现操作条
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = 0.0,
        };
        var copyBtn = IconButton(VectorIcons.Copy, "复制", (_, _) => CopyText(entry.FinalText, "✓ 已复制成文到剪贴板"), ghost: true);
        actions.Children.Add(copyBtn);

        bool expanded = false;
        if (rawPanel != null)
        {
            TextBlock? compareLabel = null;
            var compareContent = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            compareContent.Children.Add(VectorIcons.Stroke(VectorIcons.Compare, 13.5, ThemeTokens.Current.TextSecondary, 1.7, new Thickness(0, 0, 4, 0)));
            compareLabel = new TextBlock { Text = "对比原文", VerticalAlignment = VerticalAlignment.Center };
            compareContent.Children.Add(compareLabel);

            var compareBtn = new Button { Content = compareContent, Margin = new Thickness(2, 0, 0, 0) };
            if (Application.Current?.TryFindResource(ModernTheme.GhostButtonStyleKey) is Style st) compareBtn.Style = st;
            compareBtn.Click += (_, _) =>
            {
                expanded = !expanded;
                rawPanel.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
                compareLabel.Text = expanded ? "收起原文" : "对比原文";
                actions.Opacity = 1.0;
            };
            actions.Children.Add(compareBtn);
        }

        var editBtn = IconButton(VectorIcons.Edit, "改错", (_, _) => EditEntry(origIndex, entry), ghost: true);
        editBtn.Margin = new Thickness(2, 0, 0, 0);
        editBtn.ToolTip = "修改错词并自动沉淀到本地专词记忆";
        actions.Children.Add(editBtn);

        var delBtn = IconButton(VectorIcons.Trash, "删除", (_, _) =>
        {
            if (_c.History.RemoveAt(origIndex))
                _flashSaved("✓ 已删除该条历史记录");
        }, danger: true);
        delBtn.Margin = new Thickness(2, 0, 0, 0);
        actions.Children.Add(delBtn);

        Grid.SetColumn(meta, 0);
        Grid.SetColumn(actions, 1);
        header.Children.Add(meta);
        header.Children.Add(actions);
        body.Children.Add(header);

        // 整理后的主成文内容（充裕行距、自动换行不截断）
        body.Children.Add(new TextBlock
        {
            Text = entry.FinalText,
            FontSize = 13.5,
            Foreground = TextPrimary,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 22,
        });

        if (rawPanel != null) body.Children.Add(rawPanel);

        var card = Card(body, padding: new Thickness(18, 14, 18, 14), margin: new Thickness(0, 0, 0, 10));
        card.MouseEnter += (_, _) =>
        {
            card.BorderBrush = ThemeTokens.Current.ControlBorder;
            actions.Opacity = 1.0;
        };
        card.MouseLeave += (_, _) =>
        {
            card.BorderBrush = CardBorder;
            if (!expanded) actions.Opacity = 0.0;
        };
        return card;
    }

    private void CopyText(string text, string toast)
    {
        try
        {
            if (_c.CopyTextToClipboard(text, excludeFromHistory: false))
                _flashSaved(toast);
            else
                _flashWarn("复制失败，请稍后重试");
        }
        catch (Exception ex)
        {
            Log.Warn("复制历史记录失败: " + ex.GetType().Name);
            _flashWarn("复制失败，请稍后重试");
        }
    }

    private void EditEntry(int origIndex, HistoryEntry entry)
    {
        var dlg = new InlineEditDialog(entry.FinalText) { Owner = _owner };
        if (dlg.ShowDialog() != true) return;
        var edited = dlg.ResultText;
        if (edited == entry.FinalText) return;
        _c.History.Update(origIndex, edited);
        var word = HistoryStore.SuggestHotword(entry.FinalText, edited);
        if (word != null)
        {
            _c.Learned.RecordCorrection(word);
            if (MessageBox.Show(_owner, string.Format(Strings.HistoryAddHotword, word), Strings.AppName, MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
            {
                _c.Lexicon.AddPersonalHotword(word);
                _flashSaved($"✓ 已保存修改并将“{word}”固定加入个人热词");
                return;
            }
            _flashSaved($"✓ 已保存修改并记入本地专词记忆“{word}”");
            return;
        }
        _flashSaved("✓ 已保存历史记录修改");
    }

    private static string FormatTime(DateTime t)
    {
        var today = DateTime.Today;
        if (t.Date == today) return $"今天 {t:HH:mm}";
        if (t.Date == today.AddDays(-1)) return $"昨天 {t:HH:mm}";
        if (t.Year == today.Year) return t.ToString("MM-dd HH:mm");
        return t.ToString("yyyy-MM-dd HH:mm");
    }

    private sealed class InlineEditDialog : Window
    {
        private readonly TextBox _box;
        public string ResultText => _box.Text;

        public InlineEditDialog(string text)
        {
            Style(this, Strings.HistoryEditTitle, 540, 290);
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            _box = new TextBox
            {
                Text = text,
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                FontFamily = Font,
                FontSize = 13.5,
                Padding = new Thickness(12, 10, 12, 10),
            };
            var stack = new DockPanel();
            var hint = Note("直接修改识别错字并保存，本机将自动提取正确专词沉淀到个人记忆。");
            hint.Margin = new Thickness(0, 0, 0, 8);
            DockPanel.SetDock(hint, Dock.Top);
            stack.Children.Add(hint);
            stack.Children.Add(_box);

            Content = WithButtons(stack,
                UiKit.Button(Strings.Cancel, (_, _) => { DialogResult = false; }),
                UiKit.Button(Strings.Save, (_, _) => { DialogResult = true; }, primary: true));
            Loaded += (_, _) => { _box.Focus(); _box.SelectAll(); };
        }
    }
}
