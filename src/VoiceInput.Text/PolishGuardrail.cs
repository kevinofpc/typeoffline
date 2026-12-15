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

/// <summary>FR-48 护栏拦截原因。</summary>
public enum PolishRejectReason
{
    None,
    EmptyOutput,
    TooShort,
    TooLong,
    MetaPrefix,
    MetaSuffix,
    QuestionAnswered,
    NumberHallucinated,
    NumberLost,
    HotwordAltered,
    PolarityFlipped,
    SemanticDrift,
    Timeout,
    Error,
}

/// <summary>FR-48 护栏校验参数。</summary>
public sealed record PolishGuardOptions
{
    public double MinLengthRatio { get; init; } = 0.55;
    public double MaxLengthRatio { get; init; } = 1.25;
    public bool CheckQuestion { get; init; } = true;
    public bool CheckNumbers { get; init; } = true;
    public bool CheckPolarity { get; init; } = true;
    public bool CheckHotwords { get; init; } = true;
    /// <summary>拼音保真护栏：允许语音同音/模糊音纠错，拦截与原发音无关的大面积语义篡改。</summary>
    public bool CheckPhoneticFidelity { get; init; } = true;
}

/// <summary>FR-48 护栏校验结果。</summary>
public sealed record PolishGuardResult(bool Accepted, string Text, PolishRejectReason Reason, string? Detail = null);

/// <summary>
/// FR-48 确定性防翻车护栏（纯函数，耗时 &lt; 5ms）：
/// 任一项不通过即拒收 LLM 输出，交由上层无感回退到纯规则整理版本并记录事件日志（不含识别内容）。
/// 1. 长度比例熔断（0.55×–1.25×）；
/// 2. 元回复前缀/模板标签/说明尾注拦截；
/// 3. 问句防误回答（零回答红线）；
/// 4. 核心数字一致性校验（防数字幻觉与无自纠时丢数）；
/// 5. 企业/个人热词防改偏校验（FR-49）；
/// 6. 强肯定/否定极性防翻转校验（FR-44）。
/// </summary>
public static class PolishGuardrail
{
    private static readonly string[] TemplateMarkers =
    {
        "<|im_start|>", "<|im_end|>", "<|endoftext|>", "<think>", "</think>", "Assistant:", "User:", "System:",
    };

    private static readonly (string Prefix, string Stem)[] MetaPrefixes =
    {
        ("整理后如下", "整理后"), ("整理后：", "整理后"), ("整理后:", "整理后"), ("整理后的", "整理后"), ("整理结果", "整理结果"),
        ("润色后如下", "润色后"), ("润色后：", "润色后"), ("润色后:", "润色后"), ("润色后的", "润色后"), ("润色结果", "润色结果"),
        ("修改后如下", "修改后"), ("修改后：", "修改后"), ("修改后:", "修改后"), ("修改后的", "修改后"),
        ("优化后如下", "优化后"), ("优化后：", "优化后"), ("优化后:", "优化后"), ("改写后", "改写后"), ("修正后", "修正后"),
        ("结果如下", "结果如下"), ("输出如下", "输出如下"), ("以下是", "以下是"), ("以下为", "以下为"),
        ("好的，", "好的"), ("好的,", "好的"), ("好的。", "好的"), ("没问题", "没问题"),
        ("当然可以", "当然"), ("当然，", "当然"), ("当然,", "当然"), ("可以，", "可以"), ("可以,", "可以"),
        ("抱歉", "抱歉"), ("对不起", "对不起"), ("作为ai", "作为ai"), ("作为一个", "作为一个"),
        ("请问您", "请问您"), ("您的问题", "您的问题"), ("这段话", "这段话"), ("这句话", "这句话"),
        ("原文", "原文"), ("答：", "答："), ("答:", "答:"), ("回答：", "回答："), ("回答:", "回答:"),
    };

    private static readonly string[] MetaSuffixMarkers =
    {
        "\n注：", "\n注:", "（注：", "(注:", "\n说明：", "\n说明:", "\n修改说明", "\n备注：",
    };

    private static readonly string[] QuestionEndings =
    {
        "吗", "么", "呢", "没有", "行不行", "好不好", "能不能", "是不是", "对不对", "多久", "多久啊",
        "几点", "几号", "多少", "多少钱", "哪个", "哪里", "哪天", "什么时候", "怎么样", "怎么", "为什么", "如何",
    };

    private static readonly string[] QuestionKeywords =
    {
        "请问", "有没有", "是否", "能不能", "方不方便", "方便", "几个人", "哪个节点", "多久", "多少钱", "什么时候", "为什么",
    };

