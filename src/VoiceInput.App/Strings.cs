namespace VoiceInput.App;

/// <summary>界面文案（集中放在这一个文件里，PRD 第 10 节约定 6）。</summary>
public static class Strings
{
    public const string AppName = "typeoffline";
    public const string AppNameShort = "语音输入";

    // ---- 浮窗（PRD 第 4 节） ----
    public const string Listening = "正在听";
    public const string Recognizing = "识别中";
    public const string Polishing = "整理中";
    public const string Copied = "已复制，可直接粘贴";
    public const string NoSpeech = "没听到声音";
    public const string SpeakerRejected = "未检测到本人语音";
    public const string SpeakerEnrollTitle = "只听我的声音 · 5 秒声纹建档 - " + AppName;
    public const string ContinuousListening = "连续输入中";
    public const string LoadingModel = "正在加载模型";
    public const string RecognitionFailed = "识别失败";
    public const string NoMicrophone = "未检测到麦克风";
    public const string MicPrivacyDenied = "请在 设置 → 隐私 → 麦克风 中允许桌面应用访问麦克风，或联系 IT";
    public const string MicOpenFailed = "麦克风无法打开，可能被其他程序占用";
    public const string MicDisconnected = "麦克风已断开";
    public const string ElevatedTarget = "目标程序以管理员身份运行，请手动粘贴";
    public const string InsertFailedCopied = "无法直接输入，已复制，可直接粘贴";
    public const string ModelMissing = "没有找到识别模型，请重新安装或联系 IT";
    public const string ModelLoadFailed = "模型加载失败，请查看日志或联系 IT";
    public const string Paused = "语音输入已暂停";

    // ---- 托盘（FR-30、FR-51） ----
    public const string TrayPause = "暂停";
    public const string TrayResume = "恢复";
    public const string TrayCopyRawDraft = "复制最近一次未润色原稿";
    public const string TrayQuickCorrect = "快速纠正刚说错的词…";
    public const string TrayReplacePronoun = "替换最近一句的 他/她/它";
    public const string RawDraftCopied = "已复制未润色原稿，按 Ctrl+V 粘贴";
    public const string RawDraftEmpty = "暂无可复制的原稿";
    public const string QuickCorrectTitle = "快速纠错与专词学习 - " + AppName;
    public const string TrayHotwords = "热词…";
    public const string TrayHistory = "历史记录…";
    public const string TraySettings = "设置…";
    public const string TrayAbout = "关于";
    public const string TrayExit = "退出";
    public const string TrayTipNormal = "语音输入：按住 {0} 说话";
    public const string TrayTipPaused = "语音输入：已暂停";
    public const string TrayTipLoading = "语音输入：正在加载模型…";
    public const string AlreadyRunning = "语音输入已经在运行，可在任务栏右下角的托盘图标中打开设置。";

    // ---- 设置页（FR-31） ----
    public const string SettingsTitle = "设置 - " + AppName;
    public const string SetHotkey = "快捷键";
    public const string SetMicrophone = "麦克风";
    public const string SetMicDefault = "系统默认设备";
    public const string SetKeepMicOpen = "程序运行期间保持麦克风打开（可减少开头吞字，不保存数据）";
    public const string SetModel = "识别模型";
    public const string SetModelAuto = "自动（按性能自检选择）";
    public const string SetThreads = "识别线程数";
    public const string SetThreadsAuto = "自动（{0}）";
    public const string SetCleanup = "整理强度";
    public const string CleanupRaw = "原样（只做热词替换）";
    public const string CleanupStandard = "标准（去语气词和重复）";
    public const string CleanupConcise = "精简（再去掉“那个、就是说”等）";
    public const string SetNumbers = "把日期、金额、百分比等转成阿拉伯数字";
    public const string SetSpace = "中文与英文、数字之间加空格";
    public const string SetTrailingPeriod = "去掉句末句号";
    public const string SetInsertMethod = "上屏方式";
    public const string InsertClipboard = "剪贴板粘贴（推荐）";
    public const string InsertTyping = "逐字输入";
    public const string SetPreview = "实时预览";
    public const string PreviewAuto = "自动（按电脑性能）";
    public const string PreviewOn = "开启";
    public const string PreviewOff = "关闭";
    public const string SetPolish = "轻度润色";
    public const string PolishAuto = "自动（按电脑性能）";
    public const string PolishOn = "开启";
    public const string PolishOff = "关闭";
    public const string SetPolishModel = "润色模型";
    public const string SetPolishModelAuto = "自动（按性能自检选择）";
    public const string PolishHint = "纯本地离线轻度整理口语冗余、同音/专词纠错与标点；极短句（≤4字）直出不增耗时，异常自动无感回退规则版。";
    public const string SetStartup = "开机自动启动";
    public const string SetHistory = "保存历史记录（最近 200 条，保存在本机）";
    public const string LockedByAdmin = "由管理员设置";
    public const string Save = "保存";
    public const string Cancel = "取消";
    public const string Close = "关闭";
    public const string RerunSelfTest = "重新运行性能自检";
    public const string SettingsSaved = "设置已保存";
    public const string HistoryOffConfirm = "关闭历史记录会立即删除已保存的全部记录，确定吗？";

