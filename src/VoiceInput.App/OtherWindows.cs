using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using VoiceInput.Core;
using VoiceInput.Platform;
using static VoiceInput.App.UiKit;

namespace VoiceInput.App;

/// <summary>热词窗口：企业词库（只读）、个人热词、替换规则（FR-20、FR-21）。保存后立即生效（FR-25）。</summary>
public sealed class HotwordsWindow : Window
{
    public HotwordsWindow(AppController c)
    {
        Style(this, Strings.HotwordsTitle, 640, 680);
        var ent = c.Lexicon.EnterpriseHotwords;
        var entRules = c.Lexicon.EnterpriseRules;
        var entBox = new TextBox
        {
            IsReadOnly = true, Height = 110, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, TextWrapping = TextWrapping.Wrap,
            Text = ent.Count == 0 && entRules.Count == 0 ? Strings.HotwordsEnterpriseEmpty
                : string.Join("、", ent) + (entRules.Count > 0 ? "\n" + string.Join("\n", entRules.Select(r => $"{r.From} = {r.To}")) : ""),
            Background = new SolidColorBrush(Color.FromRgb(0xF3, 0xF4, 0xF6)),
        };
        var personal = new TextBox { AcceptsReturn = true, Height = 200, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Text = c.Lexicon.ReadPersonalHotwords(), FontFamily = Font };
        var rules = new TextBox { AcceptsReturn = true, Height = 120, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Text = c.Lexicon.ReadPersonalRules(), FontFamily = Font };
        var status = Note("");
        var stack = new StackPanel();
        stack.Children.Add(Header(Strings.HotwordsEnterprise));
        if (c.Lexicon.EnterpriseSyncStatus != null) stack.Children.Add(Note(c.Lexicon.EnterpriseSyncStatus));
        stack.Children.Add(entBox);
        if (c.Lexicon.BuiltinHotwords.Count > 0)
            stack.Children.Add(Note($"随包内置行业热词：已默认加载 {c.Lexicon.BuiltinHotwords.Count} 个（优先级低于企业与个人词库；如需停用可删除程序目录 lexicon\\default_hotwords.txt）。"));
        stack.Children.Add(Header(Strings.HotwordsPersonal));
        stack.Children.Add(personal);
        stack.Children.Add(Header(Strings.HotwordsRules));
        stack.Children.Add(rules);
        stack.Children.Add(status);
        Content = WithButtons(new ScrollViewer { Content = stack, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            UiKit.Button(Strings.Save, (_, _) =>
            {
                try
                {
                    c.Lexicon.SavePersonal(EnsureNewline(personal.Text), EnsureNewline(rules.Text));
                    status.Text = Strings.HotwordsSaved;
                }
                catch (Exception e) { Log.Error("保存热词失败", e); status.Text = e.Message; }
            }, primary: true),
            UiKit.Button(Strings.Close, (_, _) => Close()));
    }

    private static string EnsureNewline(string s) => s.Length > 0 && !s.EndsWith('\n') ? s + "\n" : s;
}

/// <summary>v1.9.0 独立历史记录窗口（从托盘右键「历史记录…」打开，复用现代卡片搜索、原文对比与改错学习视图）。</summary>
public sealed class HistoryWindow : Window
{
    private readonly AppController _c;
    private readonly HistoryPageBuilder _page;
    private readonly Border _toastPill;
    private readonly TextBlock _toastText;
    private readonly System.Windows.Threading.DispatcherTimer _toastTimer;

    public HistoryWindow(AppController c)
    {
        _c = c;
        Style(this, Strings.HistoryTitle, 740, 580);
        MinWidth = 620;
        MinHeight = 460;
        Background = CanvasBg;

        _toastText = new TextBlock
        {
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
            Child = _toastText,
        };
        _toastTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2000) };
        _toastTimer.Tick += (_, _) => { _toastTimer.Stop(); _toastPill.Visibility = Visibility.Collapsed; };

        void FlashSaved(string msg)
        {
            _toastText.Text = msg;
            _toastText.Foreground = ThemeTokens.Current.SuccessText;
            _toastPill.Background = ThemeTokens.Current.SuccessSoft;
            _toastPill.BorderBrush = ThemeTokens.Current.SuccessBorder;
            _toastPill.Visibility = Visibility.Visible;
            _toastTimer.Stop();
            _toastTimer.Start();
        }
        void FlashWarn(string msg)
        {
            _toastText.Text = msg;
            _toastText.Foreground = DangerBrush;
            _toastPill.Background = ThemeTokens.Current.DangerSoft;
            _toastPill.BorderBrush = ThemeTokens.Current.Danger;
            _toastPill.Visibility = Visibility.Visible;
            _toastTimer.Stop();
            _toastTimer.Start();
        }

