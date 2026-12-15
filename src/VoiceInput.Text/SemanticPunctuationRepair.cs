using System.Text;

namespace VoiceInput.Text;

/// <summary>
/// v2.0.0 / v2.3.0 语义驱动的停顿错断句修复器（纯函数、零外部依赖、耗时 &lt; 0.1ms）：
/// 修复 ASR 因说话中途 0.3–1.4s 思考停顿而机械插入的句中句号（如“请把。司库报表发我”“方案不错。但是预算偏高”
/// “接下来。是用我。自己的产品”“语义理解。很准确。”“我们首先显示的这个字。就不够丝滑。”），
/// 严禁破坏真实完整句末边界与问号/感叹号。
/// </summary>
public static class SemanticPunctuationRepair
{
    /// <summary>接在句中句号后的典型续接连词/从句词：出现这些词说明前句语义未完，句号应降级为逗号。</summary>
    private static readonly string[] ContinuationStarters =
    {
        "但是", "不过", "可是", "然而", "而且", "并且", "以及", "或者", "还是", "因为",
        "所以", "于是", "然后", "的话", "的时候", "之后", "之前", "以后", "还需要", "还要",
        "也要", "就会", "才能", "就可以", "再把", "再去", "再看", "否则", "除非", "以免",
        "从而", "进而", "同时", "此外", "顺便", "另外", "其次",
    };

    /// <summary>绝不应直接以句号收尾的悬空介词/动词短前缀（移除误加句号直接相连）。</summary>
    private static readonly string[] DirectJoinDanglingEndings =
    {
        "帮我把", "麻烦把", "请把", "先把", "再把", "要把", "把", "将", "向", "从",
        "给", "关于", "对于", "按照", "根据", "通过", "为了", "主要是因为",
        "是用我", "用我", "是我们", "用来", "用于",
    };

    /// <summary>v2.3.0 完整短片段形式的悬空过渡语（如“接下来。是用...”“第二点就是。我们的...”→ 降级为逗号）。</summary>
    private static readonly string[] CommaDanglingOpeners =
    {
        "我觉得", "我认为", "我希望", "我建议", "我想说", "我想问一下", "请问一下",
        "主要是", "特别是", "尤其是", "如果说", "如果是", "如果", "虽然", "即使", "只要", "既然",
        "接下来", "首先", "其次", "最后", "第一点", "第二点", "第三点",
        "第一点就是", "第二点就是", "第三点就是", "第一点是", "第二点是", "第三点是",
        "另外就是", "还有就是", "其实", "其实呢", "总的来说", "总体来说", "简单来说",
        "换句话说", "比如说", "举个例子", "顺便说一下", "重点是", "关键是",
    };

    /// <summary>v2.3.0 无主语副词性谓语开头（当上句非完整收尾句且 ≤14 字时，句号降级为逗号，修复“这个字。就不够丝滑。”）。</summary>
    private static readonly string[] SubjectlessPredicateAdverbs =
    {
        "就不", "就能", "就要", "就很", "也非常", "也很", "也不", "都不", "都很", "都没",
    };

    /// <summary>v2.3.0 短评价谓语（如豆包视频中“语义理解。很准确。”→ 直接合并为“语义理解很准确。”）。</summary>
    private static readonly string[] DirectJoinShortAdjectivePredicates =
    {
        "很准确", "非常准确", "很丝滑", "非常丝滑", "很流畅", "非常流畅", "很清晰", "非常清晰", "很不错", "非常不错",
    };

    /// <summary>句末完结助词：若前句以此收尾（如“方案已经确定了。”），视为已完结独立句，不与下句强行合并。</summary>
    private static readonly char[] CompletedSentenceEndParticles = { '了', '吗', '吧', '呢', '啊', '呀', '哦', '哈', '过' };

    /// <summary>
    /// 扫描文本中的句中句号（不触碰末尾句号），将停顿导致的明显错断句号降级为逗号或直接相连。
    /// </summary>
    public static string Repair(string? text)
    {
        if (string.IsNullOrEmpty(text) || text.IndexOf('。') < 0) return text ?? "";

        var sb = new StringBuilder(text.Length);
        int clauseStart = 0;

        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c != '。')
            {
                sb.Append(c);
                if (c is '，' or '？' or '！' or '；' or '\n')
                    clauseStart = sb.Length;
                continue;
            }

            // 末尾句号（或后接引号/空白到末尾）：除疑问语气尾“吗。”自动修正为问号外，保持不动
            int nextIdx = i + 1;
            while (nextIdx < text.Length && char.IsWhiteSpace(text[nextIdx])) nextIdx++;
            if (nextIdx >= text.Length || text[nextIdx] is '”' or '’' or '」' or '』' or ')' or '）')
            {
                sb.Append(sb.Length >= 2 && sb[^1] == '吗' ? '？' : c);
                clauseStart = sb.Length;
                continue;
            }

            var prevClause = sb.ToString(clauseStart, sb.Length - clauseStart).Trim();
            var remaining = text.AsSpan(nextIdx);

            // 规则 1：悬空介词/把字句/不完整动宾前缀（≤ 6 字）误断 → 直接删句号相连
            if (IsDirectJoinDangling(prevClause))
            {
                continue;
            }

            // 规则 2：短开场主谓/条件/序号过渡前缀（≤ 7 字）误断 → 句号改逗号
            if (IsCommaDanglingOpener(prevClause))
            {
                sb.Append('，');
                clauseStart = sb.Length;
                continue;
            }

            // 规则 3：句号后紧跟强续接连词/从句词 → 句号改逗号
            if (StartsWithContinuation(remaining))
            {
                sb.Append('，');
                clauseStart = sb.Length;
                continue;
            }

