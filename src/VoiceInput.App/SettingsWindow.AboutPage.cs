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
            try { Process.Start(new ProcessStartInfo("explorer.exe", _c.Paths.LogDir) { UseShellExecute = true }); }
            catch (Exception ex) { Log.Warn($"打开日志目录失败: {ex.GetType().Name}"); }
        });
        logBtn.Margin = new Thickness(0);
        actions.Children.Add(logBtn);
        privStack.Children.Add(actions);
        page.Children.Add(Card(privStack));

        return page;
    }

}