        _page = new HistoryPageBuilder(this, _c, FlashSaved, FlashWarn, (change, toast) =>
        {
            _c.Config.Update(change);
            FlashSaved(toast ?? "✓ 已自动保存并生效");
        });

        var dock = new DockPanel { Margin = new Thickness(24, 18, 22, 16) };
        var header = new Grid { Margin = new Thickness(0, 0, 0, 14) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var title = new TextBlock { Text = "历史记录", FontSize = 19, FontWeight = FontWeights.SemiBold, Foreground = TextPrimary, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(title, 0);
        Grid.SetColumn(_toastPill, 1);
        header.Children.Add(title);
        header.Children.Add(_toastPill);
        DockPanel.SetDock(header, Dock.Top);
        dock.Children.Add(header);

        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Padding = new Thickness(0, 0, 6, 4),
            Content = _page.Root,
        };
        dock.Children.Add(scroll);
        Content = dock;

        Action refresh = () => Dispatcher.BeginInvoke(() => _page.RebuildList());
        _c.History.Changed += refresh;
        Closed += (_, _) => _c.History.Changed -= refresh;
    }
}

/// <summary>FR-43 关于页：版本号、当前模型、润色模型状态、线程数和上一次识别/润色耗时。</summary>
public sealed class AboutWindow : Window
{
    public AboutWindow(AppController c)
    {
        Style(this, Strings.AboutTitle, 540, 460);
        ResizeMode = ResizeMode.NoResize;
        var form = new Form();
        void Row(string k, string v) => form.Row(k, new TextBlock { Text = v, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap });
        Row(Strings.AboutVersion, Program.Version);
        Row(Strings.AboutModel, c.CurrentModelName ?? (c.IsLoading ? Strings.LoadingModel : Strings.AboutNone));
        var polishStatus = c.PolishModelName != null
            ? $"{c.PolishModelName}（{c.PolishComputeBackend ?? "CPU"} · Lookup {(c.PolishLookupActive ? "开" : "关")}）"
            : c.IsLoading ? Strings.LoadingModel
            : PolishModelCatalog.Installed(c.Paths.ModelsDir).Count == 0 ? Strings.PolishStatusNotInstalled
            : Strings.PolishStatusOff;
        Row(Strings.AboutPolish, polishStatus);
        Row(Strings.AboutThreads, c.CurrentThreads > 0 ? c.CurrentThreads.ToString() : Strings.AboutNone);
        string lastText = Strings.AboutNone;
        if (c.LastLatencyMs is { } ms)
        {
            var r = c.LastResult;
            var polishPart = r == null ? ""
                : r.PolishMs > 0 ? $"，润色 {r.PolishMs / 1000:F2} 秒{(r.PolishFallback ? "（规则回退）" : "")}"
                : r.PolishNote == "short_direct" ? "（短句直出）"
                : "";
            lastText = $"{ms / 1000:F2} 秒（识别 {r?.AsrMs / 1000:F2} 秒{polishPart}，音频 {r?.AudioSeconds:F1} 秒）";
        }
        Row(Strings.AboutLastLatency, lastText);
        Row(Strings.AboutPreview, c.PreviewModelName ?? Strings.PreviewOff);
        Row(Strings.AboutMemory, $"{Hardware.PrivateBytes() / 1048576} MB");
        Row("CPU", $"{Hardware.CpuName()}（物理核心 {Hardware.PhysicalCores}）");
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock { Text = Strings.AppName, FontSize = 18, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) });
        stack.Children.Add(form.Grid);
        stack.Children.Add(Note(Strings.AboutOffline));
        Content = WithButtons(stack,
            UiKit.Button(Strings.AboutLogs, (_, _) =>
            {
                try { Process.Start(new ProcessStartInfo("explorer.exe", c.Paths.LogDir) { UseShellExecute = true }); }
                catch (Exception ex) { Log.Warn($"打开日志目录失败: {ex.GetType().Name}"); }
            }),
            UiKit.Button(Strings.Close, (_, _) => Close(), primary: true));
    }
}