    public static string HotkeyDisplay(string? key) => (key ?? "") switch
    {
        "" => "未设置快捷键",
        "RightCtrl" => "右 Ctrl",
        "RightAlt" => "右 Alt",
        "CapsLock" => "CapsLock（大写锁定）",
        "MouseX1" => "鼠标侧键（后退键 X1）",
        "MouseX2" => "鼠标侧键（前进键 X2）",
        var k => k,
    };

    public const string HotkeyHintFKey = "提示：F 键和鼠标侧键按下时，当前程序也会收到这个按键（例如浏览器的“后退”）。";

    // ---- 热词窗口 ----
    public const string HotwordsTitle = "热词 - " + AppName;
    public const string HotwordsEnterprise = "企业词库（只读，由管理员维护）";
    public const string HotwordsEnterpriseEmpty = "（未配置企业词库）";
    public const string HotwordsPersonal = "个人热词（一行一个，# 开头为注释）";
    public const string HotwordsRules = "替换规则（每行“原词 = 目标词”）";
    public const string HotwordsSaved = "热词已保存，立即生效";

    // ---- 历史记录（FR-34、FR-35） ----
    public const string HistoryTitle = "历史记录 - " + AppName;
    public const string HistoryDisabled = "历史记录未开启。可在“设置”中开启（默认关闭，开启后只保存在本机）。";
    public const string HistoryCopy = "复制";
    public const string HistoryEdit = "修改…";
    public const string HistoryClear = "清空全部";
    public const string HistoryClearConfirm = "确定清空全部历史记录吗？";
    public const string HistoryEditTitle = "修改识别结果";
    public const string HistoryAddHotword = "把“{0}”加入个人热词？";
    public const string HistoryAddedHotword = "已加入个人热词：{0}";
    public const string HistoryColTime = "时间";
    public const string HistoryColText = "内容";

    // ---- 关于（FR-43） ----
    public const string AboutTitle = "关于 - " + AppName;
    public const string AboutVersion = "版本";
    public const string AboutModel = "当前模型";
    public const string AboutThreads = "识别线程数";
    public const string AboutLastLatency = "上一次识别耗时";
    public const string AboutPreview = "实时预览";
    public const string AboutPolish = "轻度润色";
    public const string PolishStatusOff = "已关闭";
    public const string PolishStatusNotInstalled = "未安装润色模型";
    public const string AboutMemory = "当前内存（Private Bytes）";
    public const string AboutNone = "—";
    public const string AboutOffline = "本程序完全离线运行，不包含任何联网功能；默认不保存录音和识别文字。";
    public const string AboutLogs = "打开日志文件夹";

    // ---- 首次启动向导（FR-32） ----
    public const string WizardTitle = "欢迎使用 " + AppName;
    public const string WizardStep1 = "第 1 步：麦克风测试";
    public const string WizardStep1Desc = "请对着麦克风说几句话，下面的音量条应该随声音跳动。";
    public const string WizardStep2 = "第 2 步：性能自检";
    public const string WizardStep2Desc = "程序会用一段 10 秒的测试音频，测一下本机运行各识别模型的速度和内存，自动选择最合适的模型。大约需要几十秒。";
    public const string WizardStep3 = "第 3 步：怎么用";
    public const string WizardStep3Desc =
        "• 按住 {0} 说话，松开后文字出现在光标处。\n" +
        "• 快速连按两次 {0}：进入连续输入，再按一次结束。\n" +
        "• 录音中按 Esc：取消本次。\n" +
        "• 没有可输入的位置时，文字会放到剪贴板，可以直接粘贴。\n" +
        "• 托盘图标右键菜单里可以暂停、编辑热词、修改设置。";
    public const string WizardNext = "下一步";
    public const string WizardSkip = "跳过";
    public const string WizardFinish = "开始使用";
    public const string WizardStartTest = "开始自检";
    public const string WizardTesting = "正在自检：{0}…";
    public const string WizardTestDone = "自检完成，已选择：{0}";
    public const string WizardTestNoModel = "没有找到可用的识别模型。";
    public const string WizardMicNotFound = "没有检测到麦克风，可以稍后在设置中选择。";
    public const string SelfTestResultLine = "{0}：10 秒音频耗时 {1:F2} 秒，内存 {2:F0} MB{3}";
    public const string SelfTestFailedLine = "{0}：测试失败";
    public const string SelfTestOk = "（达标）";
    public const string SelfTestSlow = "（未达标）";
    public const string PreviewResultOn = "实时预览：已开启（{0}，实时率 {1:F2}）";
    public const string PreviewResultOff = "实时预览：本机性能不足，已关闭";
    public const string PreviewNoModel = "实时预览：未安装预览模型";
    public const string PolishResultOn = "轻度润色：已开启（{0}，40 字耗时 {1:F2} 秒，总内存 {2:F0} MB）";
    public const string PolishResultOnNoPreview = "轻度润色：已开启（{0}，40 字耗时 {1:F2} 秒，总内存 {2:F0} MB；已自动关闭实时预览释放内存）";
    public const string PolishResultOff = "轻度润色：本机性能或内存不足，已自动关闭（回退纯规则整理）";
    public const string PolishNoModel = "轻度润色：未安装润色模型";
}
