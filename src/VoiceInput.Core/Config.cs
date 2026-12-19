using System.Reflection;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace VoiceInput.Core;

/// <summary>v2.2.0 三档拾音抗干扰模式。</summary>
public enum NoiseSuppressionProfile
{
    /// <summary>安静环境（高灵敏）：保留极轻声兜底，适合独处/书房低声口述。</summary>
    Quiet,
    /// <summary>标准办公（默认推荐）：GTCRN 神经降噪 + 禁用嘈杂 4× 放大 + 远场低能量门控，兼顾静默零误触与自然音量。</summary>
    Office,
    /// <summary>强抗干扰（近场模式）：更高近场能量门限与严格 VAD 阈值，专治高噪开放式大开间。</summary>
    Strong,
}

/// <summary>用户配置（PRD 附录 B.3）。字段名与 config.json 一致。</summary>
public sealed class AppConfig
{
    public string Hotkey { get; set; } = "F1";
    /// <summary>R-02 / v1.9.0 免按模式独立快捷键（按一次开始，再按一次结束；默认右 Ctrl，空字符串表示未单独绑定）。</summary>
    public string ToggleHotkey { get; set; } = "RightCtrl";
    /// <summary>R-02 未设置独立免按快捷键时，是否允许双击长按快捷键进入免按模式。</summary>
    public bool DoubleTapForToggle { get; set; } = true;
    /// <summary>v1.7.0 G-02 快速复制最近一次未润色原稿快捷键（零键盘钩子轮询；空字符串表示仅使用托盘右键）。</summary>
    public string RawDraftHotkey { get; set; } = "Ctrl+Alt+Z";
    public string Microphone { get; set; } = "default";
    /// <summary>v1.7.0 G-03 音频前级预处理（60Hz 高通去低频底噪 + GTCRN 神经降噪 + 自适应门控），默认开启。</summary>
    public bool AudioPreprocessEnabled { get; set; } = true;
    /// <summary>v2.2.0 拾音抗干扰策略：quiet（安静高灵敏）/ office（默认推荐：标准办公）/ strong（强抗干扰近场）。</summary>
    public string NoiseSuppressionMode { get; set; } = "office";
    /// <summary>v2.2.0 只听我的声音（本机 CAM++ 声纹门控，默认关闭不强制；开启后需 5 秒本地建档，仅存不可逆向量）。</summary>
    public bool SpeakerLockEnabled { get; set; } = false;
    /// <summary>v2.2.0 本机声纹门控余弦相似度阈值（默认 0.42，范围 0.25–0.75）。</summary>
    public double SpeakerLockThreshold { get; set; } = 0.42;
    public string Model { get; set; } = "auto";
    /// <summary>v1.7.0 G-01 识别语言模式：zh（默认，中文及中英混合，防短句误判粤/日/韩语）/ auto（多语种自动检测）。</summary>
    public string RecognitionLanguage { get; set; } = "zh";
    public List<string> ModelPriority { get; set; } = new() { "qwen3-asr-0.6b", "sensevoice-small", "zipformer-ctc-zh" };
    /// <summary>识别线程数；0 或缺省表示自动 = min(物理核心数, 4)（FR-12）。</summary>
    public int NumThreads { get; set; } = 0;
    public string CleanupLevel { get; set; } = "standard";
    public bool ConvertNumbers { get; set; } = true;
    /// <summary>v1.6.0 T1-2 手机号与身份证按习惯空格分段（默认 false，连写方便直贴表单）。</summary>
    public bool FormatNumberGroups { get; set; } = false;
    /// <summary>v1.6.0 T1-2 高频办公/金融英文缩写词边界大小写规范（默认 true）。</summary>
    public bool NormalizeEnglishCase { get; set; } = true;
    public bool SpaceBetweenCjkAndLatin { get; set; } = false;
    /// <summary>FR-18 兼容字段（与 punctuationMode = "no_trailing" 双向同步）。</summary>
    public bool RemoveTrailingPeriod { get; set; } = false;
    /// <summary>v1.6.0 T1-1 三档场景化标点模式：full / no_trailing / space_instead。</summary>
    public string PunctuationMode { get; set; } = "full";
    /// <summary>v1.6.0 T1-3 长口述分段方式：compact（紧凑连写）/ auto（智能自动分段）。</summary>
    public string ParagraphMode { get; set; } = "compact";
    public string InsertMethod { get; set; } = "clipboard";
    public Dictionary<string, string> InsertMethodByProcess { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public double FuzzyThreshold { get; set; } = 0.85;
    public bool KeepMicOpen { get; set; } = false;
    public string PreviewEnabled { get; set; } = "auto";
    /// <summary>v2.1.1 免按模式流式实时上屏模式：off（默认推荐：说完统一上屏，抗噪与整句语义最稳）/ segment（意群分段零回删直出）/ dual（双轨极速流式，适合安静中文长文）。</summary>
    public string StreamingInputMode { get; set; } = "off";
    /// <summary>FR-45 M2 离线本地轻度润色开关：auto / on / off。</summary>
    public string PolishEnabled { get; set; } = "auto";
    /// <summary>FR-45 本地 GGUF 润色模型 ID 或文件名，auto 表示按自检选择。</summary>
    public string PolishModel { get; set; } = "auto";
    /// <summary>FR-46 短句直出阈值（有效汉字数 ≤ 此值且无自纠信号/密集口头禅时跳过润色；v1.3.0 默认 4 字以覆盖中短句同音纠错）。</summary>
    public int PolishShortTextThreshold { get; set; } = 4;
    /// <summary>FR-48 单次轻度润色超时熔断时间（毫秒）。</summary>
    public int PolishTimeoutMs { get; set; } = 4000;
    /// <summary>FR-46 查找式投机解码（Prompt Lookup Decoding）开关，默认开启。</summary>
    public bool PolishLookupDecoding { get; set; } = true;
    /// <summary>v2.4.0 本地语义模型 Vulkan GPU/核显加速策略：auto（自动安全探测并静默降级）/ on（优先启用）/ off（纯 CPU）。</summary>
    public string GpuAcceleration { get; set; } = "auto";
    public bool HistoryEnabled { get; set; } = false;
    /// <summary>边说边识别：说话时遇到停顿就先把已说完的部分定稿，松开后只识别剩下的一小段。可由策略关闭。</summary>
    public bool IncrementalRecognition { get; set; } = true;
    /// <summary>读取光标前已有的文字作为识别上下文（只在内存中使用，不保存）。可由策略关闭。</summary>
    public bool ContextFromCursor { get; set; } = true;
    /// <summary>v1.4.0 是否启用随包内置的默认行业热词（lexicon\default_hotwords.txt）。</summary>
    public bool BuiltinLexiconEnabled { get; set; } = true;
    /// <summary>R-04 纯本地个人专词记忆（默认开启；仅记专词词频不记整句，关闭即删除本地文件，可由策略锁定）。</summary>
    public bool LocalLearningEnabled { get; set; } = true;
    /// <summary>R-05 动态近音候选专词注入本地 1.5B 纠错模型开关（默认开启）。</summary>
    public bool DynamicCandidateInjection { get; set; } = true;
    public bool StartWithWindows { get; set; } = true;

    // ---- 以下由程序写入（FR-14 / FR-37 / FR-50 自检结果、首次启动向导） ----
    /// <summary>自检选出的模型 ID（model = auto 时使用）。</summary>
    public string? AutoModel { get; set; }
    /// <summary>自检判断本机能否开启实时预览（previewEnabled = auto 时使用）。</summary>
    public bool? AutoPreview { get; set; }
    /// <summary>自检选出的预览模型 ID。</summary>
    public string? AutoPreviewModel { get; set; }
    /// <summary>FR-50 自检判断本机能否开启轻度润色（polishEnabled = auto 时使用）。</summary>
    public bool? AutoPolish { get; set; }
    /// <summary>FR-50 自检选出的轻度润色模型 ID。</summary>
    public string? AutoPolishModel { get; set; }
    public List<PreviewTestRecord>? PreviewTestResults { get; set; }
    public List<SelfTestRecord>? SelfTestResults { get; set; }
    public List<PolishTestRecord>? PolishTestResults { get; set; }
    public bool WizardCompleted { get; set; } = false;
    /// <summary>v2.3.0 配置架构版本号（用于老版本升级一次性迁移，如将 v2.1.0 残留的 dual 流式迁回整段语义优化模式）。</summary>
    public int ConfigSchemaVersion { get; set; } = CurrentConfigSchemaVersion;

    public const int CurrentConfigSchemaVersion = 230;

    public static readonly string[] HotkeyValues =
        { "RightCtrl", "RightAlt", "CapsLock", "F1", "F2", "F3", "F4", "F5", "F6", "F7", "F8", "F9", "F10", "F11", "F12", "MouseX1", "MouseX2" };
    public static readonly string[] RawDraftHotkeyValues = { "", "Ctrl+Alt+Z", "Ctrl+Shift+Z", "Ctrl+Shift+Backspace" };
    public static readonly string[] LanguageValues = { "zh", "auto" };
    public static readonly string[] CleanupValues = { "raw", "standard", "concise" };
    public static readonly string[] PunctuationValues = { "full", "no_trailing", "space_instead", "scene_auto" };
    public static readonly string[] ParagraphValues = { "compact", "auto" };
    public static readonly string[] InsertValues = { "clipboard", "typing" };
    public static readonly string[] PreviewValues = { "auto", "on", "off" };
    public static readonly string[] StreamingInputValues = { "dual", "segment", "off" };
    public static readonly string[] NoiseSuppressionValues = { "quiet", "office", "strong" };
    public static readonly string[] PolishValues = { "auto", "on", "off" };
    public static readonly string[] GpuAccelerationValues = { "auto", "on", "off" };

    public AppConfig Clone() => JsonSerializer.Deserialize<AppConfig>(JsonSerializer.Serialize(this, ConfigService.JsonOptions), ConfigService.JsonOptions)!;

    public int EffectiveThreads => NumThreads > 0 ? Math.Min(NumThreads, Environment.ProcessorCount) : Hardware.DefaultThreads;

    /// <summary>v2.3.0 1.5B 本地轻度润色生效线程数（自动模式下与 ASR 4 线程解耦，4C8T 办公本取 6 线程立降 22% 延迟）。</summary>
    public int EffectivePolishThreads => NumThreads > 0 ? Math.Min(NumThreads, Environment.ProcessorCount) : Hardware.DefaultPolishThreads;

    public Text.CleanupLevel EffectiveCleanup => CleanupLevel switch
    {
        "raw" => Text.CleanupLevel.Raw,
        "concise" => Text.CleanupLevel.Concise,
        _ => Text.CleanupLevel.Standard,
    };

    public Text.PunctuationMode EffectivePunctuationMode => PunctuationMode switch
    {
        "no_trailing" => Text.PunctuationMode.NoTrailing,
        "space_instead" => Text.PunctuationMode.SpaceInstead,
        "scene_auto" => Text.PunctuationMode.SceneAuto,
        _ => Text.PunctuationMode.Full,
    };

    public Text.ParagraphMode EffectiveParagraphMode =>
        ParagraphMode == "auto" ? Text.ParagraphMode.Auto : Text.ParagraphMode.Compact;

    public StreamingInputMode EffectiveStreamingInputMode => StreamingInputMode switch
    {
        "dual" => Core.StreamingInputMode.Dual,
        "segment" => Core.StreamingInputMode.Segment,
        _ => Core.StreamingInputMode.Off,
    };

    public NoiseSuppressionProfile EffectiveNoiseSuppressionMode => NoiseSuppressionMode switch
    {
        "quiet" => NoiseSuppressionProfile.Quiet,
        "strong" => NoiseSuppressionProfile.Strong,
        _ => NoiseSuppressionProfile.Office,
    };

    /// <summary>规范化按进程上屏规则中的进程名（去空白、校验合法文件名并统一补 .exe；非法返回 null）。</summary>
    public static string? NormalizeProcessName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim();
        if (s.IndexOfAny(new[] { '/', '\\', ':', '*', '?', '"', '<', '>', '|' }) >= 0) return null;
        if (s.Any(char.IsControl)) return null;
        if (!s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) s += ".exe";
        if (s.Length <= 4 || s.StartsWith('.')) return null;
        return s;
    }