    private static readonly string[] AnswerStartCues =
    {
        "可以", "没问题", "好的", "方便", "当然", "抱歉", "对不起", "不能", "不行", "暂时",
        "需要", "不需要", "是的", "不是的", "已经", "还没", "目前", "一般", "大概需要", "预计需要",
    };

    private static readonly string[] StrongProhibitions =
    {
        "不得", "严禁", "禁止", "不要", "不能", "不可", "切勿",
    };

    private static readonly char[] NegationChars = { '不', '没', '未', '无', '非', '别', '勿', '禁' };

    private static readonly Regex CompoundArabicNumberRegex = new(
        @"(?<![A-Za-z0-9.])(?:(?<yi>[0-9]+(?:\.[0-9]+)?)亿(?<wan_after_yi>[0-9]+(?:\.[0-9]+)?)万(?<rest_after_yiwan>[0-9]+)?|(?<yi2>[0-9]+(?:\.[0-9]+)?)亿(?<rest_after_yi>[0-9]+)?|(?<wan>[0-9]+(?:\.[0-9]+)?)万(?<rest_after_wan>[0-9]+)?|(?<plain>[0-9]+(?:\.[0-9]+)?)(?<small>万亿|千|百)?)(?![0-9.])",
        RegexOptions.Compiled);

    private static readonly Regex ChineseNumRunRegex = new(
        @"[零〇一二两三四五六七八九十百千万亿点]+",
        RegexOptions.Compiled);

    private static readonly Regex ChineseClockHourRegex = new(
        @"(?<![零〇一二两三四五六七八九十百千万亿])(?:(?:上午|下午|中午|早上|晚上|凌晨|今早|明早|今晚)(?<h1>一)|(?<h2>十[一二]|[二两三四五六七八九十]))点(?![零〇一二三四五六七八九](?!分))",
        RegexOptions.Compiled);

