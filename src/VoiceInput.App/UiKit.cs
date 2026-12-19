using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using VoiceInput.Core;

namespace VoiceInput.App;

/// <summary>窗口的公共样式与表单控件工具（纯原生 WPF 构建，零第三方 UI 库依赖，统一消费 ThemeTokens 与 ModernTheme）。</summary>
public static class UiKit
{
    public static FontFamily Font => ThemeTokens.UiFont;
    public static Brush TextPrimary => ThemeTokens.Current.TextPrimary;
    public static Brush TextSecondary => ThemeTokens.Current.TextSecondary;
    public static Brush Muted => ThemeTokens.Current.TextMuted;
    public static Brush Accent => ThemeTokens.Current.Accent;
    public static Brush AccentSoft => ThemeTokens.Current.AccentSoft;
    public static Brush AccentBorder => ThemeTokens.Current.AccentBorder;
    public static Brush CanvasBg => ThemeTokens.Current.CanvasBg;
    public static Brush SidebarBg => ThemeTokens.Current.SidebarBg;
    public static Brush CardBg => ThemeTokens.Current.CardBg;
    public static Brush CardBorder => ThemeTokens.Current.CardBorder;
    public static Brush DividerBrush => ThemeTokens.Current.Divider;
    public static Brush ControlFill => ThemeTokens.Current.ControlFill;
    public static Brush ControlHoverFill => ThemeTokens.Current.ControlHoverFill;
    public static Brush SuccessBrush => ThemeTokens.Current.Success;
    public static Brush DangerBrush => ThemeTokens.Current.Danger;

    /// <summary>现代纯白圆角分组卡片（参考豆包 PC 端：12px 圆角、极细腻 1px 描边、充裕留白）。</summary>
    public static Border Card(UIElement child, Brush? background = null, Brush? border = null, Thickness? padding = null, Thickness? margin = null) => new()
    {
        Background = background ?? CardBg,
        BorderBrush = border ?? CardBorder,
        BorderThickness = new Thickness(1),
        CornerRadius = ThemeTokens.RadiusCard,
        Padding = padding ?? new Thickness(20, 16, 20, 16),
        Margin = margin ?? new Thickness(0, 0, 0, 12),
        SnapsToDevicePixels = true,
        Child = child,
    };

    public static Border CardDivider(double verticalMargin = 13) => new()
    {
        Height = 1,
        Background = DividerBrush,
        Margin = new Thickness(0, verticalMargin, 0, verticalMargin),
    };

