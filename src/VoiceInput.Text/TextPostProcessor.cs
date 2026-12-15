using System.Text;

namespace VoiceInput.Text;

/// <summary>前台应用场景分类（用于智能场景标点与语境增强，仅基于进程名，零隐私外泄）。</summary>
public enum InputScene
{
    General,
    Chat,
    Document,
    Mail,
    Spreadsheet,
    Code,
}

/// <summary>场景化标点模式（v1.6.0 T1-1 + v2.0.0 智能场景自适应，兼容 FR-18）。</summary>
public enum PunctuationMode
{
    /// <summary>保留全量标点（默认，适合公文、正文、会议纪要）。</summary>
    Full,
    /// <summary>句末不加标点（去除句末句号/问号/感叹号等，适合聊天、搜索输入）。</summary>
    NoTrailing,
    /// <summary>空格代替标点（将顿挫标点转为空格并保护小数点/时间/版本号/邮箱/路径，适合填表格与表单）。</summary>
    SpaceInstead,
    /// <summary>v2.0.0 智能场景自适应（聊天省句末句号、文档/邮件全标点、表格空格分隔）。</summary>
    SceneAuto,
}

/// <summary>文本整理选项（FR-15–FR-18 + v1.6.0 T1-1/T1-2/T1-3）。</summary>
public sealed record PostProcessOptions
{
    public CleanupLevel Cleanup { get; init; } = CleanupLevel.Standard;
    public bool ConvertNumbers { get; init; } = true;
    /// <summary>v1.6.0 T1-2 手机号/身份证按习惯空格分段（默认 false，连写方便直贴表单）。</summary>
    public bool FormatNumberGroups { get; init; } = false;
    /// <summary>v1.6.0 T1-2 高频办公/金融英文缩写词边界大小写规范（默认 true）。</summary>
    public bool NormalizeEnglishCase { get; init; } = true;
    public bool SpaceBetweenCjkAndLatin { get; init; } = false;
    /// <summary>FR-18 兼容字段（仅在 Punctuation 为 Full 时生效，只去句末句号）。</summary>
    public bool RemoveTrailingPeriod { get; init; } = false;
    /// <summary>v1.6.0 T1-1 三档场景化标点模式。</summary>
    public PunctuationMode Punctuation { get; init; } = PunctuationMode.Full;
    /// <summary>v1.6.0 T1-3 长口述分段模式（紧凑连写 / 智能自动分段）。</summary>
    public ParagraphMode Paragraph { get; init; } = ParagraphMode.Compact;
    public double FuzzyThreshold { get; init; } = 0.85;
}

/// <summary>
/// 处理管线第 5–6 步（PRD 6.3）：拼音模糊替换 → 替换规则 → 文本整理（语气词、重复、数字、英文规范、智能分段、标点）。
/// 不可变；热词变化时重新构造即可。
/// </summary>
public sealed class TextPostProcessor
{
    private readonly Lexicon _lexicon;
    private readonly HotwordCorrector _corrector;
    public PostProcessOptions Options { get; }

    /// <summary>合并后的热词列表（企业在前），用于传给支持热词的模型（FR-22）。</summary>
    public IReadOnlyList<string> Hotwords => _lexicon.Hotwords;

    public Lexicon Lexicon => _lexicon;

    public TextPostProcessor(Lexicon lexicon, PostProcessOptions options)
    {
        _lexicon = lexicon;
        Options = options;
        _corrector = new HotwordCorrector(lexicon.Hotwords, options.FuzzyThreshold);
    }

    /// <summary>仅执行热词模糊纠偏与强制替换规则（保留原口语冗余与自纠词，供本地 LLM 润色前预处理以防模型把未知专词改偏）。</summary>
    public string ApplyLexiconOnly(string raw, List<HotwordReplacement>? replacements = null)
    {
        var s = (raw ?? "").Trim();
        if (s.Length == 0) return s;
        s = _corrector.Correct(s, replacements);
        s = _lexicon.ApplyRules(s);
        return s;
    }