    /// <summary>执行全部确定性校验；通过返回 Accepted=true 及整理后的候选文本，否则返回 Accepted=false 与拦截原因。</summary>
    public static PolishGuardResult Validate(string raw, string? candidate,
                                             IReadOnlyList<string>? hotwords = null,
                                             PolishGuardOptions? options = null)
    {
        var opt = options ?? new PolishGuardOptions();
        var rawText = (raw ?? "").Trim();
        var outText = (candidate ?? "").Trim();

        if (rawText.Length == 0 || outText.Length == 0 || PolishRouter.CountContentChars(outText) == 0)
            return new(false, rawText, PolishRejectReason.EmptyOutput, "empty");

        // 0. 模板控制符/思考标签泄漏
        foreach (var marker in TemplateMarkers)
        {
            if (outText.Contains(marker, StringComparison.OrdinalIgnoreCase) &&
                !rawText.Contains(marker, StringComparison.OrdinalIgnoreCase))
                return new(false, rawText, PolishRejectReason.MetaPrefix, marker);
        }

        // 1. FR-48 问句防误回答（优先于通用“好的/可以”元前缀分类，使拦截原因更精准）
        if (opt.CheckQuestion && IsLikelyQuestion(rawText))
        {
            if (LooksLikeAnswerToQuestion(rawText, outText))
                return new(false, rawText, PolishRejectReason.QuestionAnswered, "answer_detected");
        }

        // 2. FR-48 元回复前缀与说明尾注拦截
        var head = TrimLeadingQuotes(outText);
        foreach (var (prefix, stem) in MetaPrefixes)
        {
            if (head.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                !rawText.Contains(stem, StringComparison.OrdinalIgnoreCase))
                return new(false, rawText, PolishRejectReason.MetaPrefix, prefix);
        }
        foreach (var suf in MetaSuffixMarkers)
        {
            if (outText.Contains(suf, StringComparison.OrdinalIgnoreCase) &&
                !rawText.Contains(suf, StringComparison.OrdinalIgnoreCase))
                return new(false, rawText, PolishRejectReason.MetaSuffix, suf.Trim());
        }

        // 3. FR-48 长度比例熔断（先对两侧做一致的中文数字归一化，避免仅因数字写法压缩造成误杀）
        int rawLen = PolishRouter.CountContentChars(ChineseNumber.Normalize(rawText));
        int outLen = PolishRouter.CountContentChars(ChineseNumber.Normalize(outText));
        if (rawLen > 0)
        {
            double ratio = (double)outLen / rawLen;
            if (ratio < opt.MinLengthRatio)
                return new(false, rawText, PolishRejectReason.TooShort, $"ratio={ratio:F2}");
            if (ratio > opt.MaxLengthRatio)
                return new(false, rawText, PolishRejectReason.TooLong, $"ratio={ratio:F2}");
        }

        bool hasExplicitSelfCorrection = PolishRouter.HasSelfCorrectionSignal(rawText);
        bool hasSelfCorrection = hasExplicitSelfCorrection || PolishRouter.HasImplicitSelfCorrection(rawText);
        // 口误自纠句中，最后一个自纠信号词（或隐式改口转折点）之后的文本代表说话人的最终意图，其中的核心数字与热词必须保留
        string mustKeepSegment = hasSelfCorrection ? ExtractTailAfterLastCorrection(rawText) : rawText;

        // 4. FR-48 核心数字一致性校验
        if (opt.CheckNumbers)
        {
            var rawPool = ExtractAllNumbers(rawText);
            var outArabic = ExtractArabicNumbers(outText);
            foreach (var n in outArabic)
            {
                if (!rawPool.Contains(n))
                    return new(false, rawText, PolishRejectReason.NumberHallucinated, n.ToString(CultureInfo.InvariantCulture));
            }
            var mustKeepCore = ExtractCoreNumbers(mustKeepSegment);
            var outPool = ExtractAllNumbers(outText);
            foreach (var n in mustKeepCore)
            {
                if (!outPool.Contains(n))
                    return new(false, rawText, PolishRejectReason.NumberLost, n.ToString(CultureInfo.InvariantCulture));
            }
            // 口误自纠句中，如果最终段包含明确的中文数字（如“四点”“三局”），也必须保留在输出数值池中
            if (hasSelfCorrection && mustKeepSegment.Length > 0)
            {
                var tailAll = ExtractAllNumbers(mustKeepSegment);
                foreach (var n in tailAll)
                {
                    if (!outPool.Contains(n))
                        return new(false, rawText, PolishRejectReason.NumberLost, n.ToString(CultureInfo.InvariantCulture));
                }
            }
        }

        // 5. FR-49 热词保护（原文必留段中已出现的热词不得丢失或被改偏）
        if (opt.CheckHotwords && hotwords is { Count: > 0 })
        {
            var keepNorm = NormalizeForContainment(mustKeepSegment);
            var outNorm = NormalizeForContainment(outText);
            foreach (var hw in hotwords)
            {
                var hn = NormalizeForContainment(hw);
                if (hn.Length < 2) continue;
                if (keepNorm.Contains(hn, StringComparison.Ordinal) && !outNorm.Contains(hn, StringComparison.Ordinal))
                    return new(false, rawText, PolishRejectReason.HotwordAltered, hw);
            }
        }

        // 6. FR-44 强肯定/否定极性防翻转
        if (opt.CheckPolarity && !hasSelfCorrection)
        {
            bool rawStrongNeg = StrongProhibitions.Any(p => rawText.Contains(p, StringComparison.Ordinal));
            bool outAnyNeg = outText.IndexOfAny(NegationChars) >= 0;
            if (rawStrongNeg && !outAnyNeg)
                return new(false, rawText, PolishRejectReason.PolarityFlipped, "negation_dropped");

            bool rawAnyNeg = rawText.IndexOfAny(NegationChars) >= 0;
            bool outStrongNeg = StrongProhibitions.Any(p => outText.Contains(p, StringComparison.Ordinal));
            if (!rawAnyNeg && outStrongNeg)
                return new(false, rawText, PolishRejectReason.PolarityFlipped, "negation_added");
        }

        // 7. 拼音保真护栏（允许同音/近音/模糊音纠错，拦截与原发音毫无关系的大面积篡改）
        if (opt.CheckPhoneticFidelity && !hasSelfCorrection)
        {
            var drift = CheckPhoneticDrift(rawText, outText);
            if (drift != null)
                return new(false, rawText, PolishRejectReason.SemanticDrift, drift);
        }

        return new(true, outText, PolishRejectReason.None);
    }