            // 规则 4（v2.3.0）：前句为未完结名词/主语短语（≤14 字且不以“了/吗/吧/呢…”收尾），
            // 后紧跟短评价谓语（“很准确。”）→ 直接相连；后紧跟无主语副词谓语（“就不够…”/“跟…有/差距”）→ 句号改逗号
            if (IsIncompleteSubjectPhrase(prevClause))
            {
                if (StartsWithShortAdjectivePredicate(remaining))
                {
                    continue;
                }
                if (StartsWithSubjectlessPredicate(remaining))
                {
                    sb.Append('，');
                    clauseStart = sb.Length;
                    continue;
                }
            }

            sb.Append(c);
            clauseStart = sb.Length;
        }

        return sb.ToString();
    }

    /// <summary>判断两段拼接边界是否应覆盖 Natural 句号：返回 2=Direct（直接相连）、1=Comma（逗号）或 0（保持原样）。</summary>
    public static int SuggestBoundaryDowngrade(string prevSegment, string nextSegment)
    {
        var prev = (prevSegment ?? "").TrimEnd('。', '.', '，', ',', ' ');
        var next = (nextSegment ?? "").TrimStart();
        if (prev.Length == 0 || next.Length == 0) return 0;

        int lastSep = prev.LastIndexOfAny(new[] { '。', '，', '？', '！', '；', '\n' });
        var tailClause = lastSep >= 0 ? prev[(lastSep + 1)..].Trim() : prev;

        if (IsDirectJoinDangling(tailClause)) return 2; // Direct
        if (IsCommaDanglingOpener(tailClause) || StartsWithContinuation(next.AsSpan())) return 1; // Comma
        if (IsIncompleteSubjectPhrase(tailClause))
        {
            if (StartsWithShortAdjectivePredicate(next.AsSpan())) return 2;
            if (StartsWithSubjectlessPredicate(next.AsSpan())) return 1;
        }
        return 0;
    }

    /// <summary>判断一段已识别文本末尾是否停在悬空过渡语上（供长段后台预润色避免在半句话处切分）。</summary>
    public static bool EndsWithDanglingOpener(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var bare = text.Trim().TrimEnd('。', '.', '，', ',', ' ');
        if (bare.Length == 0) return false;
        int lastSep = bare.LastIndexOfAny(new[] { '。', '，', '？', '！', '；', '\n' });
        var tail = lastSep >= 0 ? bare[(lastSep + 1)..].Trim() : bare;
        return IsDirectJoinDangling(tail) || IsCommaDanglingOpener(tail);
    }

    private static bool IsDirectJoinDangling(string prevClause)
    {
        if (prevClause.Length == 0 || prevClause.Length > 6) return false;
        foreach (var d in DirectJoinDanglingEndings)
        {
            if (prevClause.EndsWith(d, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    private static bool IsCommaDanglingOpener(string prevClause)
    {
        if (prevClause.Length == 0 || prevClause.Length > 7) return false;
        foreach (var op in CommaDanglingOpeners)
        {
            if (prevClause.Equals(op, StringComparison.Ordinal) ||
                (op.Length >= 2 && prevClause.EndsWith(op, StringComparison.Ordinal)))
                return true;
        }
        return false;
    }

    private static bool StartsWithContinuation(ReadOnlySpan<char> next)
    {
        foreach (var starter in ContinuationStarters)
        {
            if (next.StartsWith(starter.AsSpan(), StringComparison.Ordinal)) return true;
        }
        return false;
    }

    private static bool IsIncompleteSubjectPhrase(string prevClause)
    {
        if (prevClause.Length < 2 || prevClause.Length > 14) return false;
        char last = prevClause[^1];
        for (int i = 0; i < CompletedSentenceEndParticles.Length; i++)
            if (last == CompletedSentenceEndParticles[i]) return false;
        return true;
    }

    private static bool StartsWithShortAdjectivePredicate(ReadOnlySpan<char> next)
    {
        // 只匹配紧接句末/分句标点的极短评价谓语（如“很准确。”），不误伤长独立句
        int punctIdx = next.IndexOfAny("。，！？；\n".AsSpan());
        int clauseLen = punctIdx >= 0 ? punctIdx : next.Length;
        if (clauseLen is < 2 or > 6) return false;
        foreach (var p in DirectJoinShortAdjectivePredicates)
        {
            if (next.StartsWith(p.AsSpan(), StringComparison.Ordinal)) return true;
        }
        return false;
    }

    private static bool StartsWithSubjectlessPredicate(ReadOnlySpan<char> next)
    {
        foreach (var adv in SubjectlessPredicateAdverbs)
        {
            if (next.StartsWith(adv.AsSpan(), StringComparison.Ordinal)) return true;
        }
        // “跟[对象]有/一样/差不多/不同/相比/对比”（如“我们的语义理解和纠正。跟豆包有非常大的差距。”）
        if (next.Length >= 4 && next[0] == '跟')
        {
            int window = Math.Min(next.Length, 10);
            var head = next[..window];
            if (head.IndexOf("有".AsSpan(), StringComparison.Ordinal) >= 2 ||
                head.IndexOf("一样".AsSpan(), StringComparison.Ordinal) >= 2 ||
                head.IndexOf("差不多".AsSpan(), StringComparison.Ordinal) >= 2 ||
                head.IndexOf("不同".AsSpan(), StringComparison.Ordinal) >= 2 ||
                head.IndexOf("相比".AsSpan(), StringComparison.Ordinal) >= 2)
                return true;
        }
        return false;
    }
}
