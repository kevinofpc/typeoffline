using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace VoiceInput.Text;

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
public static partial class PolishGuardrail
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
}