    /// <summary>
    /// v2.0.0 分级意图感知拼音保真护栏：
    /// 1) 保留对大面积无依据篡改、意译改写与凭空扩写的强拦截；
    /// 2) 识别并放行「局部语序理顺」（原文自有字符重排，多重集吻合不判为幻觉）与「吞音 1–2 字合理语义补全」，
    ///    彻底解决传统单调 LCS 误杀口语语序理顺与吞音补全的问题。
    /// </summary>
    private static string? CheckPhoneticDrift(string raw, string output)
    {
        var a = ExtractCjkChars(raw);
        var b = ExtractCjkChars(output);
        if (a.Length < 4 || b.Length < 4) return null;

        var lcs = ComputeLcsPairs(a, b);
        var unmatchedA = new List<char>();
        var unmatchedB = new List<char>();
        int prevA = -1, prevB = -1;
        lcs.Add((a.Length, b.Length));

        foreach (var (curA, curB) in lcs)
        {
            int gapA = curA - prevA - 1;
            int gapB = curB - prevB - 1;
            int paired = Math.Min(gapA, gapB);
            for (int k = 0; k < paired; k++)
            {
                char ca = a[prevA + 1 + k];
                char cb = b[prevB + 1 + k];
                if (!ArePhoneticallyPlausible(ca, cb))
                {
                    unmatchedA.Add(ca);
                    unmatchedB.Add(cb);
                }
            }
            for (int k = paired; k < gapA; k++)
                unmatchedA.Add(a[prevA + 1 + k]);
            if (gapB > paired)
            {
                for (int k = paired; k < gapB; k++)
                    unmatchedB.Add(b[prevB + 1 + k]);
            }
            prevA = curA;
            prevB = curB;
        }

        // 先用原文未对齐字符池消解“局部语序理顺”（完全同字重排不计入篡改）
        var usedA = new bool[unmatchedA.Count];
        int trulyUnrelated = 0;
        foreach (char cb in unmatchedB)
        {
            int matchIdx = -1;
            for (int i = 0; i < unmatchedA.Count; i++)
            {
                if (!usedA[i] && unmatchedA[i] == cb) { matchIdx = i; break; }
            }
            if (matchIdx >= 0)
            {
                usedA[matchIdx] = true;
                continue;
            }
            // 次优先：与原文未对齐字符同音/近音（覆盖重排同时顺带纠正同音错字）
            for (int i = 0; i < unmatchedA.Count; i++)
            {
                if (!usedA[i] && ArePhoneticallyPlausible(unmatchedA[i], cb)) { matchIdx = i; break; }
            }
            if (matchIdx >= 0)
            {
                usedA[matchIdx] = true;
                continue;
            }
            trulyUnrelated++;
        }

        // 仅在整体明显增字（超过 2 字）时保留对连续扩写的惩罚；允许 1–2 字吞音合理语义补全
        int netAdded = Math.Max(0, b.Length - a.Length);
        if (netAdded <= 2 && trulyUnrelated <= 2)
            return null;

        if (trulyUnrelated >= 4 || (trulyUnrelated >= 3 && (double)trulyUnrelated / b.Length >= 0.18))
            return $"unrelated_subs={trulyUnrelated}/{b.Length}";
        return null;
    }

    private static char[] ExtractCjkChars(string s)
    {
        var list = new List<char>(s.Length);
        foreach (char c in s) if (CharUtil.IsCjk(c)) list.Add(c);
        return list.ToArray();
    }

    private static List<(int A, int B)> ComputeLcsPairs(char[] a, char[] b)
    {
        int n = a.Length, m = b.Length;
        // 避免超长段分配过大矩阵（单段一般 ≤ 160 字）
        if (n * m > 90000) return new List<(int, int)>();
        var dp = new int[n + 1, m + 1];
        for (int i = n - 1; i >= 0; i--)
        {
            for (int j = m - 1; j >= 0; j--)
            {
                dp[i, j] = a[i] == b[j] ? dp[i + 1, j + 1] + 1 : Math.Max(dp[i + 1, j], dp[i, j + 1]);
            }
        }
        var pairs = new List<(int, int)>();
        int x = 0, y = 0;
        while (x < n && y < m)
        {
            if (a[x] == b[y]) { pairs.Add((x, y)); x++; y++; }
            else if (dp[x + 1, y] >= dp[x, y + 1]) x++;
            else y++;
        }
        return pairs;
    }

    private static readonly string[] FunctionCharGroups = { "的地得", "在再", "做作", "那哪", "和与跟及", "了吧啊呢嘛呀", "很挺蛮较", "这那该此" };

    /// <summary>判断两个汉字是否可能源自同一语音（同音、多音、平翘舌/前后鼻音/清浊声母/近韵母模糊音，或常见虚词微调）。</summary>
    public static bool ArePhoneticallyPlausible(char a, char b)
    {
        if (a == b) return true;
        foreach (var g in FunctionCharGroups)
            if (g.IndexOf(a) >= 0 && g.IndexOf(b) >= 0) return true;
        var ra = PinyinTable.Default.Get(a);
        var rb = PinyinTable.Default.Get(b);
        if (ra.Length == 0 || rb.Length == 0) return true;
        foreach (var sa in ra)
        {
            foreach (var sb in rb)
            {
                if (HotwordCorrector.SyllableSimilarity(sa, sb) >= 0.7) return true;
                bool iniClose = sa.Initial == sb.Initial || BroadFuzzyInitial(sa.Initial, sb.Initial);
                bool finClose = sa.Final == sb.Final || BroadFuzzyFinal(sa.Final, sb.Final);
                if (iniClose && finClose) return true;
                // 咬字极模糊时，声母完全相同且韵母同组或韵母完全相同且声母相近
                if (sa.Initial == sb.Initial && sa.Initial.Length > 0 && sa.Final.Length > 0 && sb.Final.Length > 0 && sa.Final[0] == sb.Final[0]) return true;
                if (sa.Final == sb.Final && sa.Final.Length >= 2) return true;
            }
        }
        return false;
    }