    /// <summary>
    /// v1.7.0 G-01 核心整理（热词纠偏 → 替换规则 → 语气词/口吃清理 → 数字/编号 ITN → 英文缩写大小写规范），
    /// 暂保留标准标点与单行结构，供多段拼接与护栏校验后再统一执行 <see cref="FinalizeFormatting"/>。
    /// </summary>
    public string ProcessCore(string raw, List<HotwordReplacement>? replacements = null)
    {
        var s = (raw ?? "").Trim();
        if (s.Length == 0) return s;
        s = _corrector.Correct(s, replacements);           // FR-23
        s = _lexicon.ApplyRules(s);                         // FR-20 替换规则
        if (Options.Cleanup == CleanupLevel.Raw) return s;  // 原样：只做热词替换
        s = TextCleaner.Clean(s, Options.Cleanup);          // FR-15
        s = SemanticPunctuationRepair.Repair(s);            // v2.0.0 语义停顿错断句修复
        if (Options.ConvertNumbers) s = ChineseNumber.Normalize(s, Options.FormatNumberGroups); // FR-16 + T1-2
        if (Options.NormalizeEnglishCase) s = EnglishCaseNormalizer.Normalize(s); // T1-2
        return s;
    }

    /// <summary>
    /// v1.7.0 G-01 / v2.0.0 最终版式收口（智能自动分段 → 中英数字加空格 → 场景化标点策略）。
    /// 在长口述全部段落拼接完成并通过护栏后统一调用，确保跨段分段与标点策略 100% 一致。
    /// </summary>
    public string FinalizeFormatting(string text, InputScene scene = InputScene.General)
    {
        var s = (text ?? "").Trim();
        if (s.Length == 0 || Options.Cleanup == CleanupLevel.Raw) return s;
        var effectivePunct = ResolveEffectivePunctuation(Options, scene);
        // v2.4.0：表格单元格与代码编辑器场景跳过自动分段换行，防止破坏单元格提交或代码缩进
        if (Options.Paragraph == ParagraphMode.Auto &&
            effectivePunct != PunctuationMode.SpaceInstead &&
            scene is not (InputScene.Spreadsheet or InputScene.Code))
            s = ParagraphFormatter.Format(s, ParagraphMode.Auto); // T1-3 + v2.4.0
        if (Options.SpaceBetweenCjkAndLatin) s = AddCjkLatinSpaces(s); // FR-17
        s = ApplyPunctuationMode(s, Options, scene);        // FR-18 + T1-1 + v2.0.0
        return s;
    }

    public string Process(string raw, List<HotwordReplacement>? replacements = null, InputScene scene = InputScene.General)
    {
        var core = ProcessCore(raw, replacements);
        return FinalizeFormatting(core, scene);
    }