/// <summary>FR-32 / P1-1 现代卡片式首次启动向导：麦克风波形检测 → 本机性能自检 → 快捷键上手。</summary>
public sealed class WizardWindow : Window, IDisposable
{
    private readonly AppController _c;
    private int _step;
    private readonly ContentControl _body = new();
    private readonly Border[] _stepBadges = new Border[3];
    private readonly TextBlock[] _stepLabels = new TextBlock[3];
    private readonly Button _next, _skip;
    private MicrophoneCapture? _testMic;
    private readonly System.Windows.Shapes.Rectangle[] _meterBars = new System.Windows.Shapes.Rectangle[DoubaoWaveEnvelope.BarCount];
    private readonly double[] _meterHeights = new double[DoubaoWaveEnvelope.BarCount];
    private readonly DoubaoWaveEnvelope _meterEnv = new();
    private TextBlock? _testStatus;
    private bool _testing;
    private bool _testDone;

    public WizardWindow(AppController c)
    {
        _c = c;
        Style(this, Strings.WizardTitle, 640, 480);
        ResizeMode = ResizeMode.NoResize;
        Background = CanvasBg;

        var dock = new DockPanel { Margin = new Thickness(24, 20, 24, 20) };

        // 顶部 3 步水平进度条
        var stepper = new Grid { Margin = new Thickness(0, 0, 0, 18) };
        string[] titles = { "1. 麦克风检测", "2. 本机性能自检", "3. 快捷键上手" };
        for (int i = 0; i < 3; i++)
        {
            stepper.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var pill = new Border
            {
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 7, 10, 7),
                Margin = new Thickness(i == 0 ? 0 : 6, 0, i == 2 ? 0 : 6, 0),
                BorderThickness = new Thickness(1),
            };
            var lbl = new TextBlock { Text = titles[i], FontSize = 12.5, HorizontalAlignment = HorizontalAlignment.Center };
            pill.Child = lbl;
            _stepBadges[i] = pill;
            _stepLabels[i] = lbl;
            Grid.SetColumn(pill, i);
            stepper.Children.Add(pill);
        }
        DockPanel.SetDock(stepper, Dock.Top);
        dock.Children.Add(stepper);

        // 底部按钮栏
        _next = UiKit.Button(Strings.WizardNext, (_, _) => Next(), primary: true);
        _skip = UiKit.Button(Strings.WizardSkip, (_, _) => Finish(skipped: true));
        var bar = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        bar.Children.Add(_skip);
        bar.Children.Add(_next);
        DockPanel.SetDock(bar, Dock.Bottom);
        dock.Children.Add(bar);