    /// <summary>紧凑状态徽章（含小圆点指示，例如“纯本地离线”“离线自检达标”）。</summary>
    public static Border StatusBadge(string text, Brush bg, Brush border, Brush fg, Brush? dotBrush = null)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (dotBrush != null)
        {
            row.Children.Add(new System.Windows.Shapes.Ellipse
            {
                Width = 6,
                Height = 6,
                Fill = dotBrush,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0),
            });
        }
        row.Children.Add(new TextBlock
        {
            Text = text,
            FontSize = 11.5,
            FontWeight = FontWeights.Medium,
            Foreground = fg,
            VerticalAlignment = VerticalAlignment.Center,
        });
        return new Border
        {
            Background = bg,
            BorderBrush = border,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(11),
            Padding = new Thickness(9, 3, 9, 3),
            VerticalAlignment = VerticalAlignment.Center,
            Child = row,
        };
    }

    /// <summary>轻量现代圆角开关（44×24px，对齐豆包 PC 端，零第三方依赖，支持点击即时切换与策略锁定置灰）。</summary>
    public sealed class ToggleSwitch : Border
    {
        private readonly Border _thumb;
        private bool _isOn;
        private bool _locked;

        public event Action<bool>? Toggled;

        public bool IsOn
        {
            get => _isOn;
            set { _isOn = value; UpdateVisual(); }
        }

        public bool Locked
        {
            get => _locked;
            set { _locked = value; IsEnabled = !value; UpdateVisual(); }
        }

        public ToggleSwitch(bool initial = false)
        {
            Width = 44;
            Height = 24;
            CornerRadius = new CornerRadius(12);
            Cursor = System.Windows.Input.Cursors.Hand;
            VerticalAlignment = VerticalAlignment.Center;
            HorizontalAlignment = HorizontalAlignment.Right;
            SnapsToDevicePixels = true;

            _thumb = new Border
            {
                Width = 18,
                Height = 18,
                CornerRadius = new CornerRadius(9),
                Background = Brushes.White,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(3, 0, 3, 0),
                Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 4, ShadowDepth = 1, Opacity = 0.16, Color = Colors.Black },
            };
            Child = _thumb;
            _isOn = initial;
            UpdateVisual();

            MouseLeftButtonUp += (_, e) =>
            {
                if (_locked || !IsEnabled) return;
                _isOn = !_isOn;
                UpdateVisual();
                Toggled?.Invoke(_isOn);
                e.Handled = true;
            };
        }

        private void UpdateVisual()
        {
            Opacity = _locked ? 0.45 : 1.0;
            Background = _isOn ? ThemeTokens.Current.Accent : ThemeTokens.Current.SwitchOff;
            _thumb.HorizontalAlignment = _isOn ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        }
    }

    /// <summary>卡片内单行设置项：左侧主标题+副标题（+策略锁徽标），右侧控件。</summary>
    public static Grid SettingRow(string title, string? subtitle, FrameworkElement control, bool locked = false)
    {
        var g = new Grid { MinHeight = 32 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var left = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 18, 0) };
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal };
        titleRow.Children.Add(new TextBlock { Text = title, FontSize = 14, FontWeight = FontWeights.Medium, Foreground = TextPrimary });
        if (locked)
        {
            titleRow.Children.Add(new Border
            {
                Background = ThemeTokens.Current.WarningSoft,
                BorderBrush = ThemeTokens.Current.WarningBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 1, 6, 1),
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = Strings.LockedByAdmin, FontSize = 11, Foreground = ThemeTokens.Current.WarningText },
            });
        }
        left.Children.Add(titleRow);
        if (!string.IsNullOrEmpty(subtitle))
            left.Children.Add(new TextBlock { Text = subtitle, FontSize = 12, Foreground = Muted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0), LineHeight = 18 });

        if (locked)
        {
            if (control is ToggleSwitch ts) ts.Locked = true;
            else control.IsEnabled = false;
        }
        control.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(left, 0);
        Grid.SetColumn(control, 1);
        g.Children.Add(left);
        g.Children.Add(control);
        return g;
    }

    public static void Style(Window w, string title, double width, double height)
    {
        w.Title = title;
        w.Width = width;
        w.Height = height;
        w.FontFamily = Font;
        w.FontSize = 13;
        w.Foreground = TextPrimary;
        w.Background = CanvasBg;
        w.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        w.ResizeMode = ResizeMode.CanResize;
        TextOptions.SetTextFormattingMode(w, TextFormattingMode.Display);
        WindowChromeHelper.ApplyModernChrome(w);
        try { w.Icon = System.Windows.Media.Imaging.BitmapFrame.Create(new Uri("pack://application:,,,/Assets/app.ico")); }
        catch (Exception ex) { VoiceInput.Core.Log.Debug($"UiKit.StyleWindow icon load skipped: {ex.GetType().Name}"); }
    }

    public static TextBlock Header(string text) => new()
    {
        Text = text, FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = TextPrimary, Margin = new Thickness(0, 14, 0, 6),
    };

    public static TextBlock Note(string text) => new()
    {
        Text = text, Foreground = Muted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 4), FontSize = 12, LineHeight = 18,
    };

    public static TextBlock Label(string text) => new() { Text = text, Foreground = TextSecondary, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 6, 12, 6) };

    public sealed record Choice(string Value, string Display) { public override string ToString() => Display; }

    /// <summary>常规圆角柔灰下拉框。</summary>
    public static ComboBox Combo(IEnumerable<Choice> items, string selected)
    {
        var cb = new ComboBox { MinWidth = 220, Margin = new Thickness(0, 4, 0, 4), VerticalAlignment = VerticalAlignment.Center };
        foreach (var i in items) cb.Items.Add(i);
        cb.SelectedItem = cb.Items.Cast<Choice>().FirstOrDefault(c => c.Value == selected) ?? (cb.Items.Count > 0 ? cb.Items[0] : null);
        return cb;
    }

    /// <summary>豆包 PC 端风格无边框内联选择器（文字 + 上下双箭头 ↕，悬停浮现浅灰圆角底）。</summary>
    public static ComboBox InlineCombo(IEnumerable<Choice> items, string selected, double minWidth = 110, double maxWidth = 260)
    {
        var cb = new ComboBox
        {
            MinWidth = minWidth,
            MaxWidth = maxWidth,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        if (Application.Current?.TryFindResource(ModernTheme.InlineComboStyleKey) is Style st)
            cb.Style = st;
        foreach (var i in items) cb.Items.Add(i);
        cb.SelectedItem = cb.Items.Cast<Choice>().FirstOrDefault(c => c.Value == selected) ?? (cb.Items.Count > 0 ? cb.Items[0] : null);
        return cb;
    }

    public static string? Value(ComboBox cb) => (cb.SelectedItem as Choice)?.Value;

    public static CheckBox Check(string text, bool value) => new() { Content = text, IsChecked = value, Margin = new Thickness(0, 6, 0, 6) };

    public static Button Button(string text, RoutedEventHandler click, bool primary = false)
    {
        var b = new Button { Content = text, MinWidth = 84, Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(8, 0, 0, 0) };
        if (primary)
        {
            b.IsDefault = true;
            if (Application.Current?.TryFindResource(ModernTheme.PrimaryButtonStyleKey) is Style st) b.Style = st;
            else { b.Background = Accent; b.Foreground = Brushes.White; b.BorderBrush = Accent; }
        }
        else if (Application.Current?.TryFindResource(ModernTheme.SecondaryButtonStyleKey) is Style st)
        {
            b.Style = st;
        }
        b.Click += click;
        return b;
    }

    public static Button IconButton(Geometry icon, string text, RoutedEventHandler click, bool ghost = false, bool danger = false, bool primary = false)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var stroke = primary ? Brushes.White : danger ? ThemeTokens.Current.Danger : ThemeTokens.Current.TextSecondary;
        content.Children.Add(VectorIcons.Stroke(icon, 14, stroke, 1.7, new Thickness(0, 0, 5, 0)));
        content.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center });

        var b = new Button { Content = content };
        string key = primary ? ModernTheme.PrimaryButtonStyleKey
            : danger ? ModernTheme.DangerGhostButtonStyleKey
            : ghost ? ModernTheme.GhostButtonStyleKey
            : ModernTheme.SecondaryButtonStyleKey;
        if (Application.Current?.TryFindResource(key) is Style st) b.Style = st;
        b.Click += click;
        return b;
    }

    public static Button GhostButton(string text, RoutedEventHandler click, bool danger = false)
    {
        var b = new Button { Content = text };
        string key = danger ? ModernTheme.DangerGhostButtonStyleKey : ModernTheme.GhostButtonStyleKey;
        if (Application.Current?.TryFindResource(key) is Style st) b.Style = st;
        b.Click += click;
        return b;
    }

    /// <summary>两列表单：左边标签，右边控件；被策略锁定的项变灰并注明“由管理员设置”。</summary>
    public sealed class Form
    {
        public Grid Grid { get; } = new();

        public Form()
        {
            Grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }

        public void Row(string label, FrameworkElement control, bool locked = false, string? note = null)
        {
            int r = Grid.RowDefinitions.Count;
            Grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var l = UiKit.Label(label);
            Grid.SetRow(l, r); Grid.SetColumn(l, 0);
            Grid.Children.Add(l);
            var panel = new StackPanel { Orientation = Orientation.Vertical };
            panel.Children.Add(control);
            if (locked) { control.IsEnabled = false; panel.Children.Add(Note(Strings.LockedByAdmin)); }
            if (note != null) panel.Children.Add(Note(note));
            Grid.SetRow(panel, r); Grid.SetColumn(panel, 1);
            Grid.Children.Add(panel);
        }

        public void Full(FrameworkElement control, bool locked = false)
        {
            int r = Grid.RowDefinitions.Count;
            Grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var panel = new StackPanel();
            panel.Children.Add(control);
            if (locked) { control.IsEnabled = false; panel.Children.Add(Note(Strings.LockedByAdmin)); }
            Grid.SetRow(panel, r); Grid.SetColumn(panel, 0); Grid.SetColumnSpan(panel, 2);
            Grid.Children.Add(panel);
        }
    }

    public static DockPanel WithButtons(UIElement body, params Button[] buttons)
    {
        var dock = new DockPanel { Margin = new Thickness(18) };
        var bar = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        foreach (var b in buttons) bar.Children.Add(b);
        DockPanel.SetDock(bar, Dock.Bottom);
        dock.Children.Add(bar);
        dock.Children.Add(body);
        return dock;
    }
}