    /// <summary>按进程名取上屏方式（FR-27 insertMethodByProcess）。</summary>
    public string InsertMethodFor(string? processName)
    {
        if (!string.IsNullOrEmpty(processName))
        {
            var exe = processName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? processName : processName + ".exe";
            if (InsertMethodByProcess.TryGetValue(exe, out var m) && InsertValues.Contains(m)) return m;
        }
        return InsertMethod;
    }
}

public sealed class SelfTestRecord
{
    public string ModelId { get; set; } = "";
    public double Seconds { get; set; }
    public double PeakMemoryMb { get; set; }
    public double LoadSeconds { get; set; }
    public bool Ok { get; set; }
    public string? Error { get; set; }
}

/// <summary>管理员策略（PRD 附录 B.4）。</summary>
public sealed class PolicyConfig
{
    public List<string> Locked { get; set; } = new();
    public JsonObject Values { get; set; } = new();
    public string? EnterpriseLexiconPath { get; set; }
    public string? EnterpriseRulesPath { get; set; }
    public int LexiconSyncMinutes { get; set; } = 10;
}

/// <summary>单次配置宽容加载的结果及被回退/修正的字段诊断列表。</summary>
public sealed record ConfigLoadResult(AppConfig Config, IReadOnlyList<string> CorrectedFields);

