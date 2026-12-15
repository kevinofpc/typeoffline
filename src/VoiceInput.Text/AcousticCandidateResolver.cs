namespace VoiceInput.Text;

/// <summary>
/// v2.4.0 单个声学犹豫字/词位的 CTC Top-3 候选（由直连 ONNX SenseVoice CTC 概率矩阵提取，零额外模型）：
/// 用于热词精确声学救援、低置信噪声幻觉拒识以及向 1.5B 注入高可信度声学候选词。
/// </summary>
public readonly record struct AcousticTokenAlternative(
    int CharIndex,
    int CharLength,
    string BestText,
    float BestProb,
    string RunnerUpText,
    float RunnerUpProb,
    string ThirdText = "",
    float ThirdProb = 0f);

/// <summary>
/// v2.4.0 声学 Top-3 候选与词库/常用词联合消歧器（纯函数，&lt; 0.1ms，零网络/零外部依赖）：
/// <list type="bullet">
/// <item>热词/会话实体声学救援：若犹豫位置的次优声学候选（p2 ≥ 0.12）替换后恰好精准命中企业/个人热词或会话实体，直接救援；</item>
/// <item>语义候选提取：若犹豫位置的次优声学候选拼出合法常用词（如“开[饭|放]时间”→“开放”），提取注入 1.5B `<ctx>` 候选通道供整句语境择优。</item>
/// </list>
/// </summary>
public static class AcousticCandidateResolver
{
    public const float DefaultHesitantMaxBestProb = 0.85f;
    public const float DefaultMinRunnerUpProb = 0.12f;

    /// <summary>
    /// 使用声学次优候选执行保守且高精度的热词/会话实体声学救援，并收集供 1.5B 语境消歧的声学候选词。
    /// 绝不破坏原稿已精确命中的热词，绝不做无词库依据的猜测改写。
    /// </summary>
    public static (string RescuedText, List<string> SemanticCandidates) Resolve(
        string? rawText,
        IReadOnlyList<AcousticTokenAlternative>? alternatives,
        IReadOnlyList<string>? hotwords = null,
        IReadOnlyList<string>? sessionEntities = null,
        CommonWords? common = null)
    {
        var candidates = new List<string>();
        if (string.IsNullOrEmpty(rawText) || alternatives == null || alternatives.Count == 0)
            return (rawText ?? "", candidates);

        common ??= CommonWords.Default;

        // 收集精确匹配词集合（会话实体 + 企业/个人热词），按长度降序优先长专词
        var priorityTerms = new List<string>();
        var seenTerms = new HashSet<string>(StringComparer.Ordinal);
        if (sessionEntities != null)
        {
            foreach (var w in sessionEntities)
            {
                var t = (w ?? "").Trim();
                if (t.Length >= 2 && seenTerms.Add(t)) priorityTerms.Add(t);
            }
        }
        if (hotwords != null)
        {
            foreach (var w in hotwords)
            {
                var t = (w ?? "").Trim();
                if (t.Length >= 2 && seenTerms.Add(t)) priorityTerms.Add(t);
            }
        }
        priorityTerms.Sort((a, b) => b.Length.CompareTo(a.Length));

        var current = rawText;
        var seenCands = new HashSet<string>(StringComparer.Ordinal);
        int offsetDelta = 0;

        for (int aIdx = 0; aIdx < alternatives.Count; aIdx++)
        {
            var alt = alternatives[aIdx];
            int idx = alt.CharIndex + offsetDelta;
            if (idx < 0 || alt.CharLength <= 0 || idx + alt.CharLength > current.Length) continue;
            if (alt.BestProb >= DefaultHesitantMaxBestProb) continue;

            // 确认当前切片仍与记录的 BestText 一致
            if (!string.Equals(current.Substring(idx, alt.CharLength), alt.BestText, StringComparison.Ordinal))
                continue;

            var tryOptions = new (string Text, float Prob)[]
            {
                (alt.RunnerUpText, alt.RunnerUpProb),
                (alt.ThirdText, alt.ThirdProb),
            };

            bool rescued = false;
            foreach (var (optText, optProb) in tryOptions)
            {
                if (string.IsNullOrEmpty(optText) || optProb < DefaultMinRunnerUpProb) continue;
                if (string.Equals(optText, alt.BestText, StringComparison.Ordinal)) continue;

                // 跳过含控制符或标点的候选，仅考察汉字/英文数字词
                if (!IsValidWordPiece(optText)) continue;

                string substituted = current[..idx] + optText + current[(idx + alt.CharLength)..];
                int newEnd = idx + optText.Length;

                // 1) 精确热词/会话实体声学救援：原稿在此处未命中，而声学次优候选替换后完整命中热词 → 直接救援！
                if (!rescued && priorityTerms.Count > 0)
                {
                    string? matchedTerm = FindCoveringTerm(substituted, idx, newEnd, priorityTerms);
                    if (matchedTerm != null && FindCoveringTerm(current, idx, idx + alt.CharLength, priorityTerms) == null)
                    {
                        current = substituted;
                        offsetDelta += optText.Length - alt.CharLength;
                        rescued = true;
                        if (seenCands.Add(matchedTerm)) candidates.Add(matchedTerm);
                        break;
                    }
                }

                // 2) 提取声学支撑的 2–4 字合法中文词或英文词，注入 1.5B <ctx> 候选通道供整句语境精选题
                CollectAcousticWords(current, substituted, idx, alt.CharLength, optText.Length, common, seenCands, candidates);
            }

            // 1b) 相邻双字联动声学救援：若连续两个犹豫字（如“私|司”+“募|库”）共同拼出热词/会话实体（如“司库系统”），一次性精准救援
            if (!rescued && priorityTerms.Count > 0 && aIdx + 1 < alternatives.Count)
            {
                var next = alternatives[aIdx + 1];
                int nextIdx = next.CharIndex + offsetDelta;
                if (nextIdx == idx + alt.CharLength &&
                    next.CharLength > 0 &&
                    nextIdx + next.CharLength <= current.Length &&
                    next.BestProb < DefaultHesitantMaxBestProb &&
                    alt.RunnerUpProb >= DefaultMinRunnerUpProb &&
                    next.RunnerUpProb >= DefaultMinRunnerUpProb &&
                    IsValidWordPiece(alt.RunnerUpText) &&
                    IsValidWordPiece(next.RunnerUpText) &&
                    string.Equals(current.Substring(nextIdx, next.CharLength), next.BestText, StringComparison.Ordinal))
                {
                    string pairOpt = alt.RunnerUpText + next.RunnerUpText;
                    string substituted = current[..idx] + pairOpt + current[(nextIdx + next.CharLength)..];
                    int newEnd = idx + pairOpt.Length;
                    string? matchedTerm = FindCoveringTerm(substituted, idx, newEnd, priorityTerms);
                    if (matchedTerm != null && FindCoveringTerm(current, idx, nextIdx + next.CharLength, priorityTerms) == null)
                    {
                        current = substituted;
                        offsetDelta += pairOpt.Length - (alt.CharLength + next.CharLength);
                        if (seenCands.Add(matchedTerm)) candidates.Add(matchedTerm);
                        aIdx++; // 已联合消费下一位
                    }
                }
            }
        }

        return (current, candidates);
    }