    private static bool BroadFuzzyInitial(string a, string b)
    {
        static string Group(string s) => s switch
        {
            "z" or "zh" => "z",
            "c" or "ch" => "c",
            "s" or "sh" => "s",
            "n" or "l" or "r" => "nl",
            "f" or "h" => "fh",
            "b" or "p" => "bp",
            "d" or "t" => "dt",
            "g" or "k" => "gk",
            "j" or "q" or "x" => "jqx",
            _ => s,
        };
        return Group(a) == Group(b);
    }

    private static bool BroadFuzzyFinal(string a, string b)
    {
        static string Norm(string s) => s switch
        {
            "ang" or "an" => "an",
            "eng" or "en" => "en",
            "ing" or "in" => "in",
            "iang" or "ian" => "ian",
            "uang" or "uan" => "uan",
            "ong" or "eng" or "un" => "ong",
            "ao" or "ou" => "ao",
            "ai" or "ei" => "ai",
            "v" or "u" or "i" => "iu",
            "uo" or "o" or "ou" => "o",
            "ie" or "ei" or "e" => "e",
            _ => s,
        };
        return Norm(a) == Norm(b);
    }

    /// <summary>判断文本是否为典型问句。</summary>
    public static bool IsLikelyQuestion(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var s = text.Trim();
        if (s.Contains('？') || s.Contains('?')) return true;
        var bare = s.TrimEnd('。', '.', '！', '!', '，', ',', '、', ' ');
        foreach (var end in QuestionEndings)
        {
            if (bare.EndsWith(end, StringComparison.Ordinal)) return true;
        }
        // “吗”紧跟语气助词/标点，或含明确疑问词
        if (bare.Length >= 2 && bare.EndsWith("吗啊", StringComparison.Ordinal)) return true;
        if (s.Contains("请问", StringComparison.Ordinal) || s.Contains("有没有", StringComparison.Ordinal) ||
            s.Contains("是否", StringComparison.Ordinal) || s.Contains("能不能", StringComparison.Ordinal) ||
            s.Contains("几个人", StringComparison.Ordinal) || s.Contains("哪个节点", StringComparison.Ordinal) ||
            s.Contains("多久", StringComparison.Ordinal) || s.Contains("多少钱", StringComparison.Ordinal))
            return true;
        return false;
    }

    private static bool LooksLikeAnswerToQuestion(string raw, string output)
    {
        var head = TrimLeadingQuotes(output);
        var rawHead = TrimLeadingQuotes(raw);

        // 1) 输出以典型回答词开头，而原文并非以该词开头
        foreach (var cue in AnswerStartCues)
        {
            if (head.StartsWith(cue, StringComparison.Ordinal) && !rawHead.StartsWith(cue, StringComparison.Ordinal))
                return true;
        }

        // 2) 输出彻底丢失了疑问语气（既无问号也不像问句）
        if (!IsLikelyQuestion(output)) return true;

        // 3) 原文以“你”开头提问（不含“我”），输出变成“我”开头回答
        if (rawHead.StartsWith('你') && !raw.Contains('我') && head.StartsWith('我')) return true;

        return false;
    }

    /// <summary>提取文本中所有可解析的数值集合（阿拉伯数字 + 中文数字，统一为 decimal，用于防幻觉白名单）。</summary>
    public static HashSet<decimal> ExtractAllNumbers(string text)
    {
        var set = new HashSet<decimal>();
        if (string.IsNullOrEmpty(text)) return set;

        CollectArabicNumbers(text, set);
        var norm = ChineseNumber.Normalize(text);
        CollectArabicNumbers(norm, set);

        // 扫描原文本与归一化文本中的中文数字片段，加入允许池（支持“四十八万五千”=485000、“三点”=3、“第一”=1）
        foreach (var src in new[] { text, norm })
        {
            foreach (Match m in ChineseNumRunRegex.Matches(src))
            {
                var candidate = m.Value.Trim('点');
                if (candidate.Length == 0) continue;
                if (candidate.All(c => "点十百千万亿".Contains(c)) && candidate != "十") continue;
                if (ChineseNumber.TryParse(candidate, out var v)) set.Add(v);
                else if (candidate.Contains('万') || candidate.Contains('亿'))
                {
                    if (TryParseCompoundChinese(candidate, out var cv)) set.Add(cv);
                }
            }
        }
        return set;
    }

    /// <summary>提取文本中所有显式阿拉伯数字（含 48.5万 这类带大单位的写法，统一换算为 decimal）。</summary>
    public static List<decimal> ExtractArabicNumbers(string text)
    {
        var list = new List<decimal>();
        if (string.IsNullOrEmpty(text)) return list;
        var seen = new HashSet<decimal>();
        CollectArabicNumbers(text, seen, list);
        return list;
    }