/// <summary>
/// 配置读写（FR-38）。优先级：策略 &gt; 用户设置 &gt; 默认值。
/// 配置文件损坏或缺字段时用默认值，并写日志。
/// </summary>
public sealed class ConfigService
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly Lazy<Dictionary<string, PropertyInfo>> LazyWritableProperties = new(() =>
    {
        var map = new Dictionary<string, PropertyInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in typeof(AppConfig).GetProperties(BindingFlags.Instance | BindingFlags.Public))
        {
            if (!p.CanRead || !p.CanWrite || p.SetMethod?.IsPublic != true) continue;
            if (p.GetCustomAttribute<JsonIgnoreAttribute>() != null) continue;
            var jsonName = JsonNamingPolicy.CamelCase.ConvertName(p.Name);
            map[jsonName] = p;
        }
        return map;
    });

    private readonly AppPaths _paths;
    public PolicyConfig Policy { get; private set; } = new();
    /// <summary>用户自己的设置（未叠加策略），保存时写这个。</summary>
    public AppConfig User { get; private set; } = new();
    /// <summary>生效配置 = 默认值 ← 用户设置 ← 策略。</summary>
    public AppConfig Effective { get; private set; } = new();

    public event Action? Changed;

    public ConfigService(AppPaths paths) => _paths = paths;

    public bool IsLocked(string key) => Policy.Locked.Any(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));

    public void Load()
    {
        Policy = LoadPolicy(_paths.PolicyFile);
        User = LoadUser(_paths.ConfigFile);
        Effective = Merge(User, Policy);
    }

    private static readonly Lazy<HashSet<string>> LazyKnownConfigKeys = new(() =>
        new HashSet<string>(LazyWritableProperties.Value.Keys, StringComparer.OrdinalIgnoreCase));

    /// <summary>所有合法的 AppConfig JSON 字段名集合（大小写不敏感），用于校验企业 policy.json 防静默拼写错误。</summary>
    public static IReadOnlySet<string> KnownConfigKeys => LazyKnownConfigKeys.Value;

    /// <summary>校验管理员策略文件中的 locked 与 values 键名，返回所有未知/拼错键的诊断列表。</summary>
    public static IReadOnlyList<string> ValidatePolicy(PolicyConfig policy)
    {
        var warnings = new List<string>();
        var known = KnownConfigKeys;
        foreach (var k in policy.Locked)
        {
            if (string.IsNullOrWhiteSpace(k) || !known.Contains(k))
                warnings.Add($"policy.locked 包含未知配置键: '{k}'");
        }
        foreach (var kv in policy.Values)
        {
            if (!known.Contains(kv.Key))
                warnings.Add($"policy.values 包含未知配置键: '{kv.Key}'");
        }
        return warnings;
    }

    public static PolicyConfig LoadPolicy(string file)
    {
        if (!File.Exists(file)) return new PolicyConfig();
        try
        {
            var p = JsonSerializer.Deserialize<PolicyConfig>(File.ReadAllText(file), JsonOptions) ?? new PolicyConfig();
            p.Locked ??= new();
            p.Values ??= new();
            if (p.LexiconSyncMinutes <= 0) p.LexiconSyncMinutes = 10;
            foreach (var warn in ValidatePolicy(p))
                Log.Warn($"策略配置诊断: {warn}");
            return p;
        }
        catch (Exception e)
        {
            Log.Warn($"策略文件无法解析，忽略: {e.GetType().Name}: {e.Message}");
            return new PolicyConfig();
        }
    }

    public static AppConfig LoadUser(string file)
    {
        if (!File.Exists(file)) return new AppConfig();
        try
        {
            var node = JsonNode.Parse(File.ReadAllText(file), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject;
            if (node == null) throw new JsonException("根节点不是对象");
            return FromJsonLenient(node);
        }
        catch (Exception e)
        {
            Log.Warn($"用户配置损坏，使用默认值: {e.GetType().Name}: {e.Message}");
            return new AppConfig();
        }
    }

    /// <summary>逐字段读取：某个字段类型错误或取值非法时只让这个字段回退默认值。</summary>
    public static AppConfig FromJsonLenient(JsonObject node) => FromJsonLenientDetailed(node).Config;

    /// <summary>单遍逐字段宽容反序列化，同时返回被修正/回退的字段诊断清单（O(N) 避免整对象重复反序列化）。</summary>
    public static ConfigLoadResult FromJsonLenientDetailed(JsonObject node)
    {
        var cfg = new AppConfig();
        var corrected = new List<string>();
        var props = LazyWritableProperties.Value;

        bool hasPunctuationMode = false;
        bool hasRemoveTrailingPeriod = false;
        bool hasSchemaVersion = false;

        foreach (var kv in node)
        {
            if (string.Equals(kv.Key, "punctuationMode", StringComparison.OrdinalIgnoreCase)) hasPunctuationMode = true;
            else if (string.Equals(kv.Key, "removeTrailingPeriod", StringComparison.OrdinalIgnoreCase)) hasRemoveTrailingPeriod = true;
            else if (string.Equals(kv.Key, "configSchemaVersion", StringComparison.OrdinalIgnoreCase)) hasSchemaVersion = true;

            if (!props.TryGetValue(kv.Key, out var prop))
                continue;

            try
            {
                if (kv.Value == null)
                {
                    if (prop.PropertyType.IsValueType && Nullable.GetUnderlyingType(prop.PropertyType) == null)
                        throw new JsonException("非可空值类型不能为 null");
                    prop.SetValue(cfg, null);
                }
                else
                {
                    var val = kv.Value.Deserialize(prop.PropertyType, JsonOptions);
                    if (val == null && prop.PropertyType.IsValueType && Nullable.GetUnderlyingType(prop.PropertyType) == null)
                        throw new JsonException("非可空值类型不能为 null");
                    prop.SetValue(cfg, val);
                }
            }
            catch (Exception e)
            {
                corrected.Add(kv.Key);
                Log.Warn($"配置字段 {kv.Key} 无效，使用默认值: {e.GetType().Name}");
            }
        }

        ApplyLegacyMigrations(cfg, hasPunctuationMode, hasRemoveTrailingPeriod, hasSchemaVersion);
        Validate(cfg, corrected);
        // 统一单点派生兼容字段，避免新旧字段漂移
        cfg.RemoveTrailingPeriod = cfg.PunctuationMode == "no_trailing";
        return new ConfigLoadResult(cfg, corrected);
    }

    private static void ApplyLegacyMigrations(AppConfig cfg, bool hasPunctuationMode, bool hasRemoveTrailingPeriod, bool hasSchemaVersion)
    {
        // v1.6.0 向下兼容：旧版 config.json / policy.json 仅配置 removeTrailingPeriod 时单点迁入 punctuationMode
        if (!hasPunctuationMode && hasRemoveTrailingPeriod)
        {
            if (cfg.RemoveTrailingPeriod)
                cfg.PunctuationMode = "no_trailing";
            else if (string.Equals(cfg.PunctuationMode, "no_trailing", StringComparison.OrdinalIgnoreCase))
                cfg.PunctuationMode = "full";
        }

        // v2.3.0 升级迁移：若老版本（v2.1.0/v2.2.0 升级且无 configSchemaVersion 或 <230）残留 dual 流式配置，
        // 仅当存在 wizardCompleted=true 的历史用户配置（排除单元测试构造的最小 JSON）且为旧版默认 dual 时自动迁回整段语义优化模式
        if ((!hasSchemaVersion || cfg.ConfigSchemaVersion < AppConfig.CurrentConfigSchemaVersion) &&
            cfg.WizardCompleted &&
            string.Equals(cfg.StreamingInputMode, "dual", StringComparison.OrdinalIgnoreCase))
        {
            Log.Info("v2.3.0 配置迁移：检测到旧版残留 dual 碎片流式配置，已自动切换为整段极速语义优化模式（off）");
            cfg.StreamingInputMode = "off";
        }
        cfg.ConfigSchemaVersion = AppConfig.CurrentConfigSchemaVersion;
    }

    private static string NormalizeOption(string fieldName, string? current, string[] allowed, string fallback, List<string>? corrected)
    {
        if (current != null && allowed.Contains(current))
            return current;
        corrected?.Add(fieldName);
        Log.Warn($"{fieldName} 取值无效，使用默认值");
        return fallback;
    }

    public static void Validate(AppConfig c) => Validate(c, corrected: null);

    private static void Validate(AppConfig c, List<string>? corrected)
    {
        var d = new AppConfig();
        c.Hotkey ??= d.Hotkey;
        c.ToggleHotkey ??= "";
        if (c.ToggleHotkey.Length > 0 && !AppConfig.HotkeyValues.Contains(c.ToggleHotkey))
        {
            corrected?.Add("toggleHotkey");
            Log.Warn("toggleHotkey 取值无效，已重置为空");
            c.ToggleHotkey = "";
        }
        if (c.Hotkey.Length > 0 && !AppConfig.HotkeyValues.Contains(c.Hotkey))
        {
            corrected?.Add("hotkey");
            Log.Warn("hotkey 取值无效，使用默认值");
            c.Hotkey = d.Hotkey;
        }
        // 至少保留一种触发模式可用；且长按与免按不能绑同一个键
        if (c.Hotkey.Length == 0 && c.ToggleHotkey.Length == 0)
            c.Hotkey = d.Hotkey;
        if (c.Hotkey.Length > 0 && string.Equals(c.Hotkey, c.ToggleHotkey, StringComparison.OrdinalIgnoreCase))
            c.ToggleHotkey = "";

        c.CleanupLevel = NormalizeOption("cleanupLevel", c.CleanupLevel, AppConfig.CleanupValues, d.CleanupLevel, corrected);
        c.PunctuationMode = NormalizeOption("punctuationMode", c.PunctuationMode, AppConfig.PunctuationValues, d.PunctuationMode, corrected);
        c.ParagraphMode = NormalizeOption("paragraphMode", c.ParagraphMode, AppConfig.ParagraphValues, d.ParagraphMode, corrected);
        c.RecognitionLanguage = NormalizeOption("recognitionLanguage", c.RecognitionLanguage, AppConfig.LanguageValues, d.RecognitionLanguage, corrected);
        c.RawDraftHotkey = NormalizeOption("rawDraftHotkey", c.RawDraftHotkey ?? d.RawDraftHotkey, AppConfig.RawDraftHotkeyValues, d.RawDraftHotkey, corrected);
        c.InsertMethod = NormalizeOption("insertMethod", c.InsertMethod, AppConfig.InsertValues, d.InsertMethod, corrected);
        c.PreviewEnabled = NormalizeOption("previewEnabled", c.PreviewEnabled, AppConfig.PreviewValues, d.PreviewEnabled, corrected);
        c.StreamingInputMode = NormalizeOption("streamingInputMode", c.StreamingInputMode, AppConfig.StreamingInputValues, d.StreamingInputMode, corrected);
        c.NoiseSuppressionMode = NormalizeOption("noiseSuppressionMode", c.NoiseSuppressionMode, AppConfig.NoiseSuppressionValues, d.NoiseSuppressionMode, corrected);
        c.PolishEnabled = NormalizeOption("polishEnabled", c.PolishEnabled, AppConfig.PolishValues, d.PolishEnabled, corrected);
        c.GpuAcceleration = NormalizeOption("gpuAcceleration", c.GpuAcceleration, AppConfig.GpuAccelerationValues, d.GpuAcceleration, corrected);

        if (c.SpeakerLockThreshold is < 0.25 or > 0.75 || double.IsNaN(c.SpeakerLockThreshold)) { corrected?.Add("speakerLockThreshold"); Log.Warn("speakerLockThreshold 超出范围，使用默认值"); c.SpeakerLockThreshold = d.SpeakerLockThreshold; }
        if (string.IsNullOrWhiteSpace(c.PolishModel)) c.PolishModel = "auto";
        if (c.PolishShortTextThreshold < 0 || c.PolishShortTextThreshold > 100) { corrected?.Add("polishShortTextThreshold"); Log.Warn("polishShortTextThreshold 超出范围，使用默认值"); c.PolishShortTextThreshold = d.PolishShortTextThreshold; }
        if (c.PolishTimeoutMs < 500 || c.PolishTimeoutMs > 30000) { corrected?.Add("polishTimeoutMs"); Log.Warn("polishTimeoutMs 超出范围，使用默认值"); c.PolishTimeoutMs = d.PolishTimeoutMs; }
        if (c.FuzzyThreshold is < 0.5 or > 1.0 || double.IsNaN(c.FuzzyThreshold)) { corrected?.Add("fuzzyThreshold"); Log.Warn("fuzzyThreshold 超出范围，使用默认值"); c.FuzzyThreshold = d.FuzzyThreshold; }
        if (c.NumThreads < 0 || c.NumThreads > 64) { corrected?.Add("numThreads"); c.NumThreads = 0; }
        if (string.IsNullOrWhiteSpace(c.Model)) c.Model = "auto";
        if (string.IsNullOrWhiteSpace(c.Microphone)) c.Microphone = "default";
        c.ModelPriority ??= d.ModelPriority;
        if (c.ModelPriority.Count == 0) c.ModelPriority = d.ModelPriority;
        var cleanByProc = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (c.InsertMethodByProcess != null)
        {
            foreach (var kv in c.InsertMethodByProcess)
            {
                var norm = AppConfig.NormalizeProcessName(kv.Key);
                if (norm != null && AppConfig.InsertValues.Contains(kv.Value))
                    cleanByProc[norm] = kv.Value;
            }
        }
        c.InsertMethodByProcess = cleanByProc;
    }

    /// <summary>策略 &gt; 用户设置 &gt; 默认值。</summary>
    public static AppConfig Merge(AppConfig user, PolicyConfig policy)
    {
        var node = JsonSerializer.SerializeToNode(user, JsonOptions)!.AsObject();
        bool policySetsPunct = policy.Values.Any(kv => string.Equals(kv.Key, "punctuationMode", StringComparison.OrdinalIgnoreCase));
        bool policySetsLegacyNoPeriod = policy.Values.Any(kv => string.Equals(kv.Key, "removeTrailingPeriod", StringComparison.OrdinalIgnoreCase));
        foreach (var kv in policy.Values)
        {
            var key = node.Select(d => d.Key).FirstOrDefault(k => string.Equals(k, kv.Key, StringComparison.OrdinalIgnoreCase)) ?? kv.Key;
            node[key] = kv.Value?.DeepClone();
        }
        // 若策略仅覆盖旧字段 removeTrailingPeriod 而未覆盖 punctuationMode，仅在需要迁入/取消 no_trailing 时交由单点迁移处理
        if (!policySetsPunct && policySetsLegacyNoPeriod)
        {
            var legacyKey = policy.Values.First(kv => string.Equals(kv.Key, "removeTrailingPeriod", StringComparison.OrdinalIgnoreCase)).Key;
            var punctKey = node.Select(d => d.Key).FirstOrDefault(k => string.Equals(k, "punctuationMode", StringComparison.OrdinalIgnoreCase));
            if (punctKey != null && policy.Values[legacyKey] is JsonValue jv && jv.TryGetValue<bool>(out var legacyNoPeriod))
            {
                if (legacyNoPeriod || string.Equals(node[punctKey]?.GetValue<string>(), "no_trailing", StringComparison.OrdinalIgnoreCase))
                    node.Remove(punctKey);
            }
        }
        return FromJsonLenient(node);
    }

    /// <summary>保存用户设置；被策略锁定的字段不会写入用户值（保持原值）。</summary>
    public void Save(AppConfig newUser)
    {
        var prev = User;
        var node = JsonSerializer.SerializeToNode(newUser, JsonOptions)!.AsObject();
        var prevNode = JsonSerializer.SerializeToNode(prev, JsonOptions)!.AsObject();
        foreach (var key in Policy.Locked)
        {
            var k = node.Select(d => d.Key).FirstOrDefault(x => string.Equals(x, key, StringComparison.OrdinalIgnoreCase));
            if (k != null) node[k] = prevNode[k]?.DeepClone();
        }
        User = FromJsonLenient(node);
        Effective = Merge(User, Policy);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_paths.ConfigFile)!);
            var tmp = _paths.ConfigFile + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(User, JsonOptions));
            File.Move(tmp, _paths.ConfigFile, overwrite: true);
        }
        catch (Exception e)
        {
            Log.Error("保存配置失败", e);
        }
        Changed?.Invoke();
    }

    /// <summary>修改并保存（便捷方法）。</summary>
    public void Update(Action<AppConfig> change)
    {
        var u = User.Clone();
        change(u);
        Save(u);
    }
}
