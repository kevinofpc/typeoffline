using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using VoiceInput.Core;
using VoiceInput.Platform;
using static VoiceInput.App.UiKit;

namespace VoiceInput.App;

/// <summary>
/// v2.2.0 「只听我的声音」5 秒本机声纹建档引导弹窗（默认不强制，按需开启）：
/// 引导用户自然朗读 2 句短语（共 ~5 秒），仅提取并保存 192 维不可逆浮点特征向量（768 字节），绝不保存原始录音文件。
/// </summary>
public sealed class SpeakerEnrollWindow : Window, IDisposable
{
    private static readonly string[] Prompts =
    {
        "今天下午三点在会议室讨论项目进度，请大家准时参加。",
        "把这份财务报表核对完发给我，谢谢大家配合。",
    };

    private readonly AppController _c;
    private readonly MicrophoneCapture _mic = new();
    private readonly List<float[]> _clips = new();
    private readonly DispatcherTimer _tickTimer;

    private readonly TextBlock _stepBadgeText;
    private readonly TextBlock _promptText;
    private readonly TextBlock _statusText;
    private readonly Border _levelBar;
    private readonly Border _levelTrack;
    private readonly Button _actionBtn;
    private readonly Button _cancelBtn;

    private int _step;
    private bool _recording;
    private bool _enrolling;
    private DateTime _recStartedUtc;

    public SpeakerEnrollWindow(AppController c)
    {
        _c = c;
        Style(this, Strings.SpeakerEnrollTitle, 500, 420);
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = CanvasBg;

        _mic.Configure(_c.Config.Effective.Microphone, keepOpen: false);
        _mic.Data += OnMicLevel;

        _tickTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _tickTimer.Tick += OnRecTick;

        var root = new StackPanel { Margin = new Thickness(24, 20, 24, 20) };

        // 顶部隐私保障徽章
        var privacyBadge = new Border
        {
            Background = ThemeTokens.Current.SuccessSoft,
            BorderBrush = ThemeTokens.Current.SuccessBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(10, 4, 10, 4),
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 0, 0, 14),
            Child = new TextBlock
            {
                Text = "纯本地离线 · 仅存 768 字节不可逆特征向量，不保存原始录音",
                FontSize = 11.5,
                Foreground = ThemeTokens.Current.SuccessText,
                FontWeight = FontWeights.Medium,
            },
        };
        root.Children.Add(privacyBadge);