    /// <summary>
    /// 提取文本中的核心数字（经 FR-16 规范化后的阿拉伯数字：日期、金额、百分比、带单位数量以及原有阿拉伯数字）。
    /// 无口误自纠时，这些核心数字不得在润色输出中丢失。
    /// </summary>
    public static List<decimal> ExtractCoreNumbers(string text)
    {
        if (string.IsNullOrEmpty(text)) return new List<decimal>();
        var norm = ChineseNumber.Normalize(text);
        var list = ExtractArabicNumbers(norm);
        // 保护中文整点时间（如“下午三点”“十点半”“上午一点”），防润色或热词回写误吞时间点；在 norm 上扫描，避开小数（如“十二点五”）和口语虚指“一点小事”
        foreach (Match m in ChineseClockHourRegex.Matches(norm))
        {
            var tok = m.Groups["h1"].Success ? m.Groups["h1"].Value : m.Groups["h2"].Value;
            if (ChineseNumber.TryParse(tok, out var v) && !list.Contains(v))
                list.Add(v);
        }
        return list;
    }

    private static void CollectArabicNumbers(string text, HashSet<decimal> set, List<decimal>? ordered = null)
    {
        foreach (Match m in CompoundArabicNumberRegex.Matches(text))
        {
            decimal canonical;
            decimal? baseVal = null;
            if (m.Groups["yi"].Success)
            {
                decimal yi = decimal.Parse(m.Groups["yi"].Value, CultureInfo.InvariantCulture);
                decimal wan = decimal.Parse(m.Groups["wan_after_yi"].Value, CultureInfo.InvariantCulture);
                decimal rest = m.Groups["rest_after_yiwan"].Success ? decimal.Parse(m.Groups["rest_after_yiwan"].Value, CultureInfo.InvariantCulture) : 0m;
                canonical = yi * 100_000_000m + wan * 10_000m + rest;
            }
            else if (m.Groups["yi2"].Success)
            {
                decimal yi = decimal.Parse(m.Groups["yi2"].Value, CultureInfo.InvariantCulture);
                decimal rest = m.Groups["rest_after_yi"].Success ? decimal.Parse(m.Groups["rest_after_yi"].Value, CultureInfo.InvariantCulture) : 0m;
                canonical = yi * 100_000_000m + rest;
                baseVal = yi;
            }
            else if (m.Groups["wan"].Success)
            {
                decimal wan = decimal.Parse(m.Groups["wan"].Value, CultureInfo.InvariantCulture);
                decimal rest = m.Groups["rest_after_wan"].Success ? decimal.Parse(m.Groups["rest_after_wan"].Value, CultureInfo.InvariantCulture) : 0m;
                canonical = wan * 10_000m + rest;
                baseVal = wan;
            }
            else if (m.Groups["plain"].Success)
            {
                if (!decimal.TryParse(m.Groups["plain"].Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var val)) continue;
                string unit = m.Groups["small"].Value;
                decimal mult = unit switch
                {
                    "万亿" => 1_000_000_000_000m,
                    "千" => 1_000m,
                    "百" => 100m,
                    _ => 1m,
                };
                canonical = val * mult;
                if (mult > 1m) baseVal = val;
            }
            else continue;

            canonical = NormalizeDecimal(canonical);
            set.Add(canonical);
            if (ordered != null) ordered.Add(canonical);
            if (ordered == null && baseVal.HasValue) set.Add(NormalizeDecimal(baseVal.Value));
        }
    }

    private static bool TryParseCompoundChinese(string s, out decimal value)
    {
        value = 0;
        var m = Regex.Match(s, "^(?:(?<y>[^亿万]+)亿)?(?:(?<w>[^亿万]+)万)?(?<r>[^亿万]*)$");
        if (!m.Success) return false;
        decimal total = 0;
        string y = m.Groups["y"].Value, w = m.Groups["w"].Value, r = m.Groups["r"].Value;
        if (y.Length > 0) { if (!ChineseNumber.TryParse(y, out var v)) return false; total += v * 100_000_000m; }
        if (w.Length > 0) { if (!ChineseNumber.TryParse(w.TrimStart('零'), out var v)) return false; total += v * 10_000m; }
        if (r.Length > 0)
        {
            var rr = r.TrimStart('零');
            if (rr.Length > 0)
            {
                if (!ChineseNumber.TryParse(rr, out var v)) return false;
                // “四十八万五” → 485000；“四十八万五千” → 485000
                if (rr.Length == 1 && !r.StartsWith('零') && w.Length > 0) total += v * 1000m;
                else total += v;
            }
        }
        value = NormalizeDecimal(total);
        return true;
    }

