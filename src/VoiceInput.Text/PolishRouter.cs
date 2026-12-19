using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace VoiceInput.Text;

/// <summary>FR-46 短句分流决策结果。</summary>
public readonly record struct PolishRouteDecision(bool ShouldPolish, string Reason);

/// <summary>
/// FR-46 短句直出与本地轻度润色分流器（纯函数）。
/// 识别文本长度 ≤ <paramref name="shortTextThreshold"/>（默认 4 个有效字）且不含口误自纠信号词与密集口头禅时，
/// 跳过本地 LLM，直接走纯规则整理上屏（0 额外延迟）。
/// </summary>
public static class PolishRouter
{
    public const int DefaultShortTextThreshold = 4;

    /// <summary>FR-46 口误自纠信号词。</summary>
    public static readonly string[] SelfCorrectionSignals =
    {
        "不对", "不是", "说错了", "说错", "重说", "改成", "换成", "更正", "打错了", "念错了", "写错了",
    };

    /// <summary>口语冗余/口头禅信号词（用于短句内密集口头禅检测）。</summary>
    private static readonly string[] FillerSignals =
    {
        "就是说", "然后呢", "我这边", "觉得呢", "怎么说", "那个啥", "那个", "就是", "然后", "嗯", "啊", "呃", "额", "唔",
    };

    /// <summary>v2.0.0 无歧义高频短回复：无论是否有上下文均 0 延迟直出，保证聊天回复极速响应。</summary>
    private static readonly HashSet<string> UnambiguousShortAcks = new(StringComparer.OrdinalIgnoreCase)
    {
        "好", "好的", "收到", "是", "是的", "对", "对的", "行", "可以", "嗯", "哦", "谢谢", "谢谢你", "感谢",
        "明白", "知道了", "没问题", "辛苦了", "好的谢谢", "收到谢谢", "ok", "yes", "no", "不客气", "没事",
    };

    /// <summary>v2.0.0 中文高频同音/多音易混词表：哪怕只有 2–4 字，有语境或命中这些词时也优先走语义消歧。</summary>
    private static readonly string[] HighFrequencyConfusables =
    {
        "公式", "公事", "攻势", "权力", "权利", "登录", "登陆", "截至", "截止", "必须", "必需",
        "反应", "反映", "制定", "制订", "度过", "渡过", "申明", "声明", "启用", "起用", "考察", "考查",
        "原型", "原形", "圆形", "以致", "以至", "盈利", "营利", "私募", "司库", "汇款", "回款",
        "授信", "受限", "启示", "启事", "法制", "法治", "交代", "交待", "爆发", "暴发", "行长", "成长",
        "开饭", "开放", "牛市", "流式", "机制", "极致",
        "账", "帐", "做", "作", "再", "在",
    };

    // v2.0.0 隐式改口检测（无“不对/不是”等显式词，但带停顿/犹豫词的同类实体替换）：
    // 例：“周三，周四上午开会”、“三点，呃四点到会议室”、“发给老王，哦发给老李”
    private static readonly Regex ImplicitWeekdayCorrectionRegex = new(
        @"(?:周[一二三四五六日天]|星期[一二三四五六日天])[，,、。…\s]+(?:哦|呃|嗯|哎|额|就是)?[，,、\s]*(?<revised>周[一二三四五六日天]|星期[一二三四五六日天])",
        RegexOptions.Compiled);

    private static readonly Regex ImplicitTimeCorrectionRegex = new(
        @"(?:上午|下午|晚上|早上)?[一二两三四五六七八九十0-9]{1,2}点(?:半|[一二三四五六七八九十0-9]{1,2}分)?[，,、。…\s]+(?:哦|呃|嗯|哎|额|就是)?[，,、\s]*(?<revised>(?:上午|下午|晚上|早上)?[一二两三四五六七八九十0-9]{1,2}点)",
        RegexOptions.Compiled);

    private static readonly Regex ImplicitPredicateCorrectionRegex = new(
        @"(?<verb>发给|交给|找|给|去|在|用|选)[\u4e00-\u9fa5]{1,4}[，,、。…\s]*(?:哦|哎|呃|嗯|额)[，,、\s]*(?<revised>\k<verb>)",
        RegexOptions.Compiled);

    /// <summary>统计有效内容字符数（汉字、英文字母、数字；不含标点与空白）。</summary>
    public static int CountContentChars(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        int n = 0;
        foreach (char c in text)
        {
            if (CharUtil.IsCjk(c) || CharUtil.IsLatinOrDigit(c)) n++;
        }
        return n;
    }