/// <summary>性能自检（FR-14、FR-37、FR-50）：逐个在子进程里测已安装的识别、预览与轻度润色模型。</summary>
public static class SelfTestRunner
{
    public sealed record Outcome(
        List<SelfTestRecord> Results,
        string? Chosen,
        List<PreviewTestRecord> PreviewResults,
        string? ChosenPreview,
        List<PolishTestRecord> PolishResults,
        string? ChosenPolish,
        bool PreviewDowngradedForPolish);

    public static Outcome Run(AppController c, Action<string> progress)
    {
        var cfg = c.Config.Effective;
        var dir = c.Paths.ModelsDir;
        var wav = c.SelfTestWavPath;
        int threads = cfg.EffectiveThreads;
        var results = new List<SelfTestRecord>();
        var models = ModelCatalog.Installed(dir, ModelCatalog.ProductOffline).ToList();
        // 按 modelPriority 顺序测，便于提前看到首选模型的结果
        models = models.OrderBy(m => { int i = cfg.ModelPriority.IndexOf(m.Id); return i < 0 ? 99 : i; }).ToList();
        foreach (var m in models)
        {
            progress(string.Format(Strings.WizardTesting, m.DisplayName));
            var r = SelfTest.RunChild<SelfTestRecord>(Program.ExePath,
                new[] { "--selftest-model", m.Id, threads.ToString(), dir, wav }, TimeSpan.FromMinutes(3))
                ?? new SelfTestRecord { ModelId = m.Id, Ok = false, Error = "子进程无结果" };
            results.Add(r);
            Log.Info($"自检 {m.Id}: ok={r.Ok} 耗时 {r.Seconds:F2}s 内存 {r.PeakMemoryMb:F0}MB 加载 {r.LoadSeconds:F1}s {r.Error}");
        }
        var chosen = SelfTest.Choose(results, cfg.ModelPriority);

        var previewResults = new List<PreviewTestRecord>();
        string? chosenPreview = null;
        var finalModel = chosen != null ? ModelCatalog.Find(chosen) : null;
        if (finalModel != null)
        {
            foreach (var pm in ModelCatalog.Installed(dir, ModelCatalog.Preview))
            {
                progress(string.Format(Strings.WizardTesting, pm.DisplayName));
                var r = SelfTest.RunChild<PreviewTestRecord>(Program.ExePath,
                    new[] { "--selftest-preview", pm.Id, finalModel.Id, threads.ToString(), dir, wav }, TimeSpan.FromMinutes(3))
                    ?? new PreviewTestRecord { ModelId = pm.Id, Ok = false, Error = "子进程无结果" };
                previewResults.Add(r);
                Log.Info($"预览自检 {pm.Id}: ok={r.Ok} 实时率 {r.Rtf:F2} 合计内存 {r.CombinedPeakMemoryMb:F0}MB {r.Error}");
            }
            chosenPreview = SelfTest.ChoosePreview(previewResults);
        }

        // FR-50：轻度润色叠加自检与自动降级（优先关闭实时预览释放内存，仍不达标则自动关闭润色）
        var polishResults = new List<PolishTestRecord>();
        string? chosenPolish = null;
        bool previewDowngraded = false;
        if (finalModel != null)
        {
            var installedPolish = PolishModelCatalog.Installed(dir);
            foreach (var pm in installedPolish)
            {
                progress(string.Format(Strings.WizardTesting, pm.DisplayName));
                var r = SelfTest.RunChild<PolishTestRecord>(Program.ExePath,
                    new[] { "--selftest-polish", pm.Id, finalModel.Id, chosenPreview ?? "none", threads.ToString(), dir, wav, cfg.PolishLookupDecoding ? "on" : "off" },
                    TimeSpan.FromMinutes(3))
                    ?? new PolishTestRecord { ModelId = pm.Id, FinalModelId = finalModel.Id, Ok = false, Error = "子进程无结果" };
                polishResults.Add(r);
                Log.Info($"润色自检 {pm.Id}: ok={r.Ok} 40字中位 {r.Median40CharSeconds:F2}s 叠加内存 {r.CombinedPeakMemoryMb:F0}MB 含预览 {r.CombinedWithPreviewPeakMemoryMb:F0}MB {r.Error}");
            }
            if (polishResults.Count > 0)
            {
                var dec = SelfTest.DecidePolishAndPreview(finalModel.Id, chosenPreview, polishResults);
                chosenPreview = dec.FinalPreviewModelId;
                chosenPolish = dec.ChosenPolishModelId;
                previewDowngraded = dec.PreviewDowngraded;
            }
        }

        c.Config.Update(u =>
        {
            u.SelfTestResults = results;
            u.AutoModel = chosen;
            u.PreviewTestResults = previewResults;
            u.AutoPreview = chosenPreview != null;
            u.AutoPreviewModel = chosenPreview;
            u.PolishTestResults = polishResults;
            u.AutoPolish = chosenPolish != null;
            u.AutoPolishModel = chosenPolish;
        });
        return new Outcome(results, chosen, previewResults, chosenPreview, polishResults, chosenPolish, previewDowngraded);
    }