    /// <summary>FR-17 中文与英文、数字之间加空格。</summary>
    public static string AddCjkLatinSpaces(string s)
    {
        var sb = new StringBuilder(s.Length + 8);
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (sb.Length > 0)
            {
                char p = sb[^1];
                if ((CharUtil.IsCjk(p) && IsLatinish(c)) || (IsLatinish(p) && CharUtil.IsCjk(c))) sb.Append(' ');
            }
            sb.Append(c);
        }
        return sb.ToString();
    }

    private static bool IsLatinish(char c) => CharUtil.IsLatinOrDigit(c) || c == '%';

    public static PunctuationMode ResolveEffectivePunctuation(PostProcessOptions options, InputScene scene = InputScene.General)
    {
        if (options.Punctuation != PunctuationMode.SceneAuto) return options.Punctuation;
        return scene switch
        {
            InputScene.Spreadsheet => PunctuationMode.SpaceInstead,
            InputScene.Chat => PunctuationMode.NoTrailing,
            _ => PunctuationMode.Full,
        };
    }

    /// <summary>v1.6.0 T1-1 / v2.0.0 统一应用标点策略（同时完整保留 FR-18 RemoveTrailingPeriod 语义兼容）。</summary>
    public static string ApplyPunctuationMode(string s, PostProcessOptions options, InputScene scene = InputScene.General)
    {
        if (string.IsNullOrEmpty(s)) return s ?? "";
        if (options.Punctuation == PunctuationMode.SceneAuto)
        {
            return scene switch
            {
                InputScene.Spreadsheet => ReplacePunctuationWithSpace(s),
                // 聊天场景去掉句末句号更自然，但保留问号与感叹号传递语气
                InputScene.Chat => RemoveTrailingPeriodMark(s),
                _ => s,
            };
        }
        return options.Punctuation switch
        {
            PunctuationMode.SpaceInstead => ReplacePunctuationWithSpace(s),
            PunctuationMode.NoTrailing => RemoveTrailingSentencePunct(s),
            _ => options.RemoveTrailingPeriod ? RemoveTrailingPeriodMark(s) : s,
        };
    }

    /// <summary>FR-18 去掉句末句号（兼容模式：保留问号、感叹号）。</summary>
    public static string RemoveTrailingPeriodMark(string s)
    {
        s = s.TrimEnd();
        while (s.Length > 0 && (s[^1] == '。' || s[^1] == '.')) s = s[..^1];
        return s;
    }

    /// <summary>v1.6.0 T1-1 句末不加标点（去除句末句号、问号、感叹号、逗号、顿号、分号、省略号，保留句内标点）。</summary>
    public static string RemoveTrailingSentencePunct(string s)
    {
        s = s.TrimEnd();
        while (s.Length > 0 && "。？！.?!，,、；;…".IndexOf(s[^1]) >= 0) s = s[..^1].TrimEnd();
        return s;
    }

    /// <summary>
    /// v1.6.0 T1-1 空格代替标点：将顿挫标点替换为单个空格并折叠多余空白，
    /// 严格保护小数点（3.14）、版本号（v1.6.0）、邮箱/文件名（a@b.com / wps.exe）、时间（10:30）、路径（C:\a）与千分位（1,000）。
    /// </summary>
    public static string ReplacePunctuationWithSpace(string s)
    {
        if (string.IsNullOrEmpty(s)) return s ?? "";
        var sb = new StringBuilder(s.Length);
        bool pendingSpace = false;

        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c == '\r') continue;
            if (c == '\n')
            {
                // 换行前不留尾随空格
                pendingSpace = false;
                if (sb.Length > 0 && sb[^1] != '\n') sb.Append('\n');
                continue;
            }
            if (c == ' ' || c == '\t')
            {
                if (sb.Length > 0 && sb[^1] != '\n') pendingSpace = true;
                continue;
            }

            if (ShouldReplaceWithSpace(s, i))
            {
                if (sb.Length > 0 && sb[^1] != '\n') pendingSpace = true;
                continue;
            }

            if (pendingSpace)
            {
                sb.Append(' ');
                pendingSpace = false;
            }
            sb.Append(c);
        }

        int end = sb.Length;
        while (end > 0 && (sb[end - 1] == ' ' || sb[end - 1] == '\n')) end--;
        return end == sb.Length ? sb.ToString() : sb.ToString(0, end);
    }

    private static bool ShouldReplaceWithSpace(string s, int i)
    {
        char c = s[i];
        // 全角中文顿挫与句末标点、半角分号/感叹号/问号、省略号：直接转空格
        if ("，。、；：！？…;!?".IndexOf(c) >= 0) return true;

        char prev = i > 0 ? s[i - 1] : '\0';
        char next = i + 1 < s.Length ? s[i + 1] : '\0';

        if (c == '.')
        {
            // 保护小数点 (3.14)、版本号 (v1.6.0)、IP (10.0.0.1)、域名/邮箱 (a@b.com)、文件名 (wps.exe)
            if (CharUtil.IsLatinOrDigit(prev) && CharUtil.IsLatinOrDigit(next)) return false;
            return true;
        }

        if (c == ':')
        {
            // 保护时间/比例 (10:30, 1:2)
            if (char.IsAsciiDigit(prev) && char.IsAsciiDigit(next)) return false;
            // 保护 Windows 盘符路径 (C:\, D:/)
            if (CharUtil.IsLatin(prev) && (next == '\\' || next == '/') && (i < 2 || !CharUtil.IsLatinOrDigit(s[i - 2]))) return false;
            // 保护 URL 协议头 (http://, https://)
            if (i + 2 < s.Length && s[i + 1] == '/' && s[i + 2] == '/') return false;
            return true;
        }

        if (c == ',')
        {
            // 保护千分位数字 (1,000 / 12,345,678)
            if (char.IsAsciiDigit(prev) && i + 3 < s.Length &&
                char.IsAsciiDigit(s[i + 1]) && char.IsAsciiDigit(s[i + 2]) && char.IsAsciiDigit(s[i + 3]) &&
                (i + 4 >= s.Length || !char.IsAsciiDigit(s[i + 4])))
                return false;
            return true;
        }

        return false;
    }
}