        dock.Children.Add(_body);
        Content = dock;
        Closed += (_, _) => StopMic();
        ShowStep(0);
    }

    private void UpdateStepper(int s)
    {
        for (int i = 0; i < 3; i++)
        {
            bool cur = i == s;
            bool done = i < s;
            _stepBadges[i].Background = cur ? AccentSoft : done ? ThemeTokens.Current.SuccessSoft : CardBg;
            _stepBadges[i].BorderBrush = cur ? AccentBorder : done ? ThemeTokens.Current.SuccessBorder : CardBorder;
            _stepLabels[i].Foreground = cur ? Accent : done ? ThemeTokens.Current.SuccessText : Muted;
            _stepLabels[i].FontWeight = cur ? FontWeights.SemiBold : FontWeights.Normal;
        }
    }

    private void ShowStep(int s)
    {
        _step = s;
        UpdateStepper(s);
        var stack = new StackPanel();
        switch (s)
        {
            case 0:
                stack.Children.Add(new TextBlock { Text = "请先确认麦克风收音正常", FontSize = 16, FontWeight = FontWeights.SemiBold, Foreground = TextPrimary });
                stack.Children.Add(Note("对着麦克风随便说一句话，下方豆包同款深黑声波胶囊随声音起伏即表示收音正常。"));

                var waveBox = new Border
                {
                    Background = ThemeTokens.CapsuleBg,
                    BorderBrush = ThemeTokens.CapsuleRim,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(17),
                    Height = 34,
                    Padding = new Thickness(14, 0, 14, 0),
                    Margin = new Thickness(0, 16, 0, 16),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 16, ShadowDepth = 4, Opacity = 0.28, Color = Colors.Black },
                };
                var waveRow = new StackPanel { Orientation = Orientation.Horizontal, Height = 20, VerticalAlignment = VerticalAlignment.Center };
                var waveBrushes = ThemeTokens.BuildDoubaoWaveBrushes(_meterBars.Length);
                for (int i = 0; i < _meterBars.Length; i++)
                {
                    _meterBars[i] = new System.Windows.Shapes.Rectangle
                    {
                        Width = 2.0, Height = 2.8, Fill = waveBrushes[i], RadiusX = 1.0, RadiusY = 1.0,
                        Margin = new Thickness(1.1, 0, 1.1, 0), VerticalAlignment = VerticalAlignment.Center,
                    };
                    waveRow.Children.Add(_meterBars[i]);
                }
                waveBox.Child = waveRow;
                stack.Children.Add(waveBox);

                // 快速切换麦克风
                var mics = new List<Choice> { new("default", "自动检测") };
                mics.AddRange(MicrophoneCapture.ListDevices().Distinct().Select(n => new Choice(n, n)));
                var micCombo = InlineCombo(mics, _c.Config.Effective.Microphone, minWidth: 130, maxWidth: 260);
                micCombo.SelectionChanged += (_, _) =>
                {
                    var v = Value(micCombo);
                    if (v == null) return;
                    _c.Config.Update(u => u.Microphone = v);
                    StopMic();
                    StartMic();
                };
                stack.Children.Add(SettingRow("当前麦克风", "蓝牙或 USB 耳麦建议在设置页开启“保持麦克风常开”防首字吞音", micCombo));

                var st = MicrophoneCapture.Check();
                if (st != MicStatus.Ok)
                    stack.Children.Add(new TextBlock { Text = st == MicStatus.PrivacyDenied ? Strings.MicPrivacyDenied : Strings.WizardMicNotFound, Foreground = DangerBrush, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0), FontSize = 12.5 });
                else StartMic();
                _next.Content = Strings.WizardNext;
                break;

            case 1:
                StopMic();
                stack.Children.Add(new TextBlock { Text = "自动匹配本机最优离线模型", FontSize = 16, FontWeight = FontWeights.SemiBold, Foreground = TextPrimary });
                stack.Children.Add(Note("用内置 10 秒测试音频实测本机 CPU 识别与 1.5B 智能纠错速度及内存（约 10–15 秒），全程 100% 离线。"));
                _testStatus = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 14, 0, 0), FontSize = 13, LineHeight = 22, Foreground = TextPrimary, Text = "点击下方「开始自检」即可自动完成配置。" };
                stack.Children.Add(_testStatus);
                _next.Content = Strings.WizardStartTest;
                break;

            case 2:
                var eff = _c.Config.Effective;
                var hk = Strings.HotkeyDisplay(eff.Hotkey);
                var tk = Strings.HotkeyDisplay(eff.ToggleHotkey);
                string toggleDesc = !string.IsNullOrEmpty(eff.ToggleHotkey)
                    ? $"单按 {tk} 开始连续说话，再按一次结束并上屏（可在设置里改任意键）"
                    : $"300ms 内双击 {hk} 开始连续口述，再按快捷键结束（设置页可绑独立单键）";
                stack.Children.Add(new TextBlock { Text = "已准备就绪，记住这 3 个操作即可", FontSize = 16, FontWeight = FontWeights.SemiBold, Foreground = TextPrimary, Margin = new Thickness(0, 0, 0, 12) });
                foreach (var (k, d) in new[]
                {
                    ($"长按 {hk}", "按住说话，松手自动纠错并输入到光标处（可在设置里改任意键）"),
                    (!string.IsNullOrEmpty(eff.ToggleHotkey) ? $"免按 {tk}" : "免按连续说", toggleDesc),
                    ("Esc 取消 / 托盘原稿", "说话中途按 Esc 取消；若需核对原文，按 Ctrl+Alt+Z 或右键托盘一键复制未润色原稿"),
                })
                {
                    var row = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
                    row.Children.Add(new TextBlock { Text = k, FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = Accent });
                    row.Children.Add(new TextBlock { Text = d, FontSize = 12.5, Foreground = Muted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) });
                    stack.Children.Add(row);
                }
                _next.Content = Strings.WizardFinish;
                _skip.Visibility = Visibility.Collapsed;
                break;
        }
        _body.Content = Card(stack, padding: new Thickness(22, 18, 22, 18));
    }

    private void StartMic()
    {
        try
        {
            _meterEnv.Reset();
            _testMic = new MicrophoneCapture();
            _testMic.Configure(_c.Config.Effective.Microphone, false);
            _testMic.Data += (lvl, _) => Dispatcher.BeginInvoke(() =>
            {
                _meterEnv.FillHeights(lvl, _meterHeights, minHeight: 2.8, maxHeight: 16.5);
                for (int i = 0; i < _meterBars.Length; i++)
                    if (_meterBars[i] != null) _meterBars[i].Height = _meterHeights[i];
            });
            if (_testMic.Start() != MicStatus.Ok) StopMic();
        }
        catch (Exception e) { Log.Warn("向导麦克风测试失败: " + e.GetType().Name); StopMic(); }
    }

    private void StopMic()
    {
        var m = _testMic;
        _testMic = null;
        if (m == null) return;
        Task.Run(() =>
        {
            try { m.Cancel(); m.Dispose(); }
            catch (Exception ex) { Log.Debug($"向导停止麦克风异常: {ex.GetType().Name}"); }
        });
    }

    public void Dispose() => StopMic();

    private void Next()
    {
        if (_step == 0) { ShowStep(1); return; }
        if (_step == 1)
        {
            if (_testDone) { ShowStep(2); return; }
            if (_testing) return;
            _testing = true;
            _next.IsEnabled = false;
            _skip.IsEnabled = false;
            Task.Run(() =>
            {
                var o = SelfTestRunner.Run(_c, msg => Dispatcher.BeginInvoke(() => { if (_testStatus != null) _testStatus.Text = msg; }));
                Dispatcher.BeginInvoke(() =>
                {
                    _testing = false;
                    _testDone = true;
                    if (_testStatus != null) _testStatus.Text = SelfTestRunner.Describe(o);
                    _next.Content = Strings.WizardNext;
                    _next.IsEnabled = true;
                    _skip.IsEnabled = true;
                });
            });
            return;
        }
        Finish(skipped: false);
    }

    private void Finish(bool skipped)
    {
        if (_testing) return;
        _c.Config.Update(u => u.WizardCompleted = true);
        Log.Info(skipped ? "跳过首次启动向导" : "完成首次启动向导");
        _c.ReloadModels();
        Close();
    }
}