    public static string Describe(Outcome o)
    {
        var lines = new List<string>();
        foreach (var r in o.Results)
        {
            var name = ModelCatalog.Find(r.ModelId)?.DisplayName ?? r.ModelId;
            lines.Add(r.Ok
                ? string.Format(Strings.SelfTestResultLine, name, r.Seconds, r.PeakMemoryMb,
                    r.Seconds <= SelfTest.MaxSeconds && r.PeakMemoryMb <= SelfTest.MaxMemoryMb ? Strings.SelfTestOk : Strings.SelfTestSlow)
                : string.Format(Strings.SelfTestFailedLine, name));
        }
        if (o.Chosen == null) lines.Add(Strings.WizardTestNoModel);
        else lines.Add(string.Format(Strings.WizardTestDone, ModelCatalog.Find(o.Chosen)?.DisplayName ?? o.Chosen));
        if (o.PreviewResults.Count == 0) lines.Add(Strings.PreviewNoModel);
        else if (o.ChosenPreview != null)
        {
            var p = o.PreviewResults.FirstOrDefault(x => x.ModelId == o.ChosenPreview);
            if (p != null) lines.Add(string.Format(Strings.PreviewResultOn, ModelCatalog.Find(p.ModelId)?.DisplayName, p.Rtf));
        }
        else lines.Add(Strings.PreviewResultOff);

        if (o.PolishResults.Count == 0) lines.Add(Strings.PolishNoModel);
        else if (o.ChosenPolish != null)
        {
            var p = o.PolishResults.FirstOrDefault(x => string.Equals(x.ModelId, o.ChosenPolish, StringComparison.OrdinalIgnoreCase));
            var name = PolishModelCatalog.Find(o.ChosenPolish)?.DisplayName ?? o.ChosenPolish;
            if (p != null)
            {
                double mem = o.ChosenPreview != null && p.CombinedWithPreviewPeakMemoryMb > 0 ? p.CombinedWithPreviewPeakMemoryMb : p.CombinedPeakMemoryMb;
                lines.Add(string.Format(o.PreviewDowngradedForPolish ? Strings.PolishResultOnNoPreview : Strings.PolishResultOn, name, p.Median40CharSeconds, mem));
            }
        }
        else lines.Add(Strings.PolishResultOff);
        return string.Join("\n", lines);
    }
}
