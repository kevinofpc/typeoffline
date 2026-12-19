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
