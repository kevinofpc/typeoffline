using System.Text;

namespace VoiceInput.Text;

/// <summary>长口述分段策略（v1.6.0 T1-3）。</summary>
public enum ParagraphMode
{
    /// <summary>紧凑连写（默认，不自动插入换行）。</summary>
    Compact,
    /// <summary>智能自动分段（按结构化序词或超长句群自然换行）。</summary>
    Auto,
}

/// <summary>
/// 长口述智能换行分段器（v1.6.0 T1-3）。全部为纯函数，无状态、无 I/O。
/// 规则宁可保守，绝不在短句、引号内部或“第一季度/第一时间/最后一天”等普通词组处误断行。
/// </summary>
public static class ParagraphFormatter
{
    /// <summary>启用结构化序词分段的最小全文有效字数。</summary>
    public const int MinLengthForStructuredBreak = 28;
    /// <summary>段前已累计的最少有效字数，避免出现极短的孤立首行。</summary>
    public const int MinCharsBeforeStructuredBreak = 6;
    /// <summary>段后剩余的最少有效字数，避免出现极短的尾巴行。</summary>
    public const int MinCharsAfterStructuredBreak = 6;
    /// <summary>无结构序词时，单段累计达到此有效字数并在句末遇标点触发自然分段。</summary>
    public const int LongParagraphBreakChars = 100;
    /// <summary>自然分段后剩余的最少有效字数，避免孤立尾句。</summary>
    public const int MinTailCharsForLongBreak = 25;

    private static readonly string[] NumberedStarters =
    {
        "第一", "第二", "第三", "第四", "第五", "第六", "第七", "第八", "第九", "第十",
    };

    // “第X”后面紧跟这些字才视作条列序词；排除“第一季度/第一时间/第一名/第一次/第一批”等普通名词短语
    private static readonly char[] NumberedAllowedNext =
    {
        '，', '、', '：', ',', ':', '是', '点', '步', '项', '条', '部', '方',
    };

    private static readonly string[] DiscourseStarters =
    {
        "需要注意的是", "需要说明的是", "除此之外", "总而言之", "综上所述", "总的来说", "总体来说", "总结一下",
        "补充一下", "换句话说", "还有一个就是", "另一方面", "一方面", "接下来", "首先", "其次", "再次", "另外", "此外", "最后",
    };

    // “最后”后接这些前缀时是普通时间/程度词（如“最后一天/最后期限/最后还是”），不作为总结段起点
    private static readonly string[] LastBlockSuffixes =
    {
        "一天", "一次", "一刻", "期限", "通牒", "时刻", "阶段", "关头", "结果", "还是", "才", "也", "的", "都",
    };

    public static string Format(string text, ParagraphMode mode = ParagraphMode.Auto)
    {
        if (string.IsNullOrEmpty(text) || mode != ParagraphMode.Auto) return text ?? "";

        var s = text.Replace("\r\n", "\n").Replace('\r', '\n');
        int totalEffective = CountEffectiveChars(s, 0, s.Length);
        if (totalEffective < MinLengthForStructuredBreak) return s;

        // v2.4.0 统计是否包含 ≥2 个不同的有序条列序词（如“第一…第二…第三…”），支持逗号分隔的多要点口述智能分点换行
        bool hasMultiOrdinals = CountDistinctNumberedOrdinals(s) >= 2;

        bool trackCurlyQuotes = CountChar(s, '“') == CountChar(s, '”');
        bool trackCornerQuotes = CountChar(s, '「') == CountChar(s, '」');
        bool trackFullParens = CountChar(s, '（') == CountChar(s, '）');
        bool trackHalfParens = CountChar(s, '(') == CountChar(s, ')');

        // 预计算每个位置之后的剩余有效字数（O(n)）
        var remainingEffective = new int[s.Length + 1];
        for (int i = s.Length - 1; i >= 0; i--)
            remainingEffective[i] = remainingEffective[i + 1] + (IsEffectiveChar(s[i]) ? 1 : 0);

        var sb = new StringBuilder(s.Length + 16);
        int paraEffective = 0;
        int depth = 0;

        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c == '\n')
            {
                // 避免输出连续空行或首行换行
                if (sb.Length > 0 && sb[^1] != '\n') sb.Append('\n');
                paraEffective = 0;
                continue;
            }

            if (trackCurlyQuotes)
            {
                if (c == '“') depth++;
                else if (c == '”' && depth > 0) depth--;
            }
            if (trackCornerQuotes)
            {
                if (c == '「') depth++;
                else if (c == '」' && depth > 0) depth--;
            }
            if (trackFullParens)
            {
                if (c == '（') depth++;
                else if (c == '）' && depth > 0) depth--;
            }
            if (trackHalfParens)
            {
                if (c == '(') depth++;
                else if (c == ')' && depth > 0) depth--;
            }