/// <summary>
/// v1.7.0 G-04 轻量化「就地改错学习 + 他/她/它 一键替换」窗口：
/// 即使未开启历史记录，也可基于内存中的最近一句立即改错、一键切换他/她/它并把正确专词沉淀到本地记忆（绝不将原句写盘）。
/// </summary>
public sealed class QuickCorrectWindow : Window
{
    public QuickCorrectWindow(AppController c)
    {
        Style(this, Strings.QuickCorrectTitle, 560, 440);
        MinWidth = 480;
        MinHeight = 380;
        Background = CanvasBg;

        var original = c.LastFinalText ?? "";
        var root = new StackPanel { Margin = new Thickness(20, 16, 20, 12) };

        var statusNote = new TextBlock
        {
            FontSize = 12,
            Foreground = SuccessBrush,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 0),
            Visibility = Visibility.Collapsed,
        };

        void ShowFeedback(string msg, bool error = false)
        {
            statusNote.Text = msg;
            statusNote.Foreground = error ? DangerBrush : SuccessBrush;
            statusNote.Visibility = Visibility.Visible;
        }

        // 卡片 1：直接修改内存中的最近一句（含一键替换他/她/它）
        var editBox = new TextBox
        {
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Height = 96,
            Text = original,
            FontFamily = Font,
            Padding = new Thickness(8, 6, 8, 6),
            BorderBrush = CardBorder,
            Margin = new Thickness(0, 6, 0, 8),
        };

        var pinCheck = Check("同时固定写入个人热词（推荐，3 字及以上长期优先纠偏）", true);
        pinCheck.FontSize = 12;
        pinCheck.Margin = new Thickness(0, 2, 0, 0);

        var card1 = new StackPanel();
        card1.Children.Add(new TextBlock { Text = "修改最近一句识别结果（仅内存读取，不写盘）", FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = TextPrimary });
        card1.Children.Add(Note(string.IsNullOrEmpty(original)
            ? "本次启动尚无上屏内容，可直接在下方的“直接录入正确专词”卡片中添加专词。"
            : "直接把说错的字改对后点击“学习并复制”，本机将自动提取改错专词，下次即刻优先认对。"));
        card1.Children.Add(editBox);