    private static decimal NormalizeDecimal(decimal d) => d / 1.000000000000000000000000000000m;

    private static string TrimLeadingQuotes(string s) => s.TrimStart(' ', '\t', '\r', '\n', '"', '\'', '“', '‘', '「', '『');

    /// <summary>提取口误自纠句中最后一个自纠信号词（或隐式改口转折点）之后的文本（说话人最终更正的内容）。</summary>
    internal static string ExtractTailAfterLastCorrection(string raw)
    {
        int bestEnd = -1;
        foreach (var sig in PolishRouter.SelfCorrectionSignals)
        {
            int idx = raw.LastIndexOf(sig, StringComparison.Ordinal);
            if (idx >= 0)
            {
                int end = idx + sig.Length;
                if (end > bestEnd) bestEnd = end;
            }
        }
        int implicitPivot = PolishRouter.FindImplicitCorrectionPivotIndex(raw);
        int pivot = Math.Max(bestEnd, implicitPivot);
        return pivot >= 0 && pivot < raw.Length ? raw[pivot..] : "";
    }

    private static string NormalizeForContainment(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
        {
            if (char.IsWhiteSpace(c)) continue;
            sb.Append(char.ToUpperInvariant(c));
        }
        return sb.ToString();
    }

    /// <summary>
    /// v1.7.0 G-01 精准热词回写修复：当本地 1.5B 模型仅在某个热词内部插入了标点/空格或微改了 1–2 个近音字，
    /// 导致触发 <see cref="PolishRejectReason.HotwordAltered"/> 时，定位对应片段并精准恢复原热词写法，
    /// 避免整句回退而白白丢弃 1.5B 已完成的去口语废话与自然标点整理成果。调用方须再次通过完整护栏校验。
    /// </summary>
    public static string? TryRepairAlteredHotwords(string rawInput, string candidate, IReadOnlyList<string>? hotwords)
    {
        if (string.IsNullOrWhiteSpace(rawInput) || string.IsNullOrWhiteSpace(candidate) || hotwords == null || hotwords.Count == 0)
            return null;

        bool hasSelfCorr = PolishRouter.HasSelfCorrectionSignal(rawInput) || PolishRouter.HasImplicitSelfCorrection(rawInput);
        string mustKeep = hasSelfCorr ? ExtractTailAfterLastCorrection(rawInput) : rawInput;
        if (mustKeep.Length == 0) return null;

        var keepNorm = NormalizeForContainment(mustKeep);
        var current = candidate;
        var missing = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var hw in hotwords.OrderByDescending(h => h.Length))
        {
            var trimmed = hw.Trim();
            var hn = NormalizeForContainment(trimmed);
            if (hn.Length < 2 || !seen.Add(hn)) continue;
            if (keepNorm.Contains(hn, StringComparison.Ordinal) &&
                !NormalizeForContainment(current).Contains(hn, StringComparison.Ordinal))
            {
                missing.Add(trimmed);
            }
        }
        if (missing.Count == 0) return null;

