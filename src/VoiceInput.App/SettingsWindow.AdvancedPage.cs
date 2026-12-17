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

}