    public static bool HasSelfCorrectionSignal(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        foreach (var sig in SelfCorrectionSignals)
        {
            if (text.Contains(sig, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    /// <summary>v2.0.0 检测隐式口误改口（如带停顿/语气转折的星期、时间点或同类动作替换），不误伤“三到五天”“周三周四都有空”。</summary>
    public static bool HasImplicitSelfCorrection(string? text) => FindImplicitCorrectionPivotIndex(text) >= 0;

    /// <summary>返回隐式改口中最终更正片段的起始下标；未命中返回 -1。</summary>
    internal static int FindImplicitCorrectionPivotIndex(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length < 4) return -1;
        int best = -1;

        foreach (Match m in ImplicitPredicateCorrectionRegex.Matches(text))
        {
            if (m.Groups["revised"].Success && m.Groups["revised"].Index > best)
                best = m.Groups["revised"].Index;
        }

        foreach (Match m in ImplicitWeekdayCorrectionRegex.Matches(text))
        {
            // 排除并列枚举：“周三、周四都有空”“周三，周四两天”
            var after = text[(m.Index + m.Length)..];
            if (!after.StartsWith("都", StringComparison.Ordinal) &&
                !after.StartsWith("两", StringComparison.Ordinal) &&
                !after.StartsWith("和", StringComparison.Ordinal) &&
                !after.StartsWith("以及", StringComparison.Ordinal) &&
                m.Groups["revised"].Success && m.Groups["revised"].Index > best)
            {
                best = m.Groups["revised"].Index;
            }
        }

        foreach (Match m in ImplicitTimeCorrectionRegex.Matches(text))
        {
            var after = text[(m.Index + m.Length)..];
            if (!after.StartsWith("都", StringComparison.Ordinal) &&
                !after.StartsWith("各", StringComparison.Ordinal) &&
                m.Groups["revised"].Success && m.Groups["revised"].Index > best)
            {
                best = m.Groups["revised"].Index;
            }
        }

        return best;
    }

    /// <summary>v2.0.0 检测文本是否包含高频易混同音/多音词。</summary>
    public static bool ContainsAmbiguousConfusable(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        foreach (var w in HighFrequencyConfusables)
        {
            if (text.Contains(w, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    /// <summary>判断是否为无歧义高频短回复（如“好的”“收到”“谢谢”）。</summary>
    public static bool IsUnambiguousShortAck(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var bare = text.Trim().TrimEnd('。', '，', '！', '？', '.', ',', '!', '?', '啊', '呀', '吧', '呢');
        return UnambiguousShortAcks.Contains(bare);
    }

    /// <summary>统计文本中口头禅/语气词命中的非重叠次数。</summary>
    public static int CountFillerHits(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        int hits = 0;
        int i = 0;
        while (i < text.Length)
        {
            int matched = 0;
            foreach (var f in FillerSignals)
            {
                if (i + f.Length <= text.Length && string.CompareOrdinal(text, i, f, 0, f.Length) == 0)
                {
                    // 单字“啊/额”仅在独立边界处算语气词，避免把“额度”“好啊”误判为口头禅
                    if (f.Length == 1 && (f[0] == '啊' || f[0] == '额'))
                    {
                        bool leftB = i == 0 || CharUtil.IsBoundary(text[i - 1]);
                        bool rightB = i + 1 >= text.Length || CharUtil.IsBoundary(text[i + 1]);
                        if (!leftB || !rightB) continue;
                    }
                    matched = f.Length;
                    break;
                }
            }
            if (matched > 0)
            {
                hits++;
                i += matched;
            }
            else i++;
        }
        return hits;
    }

    /// <summary>判断识别文本是否应进入本地轻度润色（向后兼容 3 参数版本）。</summary>
    public static PolishRouteDecision Decide(string? raw, CleanupLevel cleanupLevel = CleanupLevel.Standard,
                                             int shortTextThreshold = DefaultShortTextThreshold) =>
        Decide(raw, cleanupLevel, shortTextThreshold, hasContext: false, hasRecalledCandidates: false);

    /// <summary>
    /// v2.0.0 语境感知分流器：
    /// 保留“好的/收到/谢谢”等无歧义短回复 0 延迟直出；当存在上下文（光标前文/跨句会话记忆）、
    /// 召回动态候选专词、命中高频易混同音词或隐式改口时，自动放行进入 1.5B 语义消歧。
    /// </summary>
    public static PolishRouteDecision Decide(string? raw, CleanupLevel cleanupLevel,
                                             int shortTextThreshold, bool hasContext, bool hasRecalledCandidates = false)
    {
        if (string.IsNullOrWhiteSpace(raw)) return new(false, "empty");
        if (cleanupLevel == CleanupLevel.Raw) return new(false, "raw_mode");
        int len = CountContentChars(raw);
        if (len == 0) return new(false, "empty");
        if (HasSelfCorrectionSignal(raw)) return new(true, "self_correction_signal");
        if (HasImplicitSelfCorrection(raw)) return new(true, "implicit_self_correction");
        if (len <= Math.Max(0, shortTextThreshold))
        {
            if (CountFillerHits(raw) >= 2) return new(true, "dense_fillers");
            if (len >= 2 && !IsUnambiguousShortAck(raw))
            {
                if (hasRecalledCandidates) return new(true, "short_candidate_disambig");
                if (hasContext && ContainsAmbiguousConfusable(raw)) return new(true, "short_context_disambig");
                if (hasContext && len >= 3) return new(true, "short_context_disambig");
            }
            return new(false, "short_direct");
        }
        return new(true, "long_text");
    }
}
