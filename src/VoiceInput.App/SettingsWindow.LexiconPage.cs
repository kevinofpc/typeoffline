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

}