            sb.Append(c);
            if (IsEffectiveChar(c)) paraEffective++;

            // 仅在引号/括号外部考虑分段：常态在句末标点处；多要点有序列表（第一…第二…）也允许在逗号/冒号后分点换行
            bool isSentenceEnd = CharUtil.IsSentenceEnd(c);
            bool isCommaOrColon = c is '，' or '：' or ',' or ':';
            if (depth > 0 || (!isSentenceEnd && !(hasMultiOrdinals && isCommaOrColon))) continue;

            // 跳过标点后紧跟的水平空格
            int next = i + 1;
            while (next < s.Length && (s[next] == ' ' || s[next] == '\t')) next++;
            if (next >= s.Length || s[next] == '\n') continue;

            int rem = remainingEffective[next];
            bool structuredBreak = paraEffective >= MinCharsBeforeStructuredBreak
                                   && rem >= MinCharsAfterStructuredBreak
                                   && (isSentenceEnd
                                       ? StartsWithParagraphStarter(s, next)
                                       : StartsWithNumberedStarter(s, next));

            bool longBlockBreak = isSentenceEnd
                                  && !structuredBreak
                                  && IsStrongSentenceEnd(c)
                                  && paraEffective >= LongParagraphBreakChars
                                  && rem >= MinTailCharsForLongBreak;

            if (structuredBreak || longBlockBreak)
            {
                sb.Append('\n');
                paraEffective = 0;
                // 吃掉新段前的多余水平空格
                i = next - 1;
            }
        }

        // 清理末尾多余换行
        int end = sb.Length;
        while (end > 0 && sb[end - 1] == '\n') end--;
        return end == sb.Length ? sb.ToString() : sb.ToString(0, end);
    }

    private static int CountDistinctNumberedOrdinals(string s)
    {
        int found = 0;
        for (int n = 0; n < NumberedStarters.Length; n++)
        {
            var num = NumberedStarters[n];
            int idx = 0;
            while ((idx = s.IndexOf(num, idx, StringComparison.Ordinal)) >= 0)
            {
                if ((idx == 0 || s[idx - 1] is '。' or '，' or '：' or '；' or '！' or '？' or '\n' or ' ' or ',' or ':') &&
                    StartsWithNumberedStarter(s, idx))
                {
                    found++;
                    break;
                }
                idx += num.Length;
            }
        }
        return found;
    }

    private static bool StartsWithNumberedStarter(string s, int index)
    {
        foreach (var num in NumberedStarters)
        {
            if (MatchesAt(s, index, num))
            {
                int after = index + num.Length;
                if (after >= s.Length) return false;
                char next = s[after];
                if (Array.IndexOf(NumberedAllowedNext, next) < 0) return false;
                // “第一部”可能是“第一部电影”，要求“部分”；“第一方”要求“方面”
                if (next == '部' && !MatchesAt(s, after, "部分")) return false;
                if (next == '方' && !MatchesAt(s, after, "方面")) return false;
                return true;
            }
        }
        return false;
    }

    private static bool StartsWithParagraphStarter(string s, int index)
    {
        if (StartsWithNumberedStarter(s, index)) return true;

        foreach (var marker in DiscourseStarters)
        {
            if (!MatchesAt(s, index, marker)) continue;
            int after = index + marker.Length;
            if (marker == "最后")
            {
                foreach (var block in LastBlockSuffixes)
                    if (MatchesAt(s, after, block)) return false;
            }
            return true;
        }

        return false;
    }

    private static bool MatchesAt(string s, int index, string prefix) =>
        index + prefix.Length <= s.Length &&
        string.Compare(s, index, prefix, 0, prefix.Length, StringComparison.Ordinal) == 0;

    private static bool IsStrongSentenceEnd(char c) => c is '。' or '！' or '？' or '!' or '?';

    private static bool IsEffectiveChar(char c) => CharUtil.IsCjk(c) || CharUtil.IsLatinOrDigit(c);

    private static int CountEffectiveChars(string s, int start, int length)
    {
        int n = 0;
        int end = start + length;
        for (int i = start; i < end; i++)
            if (IsEffectiveChar(s[i])) n++;
        return n;
    }

    private static int CountChar(string s, char target)
    {
        int n = 0;
        foreach (char c in s) if (c == target) n++;
        return n;
    }
}