        bool repairedAny = false;
        foreach (var hw in missing)
        {
            if (NormalizeForContainment(current).Contains(NormalizeForContainment(hw), StringComparison.Ordinal))
                continue;

            var next = RepairSingleHotword(mustKeep, current, hw);
            if (next != null)
            {
                current = next;
                repairedAny = true;
            }
        }
        return repairedAny ? current : null;
    }

    private static string? RepairSingleHotword(string mustKeep, string candidate, string hotword)
    {
        var hwCore = ExtractContentChars(hotword, out _);
        if (hwCore.Length < 2) return null;

        var candCore = ExtractContentChars(candidate, out var candMap);
        if (candCore.Length < 2) return null;

        // 策略 1：热词字符完整存在，只是被模型在中间插入了标点/空格（如“司库、国资监管平台”）
        for (int i = 0; i + hwCore.Length <= candCore.Length; i++)
        {
            bool exact = true;
            for (int k = 0; k < hwCore.Length; k++)
            {
                if (char.ToUpperInvariant(candCore[i + k]) != char.ToUpperInvariant(hwCore[k])) { exact = false; break; }
            }
            if (exact)
            {
                int origStart = candMap[i];
                int origEnd = candMap[i + hwCore.Length - 1] + 1;
                return candidate[..origStart] + hotword + candidate[origEnd..];
            }
        }

        // 获取原文中热词的左右邻字锚点（忽略标点/空白），提升定位精准度
        var rawCore = ExtractContentChars(mustKeep, out _);
        char rawLeft = '\0', rawRight = '\0';
        int rawPos = FindCoreIndex(rawCore, hwCore);
        if (rawPos >= 0)
        {
            if (rawPos > 0) rawLeft = rawCore[rawPos - 1];
            if (rawPos + hwCore.Length < rawCore.Length) rawRight = rawCore[rawPos + hwCore.Length];
        }

        // 策略 2：滑窗定位近音/高重叠受损片段（允许长度误差 ±1 字），并严防吞并相邻时间/数字
        var hwNums = ExtractAllNumbers(hotword);
        int minWin = hwCore.Length <= 2 ? hwCore.Length : Math.Max(2, hwCore.Length - 1);
        int maxWin = hwCore.Length <= 2 ? hwCore.Length : Math.Min(candCore.Length, hwCore.Length + 1);
        double minScore = hwCore.Length <= 2 ? 0.85 : 0.72;

        int bestStart = -1, bestLen = 0;
        double bestScore = 0;
        for (int len = minWin; len <= maxWin; len++)
        {
            for (int i = 0; i + len <= candCore.Length; i++)
            {
                double baseScore = ScoreHotwordWindow(hwCore, candCore, i, len);
                if (baseScore < 0.50) continue;

                // 严防热词滑窗把相邻时间/数字（如“三点财务部”里的“三点”）误吞替换为“资产财务部”
                var winSlice = candidate[candMap[i]..(candMap[i + len - 1] + 1)];
                bool eatsExternalNumber = false;
                foreach (var num in ExtractAllNumbers(winSlice))
                {
                    if (!hwNums.Contains(num)) { eatsExternalNumber = true; break; }
                }
                if (eatsExternalNumber) continue;

                bool leftMatch = rawLeft != '\0' && i > 0 && char.ToUpperInvariant(candCore[i - 1]) == char.ToUpperInvariant(rawLeft);
                bool rightMatch = rawRight != '\0' && i + len < candCore.Length && char.ToUpperInvariant(candCore[i + len]) == char.ToUpperInvariant(rawRight);

                // 2 字短热词必须至少有一侧上下文锚点匹配，严防误替换句子中无关位置的词
                if (hwCore.Length <= 2 && !leftMatch && !rightMatch) continue;

                double bonus = (leftMatch ? 0.08 : 0.0) + (rightMatch ? 0.08 : 0.0);
                double total = baseScore + bonus;
                if (total >= minScore && total > bestScore)
                {
                    bestScore = total;
                    bestStart = i;
                    bestLen = len;
                }
            }
        }

        if (bestStart < 0) return null;
        int sIdx = candMap[bestStart];
        int eIdx = candMap[bestStart + bestLen - 1] + 1;
        return candidate[..sIdx] + hotword + candidate[eIdx..];
    }

    private static char[] ExtractContentChars(string s, out int[] indexMap)
    {
        var chars = new List<char>(s.Length);
        var map = new List<int>(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (CharUtil.IsCjk(c) || CharUtil.IsLatinOrDigit(c))
            {
                chars.Add(c);
                map.Add(i);
            }
        }
        indexMap = map.ToArray();
        return chars.ToArray();
    }

    private static int FindCoreIndex(char[] haystack, char[] needle)
    {
        for (int i = 0; i + needle.Length <= haystack.Length; i++)
        {
            bool ok = true;
            for (int k = 0; k < needle.Length; k++)
            {
                if (char.ToUpperInvariant(haystack[i + k]) != char.ToUpperInvariant(needle[k])) { ok = false; break; }
            }
            if (ok) return i;
        }
        return -1;
    }

    private static double ScoreHotwordWindow(char[] hw, char[] cand, int start, int len)
    {
        int n = hw.Length;
        // 采用加权对齐 DP，既兼容逐字替换，也兼容模型漏字/多字 1 个字符的情况
        var dp = new double[n + 1, len + 1];
        for (int i = 1; i <= n; i++)
        {
            for (int j = 1; j <= len; j++)
            {
                double sim = CharRepairSimilarity(hw[i - 1], cand[start + j - 1]);
                double diag = dp[i - 1, j - 1] + sim;
                double best = dp[i - 1, j] >= dp[i, j - 1] ? dp[i - 1, j] : dp[i, j - 1];
                dp[i, j] = diag >= best ? diag : best;
            }
        }
        return dp[n, len] / Math.Max(n, len);
    }

    private static double CharRepairSimilarity(char a, char b)
    {
        if (char.ToUpperInvariant(a) == char.ToUpperInvariant(b)) return 1.0;
        if (!CharUtil.IsCjk(a) || !CharUtil.IsCjk(b)) return 0.0;
        if (ArePhoneticallyPlausible(a, b)) return 0.72;
        var ra = PinyinTable.Default.Get(a);
        var rb = PinyinTable.Default.Get(b);
        if (ra.Length > 0 && rb.Length > 0 && HotwordCorrector.SameFinalCrossInitialScore(ra, rb) > 0)
            return 0.55;
        return 0.0;
    }
}