        root.Children.Add(new TextBlock
        {
            Text = "5 秒建立本机主说话人声纹",
            FontSize = 18,
            FontWeight = FontWeights.SemiBold,
            Foreground = TextPrimary,
        });
        root.Children.Add(new TextBlock
        {
            Text = "按平时办公说话的正常音量，分两次朗读下方短句即可。建档后可屏蔽旁边同事聊天或打电话的误触发。",
            FontSize = 12.5,
            Foreground = Muted,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 5, 0, 14),
        });

        // 朗读提示语卡片
        var promptCard = new Border
        {
            Background = CardBg,
            BorderBrush = ThemeTokens.Current.CardBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = ThemeTokens.RadiusCard,
            Padding = new Thickness(18, 14, 18, 16),
            Margin = new Thickness(0, 0, 0, 14),
        };
        var promptStack = new StackPanel();
        _stepBadgeText = new TextBlock
        {
            Text = $"第 1 / {Prompts.Length} 句",
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = ThemeTokens.Current.Accent,
            Margin = new Thickness(0, 0, 0, 6),
        };
        _promptText = new TextBlock
        {
            Text = $"“{Prompts[0]}”",
            FontSize = 15.5,
            FontWeight = FontWeights.Medium,
            Foreground = TextPrimary,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 24,
        };
        promptStack.Children.Add(_stepBadgeText);
        promptStack.Children.Add(_promptText);

        // 实时拾音音量条
        _levelBar = new Border
        {
            Background = ThemeTokens.Current.Accent,
            CornerRadius = new CornerRadius(3),
            HorizontalAlignment = HorizontalAlignment.Left,
            Width = 0,
            Height = 6,
        };
        _levelTrack = new Border
        {
            Background = ControlFill,
            CornerRadius = new CornerRadius(3),
            Height = 6,
            Margin = new Thickness(0, 14, 0, 0),
            ClipToBounds = true,
            Child = _levelBar,
        };
        promptStack.Children.Add(_levelTrack);
        promptCard.Child = promptStack;
        root.Children.Add(promptCard);

        _statusText = new TextBlock
        {
            Text = "准备就绪，请点击下方按钮开始朗读第 1 句。",
            FontSize = 12.5,
            Foreground = TextSecondary,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 32,
            Margin = new Thickness(0, 0, 0, 12),
        };
        root.Children.Add(_statusText);

        var btnRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        _cancelBtn = UiKit.Button(Strings.Cancel, (_, _) => Close());
        _cancelBtn.Margin = new Thickness(0, 0, 8, 0);
        _actionBtn = UiKit.Button("开始朗读（第 1 句）", (_, _) => OnActionClicked(), primary: true);
        _actionBtn.Margin = new Thickness(0);
        btnRow.Children.Add(_cancelBtn);
        btnRow.Children.Add(_actionBtn);
        root.Children.Add(btnRow);

        Content = root;

        _c.Hotkey.SuspendedForCapture = true;
        Closed += (_, _) => Dispose();
    }

    private int _disposed;
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _tickTimer.Stop();
        _mic.Data -= OnMicLevel;
        try { if (_recording) _mic.Cancel(); }
        catch (Exception ex) { Log.Debug($"声纹建档取消录音异常: {ex.GetType().Name}"); }
        _mic.Dispose();
        _c.Hotkey.SuspendedForCapture = false;
    }

    private void OnActionClicked()
    {
        if (_enrolling) return;
        if (!_recording)
        {
            var st = _mic.Start();
            if (st != MicStatus.Ok)
            {
                _statusText.Foreground = DangerBrush;
                _statusText.Text = st == MicStatus.PrivacyDenied ? Strings.MicPrivacyDenied : Strings.MicOpenFailed;
                return;
            }
            _recording = true;
            _recStartedUtc = DateTime.UtcNow;
            _statusText.Foreground = ThemeTokens.Current.Accent;
            _statusText.Text = $"正在录音… 请自然读出第 {_step + 1} 句，读完点击按钮结束。";
            _actionBtn.Content = _step + 1 < Prompts.Length ? "读完了，继续下一句" : "读完了，开始建档";
            _tickTimer.Start();
        }
        else
        {
            FinishCurrentRecording();
        }
    }

    private void OnRecTick(object? sender, EventArgs e)
    {
        if (!_recording) return;
        double sec = (DateTime.UtcNow - _recStartedUtc).TotalSeconds;
        _statusText.Text = $"正在录音（{sec:F1} 秒）… 读完请点击按钮结束。";
        if (sec >= 8.0)
            FinishCurrentRecording();
    }

    private void OnMicLevel(float rms, float[] _)
    {
        if (!_recording) return;
        double norm = Math.Clamp(rms * 8.0, 0.04, 1.0);
        Dispatcher.BeginInvoke(() =>
        {
            double maxW = _levelTrack.ActualWidth > 0 ? _levelTrack.ActualWidth : 410;
            _levelBar.Width = maxW * norm;
        });
    }

    private void FinishCurrentRecording()
    {
        if (!_recording) return;
        _recording = false;
        _tickTimer.Stop();
        _levelBar.Width = 0;

        var audio = _mic.Stop(keepTail: true);
        if (audio.Length < 16000) // < 1.0s
        {
            _statusText.Foreground = DangerBrush;
            _statusText.Text = "录音过短，请完整朗读当前提示句（约 2–3 秒）。";
            _actionBtn.Content = $"重新朗读（第 {_step + 1} 句）";
            return;
        }

        _clips.Add(audio);
        _step++;

        if (_step < Prompts.Length)
        {
            _stepBadgeText.Text = $"第 {_step + 1} / {Prompts.Length} 句";
            _promptText.Text = $"“{Prompts[_step]}”";
            _statusText.Foreground = ThemeTokens.Current.SuccessText;
            _statusText.Text = "✓ 第 1 句已采集，请点击按钮继续朗读第 2 句。";
            _actionBtn.Content = $"开始朗读（第 {_step + 1} 句）";
            return;
        }

        // 两句均已采集完成，在后台线程执行本地 CAM++ 声纹特征提取
        _enrolling = true;
        _actionBtn.IsEnabled = false;
        _cancelBtn.IsEnabled = false;
        _statusText.Foreground = Muted;
        _statusText.Text = "正在本地提取 192 维不可逆声纹特征（不保存录音）…";

        var clipsSnapshot = _clips.ToList();
        Task.Run(() => _c.SpeakerGuard.Enroll(clipsSnapshot, _c.CurrentVad, _c.Denoiser))
            .ContinueWith(t => Dispatcher.BeginInvoke(() =>
            {
                _enrolling = false;
                _actionBtn.IsEnabled = true;
                _cancelBtn.IsEnabled = true;
                var res = t.IsFaulted
                    ? new SpeakerEnrollResult(false, "建档失败：" + t.Exception?.InnerException?.Message)
                    : t.Result;
                if (res.Ok)
                {
                    DialogResult = true;
                    Close();
                }
                else
                {
                    // 失败时复位回第 1 句，便于用户重试
                    _clips.Clear();
                    _step = 0;
                    _stepBadgeText.Text = $"第 1 / {Prompts.Length} 句";
                    _promptText.Text = $"“{Prompts[0]}”";
                    _statusText.Foreground = DangerBrush;
                    _statusText.Text = "⚠ " + res.Message;
                    _actionBtn.Content = "重新录制（第 1 句）";
                }
            }));
    }
}