    private static string? FindCoveringTerm(string text, int spanStart, int spanEnd, List<string> terms)
    {
        foreach (var term in terms)
        {
            int searchFrom = Math.Max(0, spanStart - term.Length + 1);
            int searchLimit = Math.Min(text.Length - term.Length, spanEnd - 1);
            for (int p = searchFrom; p <= searchLimit; p++)
            {
                if (p + term.Length <= text.Length &&
                    string.CompareOrdinal(text, p, term, 0, term.Length) == 0 &&
                    p < spanEnd && p + term.Length > spanStart)
                {
                    return term;
                }
            }
        }
        return null;
    }

    private static void CollectAcousticWords(
        string original,
        string substituted,
        int spanStart,
        int origLen,
        int altLen,
        CommonWords common,
        HashSet<string> seenCands,
        List<string> candidates)
    {
        int altEnd = spanStart + altLen;

        // 英文单词候选（如 code → gold）
        bool isLatinAlt = altLen >= 2 && substituted.AsSpan(spanStart, altLen).IndexOfAnyExceptInRange('a', 'z') < 0;
        if (isLatinAlt)
        {
            int ws = spanStart;
            while (ws > 0 && CharUtil.IsLatin(substituted[ws - 1])) ws--;
            int we = altEnd;
            while (we < substituted.Length && CharUtil.IsLatin(substituted[we])) we++;
            var word = substituted[ws..we];
            if (word.Length >= 3 && seenCands.Add(word)) candidates.Add(word);
            return;
        }

        // 中文 2–4 字合法常用词候选（如 开[饭|放]时间 → 开放）
        for (int len = 4; len >= 2; len--)
        {
            int from = Math.Max(0, spanStart - len + 1);
            int to = Math.Min(substituted.Length - len, altEnd - 1);
            for (int p = from; p <= to; p++)
            {
                bool allCjk = true;
                for (int k = 0; k < len; k++)
                {
                    if (!CharUtil.IsCjk(substituted[p + k])) { allCjk = false; break; }
                }
                if (!allCjk) continue;
                var w = substituted.Substring(p, len);
                if (!common.Contains(w)) continue;
                // 跳过原稿同一位置原本就已经是这个词的情况
                if (p + len <= original.Length && string.CompareOrdinal(original, p, w, 0, len) == 0) continue;
                if (seenCands.Add(w)) candidates.Add(w);
            }
        }
    }

    private static bool IsValidWordPiece(string s)
    {
        if (string.IsNullOrWhiteSpace(s) || s.Contains('<') || s.Contains('>')) return false;
        foreach (char c in s)
        {
            if (CharUtil.IsCjk(c) || CharUtil.IsLatinOrDigit(c)) return true;
        }
        return false;
    }
}