        var pronounBar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
        pronounBar.Children.Add(new TextBlock { Text = "一键替换代词：", FontSize = 12, Foreground = Muted, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
        foreach (var ch in new[] { '他', '她', '它' })
        {
            char target = ch;
            var btn = UiKit.Button($"全部改“{target}”", (_, _) =>
            {
                var (next, count, _) = VoiceInput.Text.PronounReplacer.ReplaceWithCount(editBox.Text, target);
                if (count == 0) { ShowFeedback("当前文本中未检测到可替换的 他/她/它", error: true); return; }
                editBox.Text = next;
                c.CopyCorrectedText(next);
                ShowFeedback($"✓ 已将 {count} 处代词替换为“{target}”并复制到剪贴板（按 Ctrl+V 粘贴）");
            });
            btn.MinWidth = 0;
            btn.Padding = new Thickness(10, 4, 10, 4);
            btn.Margin = new Thickness(0, 0, 6, 0);
            btn.FontSize = 12;
            pronounBar.Children.Add(btn);
        }
        card1.Children.Add(pronounBar);

        var learnFromEditBtn = UiKit.Button("学习改错并复制修正文", (_, _) =>
        {
            var edited = (editBox.Text ?? "").Trim();
            if (edited.Length == 0) { ShowFeedback("内容为空，无法复制", error: true); return; }
            c.CopyCorrectedText(edited);
            var suggested = !string.IsNullOrEmpty(original) ? HistoryStore.SuggestHotword(original, edited) : null;
            if (suggested != null)
            {
                c.Learned.RecordCorrection(suggested);
                if (pinCheck.IsChecked == true && suggested.Length >= 3)
                    c.Lexicon.AddPersonalHotword(suggested);
                ShowFeedback($"✓ 已复制修正文本，并立即学会专词“{suggested}”（下次说话即生效）");
            }
            else
            {
                ShowFeedback("✓ 已复制修正文本到剪贴板（未检测到新增改错专词，可在下方手动录入）");
            }
        }, primary: true);
        learnFromEditBtn.Margin = new Thickness(0);

        var row1Footer = new DockPanel();
        DockPanel.SetDock(learnFromEditBtn, Dock.Right);
        row1Footer.Children.Add(learnFromEditBtn);
        row1Footer.Children.Add(pinCheck);
        card1.Children.Add(row1Footer);
        root.Children.Add(Card(card1));

        // 卡片 2：直接一步录入正确专词（无须先有上屏记录）
        var card2 = new StackPanel();
        card2.Children.Add(new TextBlock { Text = "直接录入正确专词（立即生效）", FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = TextPrimary });
        card2.Children.Add(Note("例如刚把“智汇通”听成“智慧通”、把同事名字听成同音字，直接输入正确写法即可立刻记入本机专词记忆。"));

        var directGrid = new Grid { Margin = new Thickness(0, 6, 0, 0) };
        directGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        directGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var wordBox = new TextBox
        {
            Height = 32,
            VerticalContentAlignment = VerticalAlignment.Center,
            Padding = new Thickness(8, 3, 8, 3),
            BorderBrush = CardBorder,
            FontFamily = Font,
            ToolTip = "输入 2–20 字的正确专词（例如：智汇通、常用人名或系统简称）",
        };
        var addWordBtn = UiKit.Button("立即记住该词", (_, _) =>
        {
            var w = (wordBox.Text ?? "").Trim();
            if (w.Length < 2 || w.Length > 20)
            {
                ShowFeedback("请输入 2–20 字的有效专词", error: true);
                return;
            }
            c.Learned.RecordCorrection(w);
            if (pinCheck.IsChecked == true && w.Length >= 3)
                c.Lexicon.AddPersonalHotword(w);
            wordBox.Text = "";
            ShowFeedback($"✓ 已将“{w}”加入本机活跃专词记忆{(pinCheck.IsChecked == true && w.Length >= 3 ? "与个人热词" : "")}，立即生效");
        });
        Grid.SetColumn(wordBox, 0);
        Grid.SetColumn(addWordBtn, 1);
        directGrid.Children.Add(wordBox);
        directGrid.Children.Add(addWordBtn);
        card2.Children.Add(directGrid);
        root.Children.Add(Card(card2));

        root.Children.Add(statusNote);

        Content = WithButtons(
            new ScrollViewer { Content = root, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            UiKit.Button(Strings.Close, (_, _) => Close()));

        Loaded += (_, _) =>
        {
            if (string.IsNullOrEmpty(original)) wordBox.Focus();
            else editBox.Focus();
        };
    }
}
