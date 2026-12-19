using System.Diagnostics;
using VoiceInput.Text;

namespace VoiceInput.Core;

public sealed partial class RecognitionPipeline
{
    /// <summary>
    /// 防止模型把上下文原样复述出来：识别结果以上下文末尾的一段（≥ 6 字）开头时去掉这一段。
    /// （大模型偶尔会“接着上文往下写”，把系统提示里的文字带进输出，表现为文字重复。）
    /// </summary>
    public static string StripEchoedContext(string text, string context) => StripEchoedContext(text, context, null);

    /// <summary>
    /// 增强版上文回显剥离：先做精确后缀匹配；若提供 <paramref name="rawHint"/> 且输出以近似复述的上下文开头
    /// （如丢掉上文末尾一两个字，或 CTC 模型将上文与口述拼在一起输出），则结合 <paramref name="rawHint"/> 锚点精准切掉上文前缀。
    /// </summary>
    public static string StripEchoedContext(string text, string context, string? rawHint)
    {
        if (text.Length == 0 || string.IsNullOrEmpty(context)) return text;
        static string Norm(string x) => new string(x.Where(ch => !CharUtil.IsPunct(ch) && !char.IsWhiteSpace(ch)).ToArray());
        var ctx = Norm(SessionContextMemory.TrimContext(context, LlamaTextPolisher.MaxPolisherContextChars));
        if (ctx.Length < 6) return text;
        // 1. 找出 text 开头与 ctx 某个后缀完全相同的最长部分（忽略标点和空白）
        int best = 0;
        for (int len = Math.Min(ctx.Length, LlamaTextPolisher.MaxPolisherContextChars); len >= 6; len--)
        {
            var suffix = ctx[^len..];
            int i = 0, matched = 0;
            while (i < text.Length && matched < suffix.Length)
            {
                char ch = text[i];
                if (CharUtil.IsPunct(ch) || char.IsWhiteSpace(ch)) { i++; continue; }
                if (ch != suffix[matched]) break;
                matched++; i++;
            }
            if (matched == suffix.Length) { best = i; break; }
        }
        if (best > 0)
        {
            while (best < text.Length && (CharUtil.IsPunct(text[best]) || char.IsWhiteSpace(text[best]))) best++;
            return text[best..];
        }

        // 2. 模糊前缀回显剥离（仅在提供 rawHint 且明确检测到 text 以 ctx 开头时启用）
        if (string.IsNullOrEmpty(rawHint)) return text;
        var rawNorm = Norm(rawHint);
        if (rawNorm.Length < 3) return text;

        var outNormChars = new List<char>(text.Length);
        var outIdxMap = new List<int>(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            if (CharUtil.IsPunct(ch) || char.IsWhiteSpace(ch)) continue;
            outNormChars.Add(ch);
            outIdxMap.Add(i);
        }
        if (outNormChars.Count <= 6) return text;

        // 2a. 确认输出头部确实复述了上文（前至多 24 字 LCS 命中率 ≥ 60% 且至少 6 字）
        int probeCtx = Math.Min(ctx.Length, 24);
        int probeOut = Math.Min(outNormChars.Count, probeCtx + 4);
        int lcs = LcsLength(ctx.AsSpan(0, probeCtx), outNormChars, probeOut);
        if (lcs < 6 || lcs * 10 < probeCtx * 6) return text;

        // 2b. 在 ctx 结束位置附近寻找与 rawNorm 头部（允许首部少 0–2 字）最吻合的切点
        int minPos = Math.Max(4, ctx.Length - 8);
        int maxPos = Math.Min(outNormChars.Count - 1, ctx.Length + 6);
        int bestPos = -1;
        int bestScore = int.MinValue;
        for (int pos = minPos; pos <= maxPos; pos++)
        {
            for (int rawOff = 0; rawOff <= 2 && rawOff < rawNorm.Length; rawOff++)
            {
                int win = Math.Min(6, Math.Min(rawNorm.Length - rawOff, outNormChars.Count - pos));
                if (win < 2) continue;
                int pts = 0;
                for (int k = 0; k < win; k++)
                {
                    char oc = outNormChars[pos + k];
                    char rc = rawNorm[rawOff + k];
                    if (oc == rc) pts += 3;
                    else if (PolishGuardrail.ArePhoneticallyPlausible(oc, rc)) pts += 2;
                }
                int minPts = Math.Min(win, 3) * 2;
                if (pts < minPts) continue;
                int score = pts * 10 - rawOff * 15 - Math.Abs(pos - ctx.Length);
                if (score > bestScore)
                {
                    bestScore = score;
                    bestPos = pos;
                }
            }
        }
        if (bestPos < 0) return text;

        int cut = outIdxMap[bestPos];
        while (cut < text.Length && (CharUtil.IsPunct(text[cut]) || char.IsWhiteSpace(text[cut]))) cut++;
        return text[cut..];
    }

    private static int LcsLength(ReadOnlySpan<char> a, List<char> b, int bLen)
    {
        int n = a.Length, m = bLen;
        var prev = new int[m + 1];
        var curr = new int[m + 1];
        for (int i = 1; i <= n; i++)
        {
            for (int j = 1; j <= m; j++)
                curr[j] = a[i - 1] == b[j - 1] ? prev[j - 1] + 1 : Math.Max(prev[j], curr[j - 1]);
            (prev, curr) = (curr, prev);
        }
        return prev[m];
    }

    /// <summary>拼接各段识别结果：上一段末尾没有标点时补一个逗号（中文）或空格（英文）。</summary>
    public static string JoinSegments(IReadOnlyList<string> parts) => JoinSegments(parts, (IReadOnlyList<JoinKind>?)null);

    /// <summary>
    /// forcedCut[i] 为 true 表示第 i 段开头是强制切点（说话中途切开，不是自然停顿）：
    /// 模型会在每段末尾补句号，这里把前一段末尾的句号/问号换成逗号，避免“严格。控制”这类断句。
    /// </summary>
    public static string JoinSegments(IReadOnlyList<string> parts, IReadOnlyList<bool>? forcedCut) =>
        JoinSegments(parts, forcedCut?.Select(f => f ? JoinKind.Comma : JoinKind.Natural).ToList());

    public static string JoinSegments(IReadOnlyList<string> parts, IReadOnlyList<JoinKind>? joins)
    {
        if (parts.Count == 0) return "";
        var sb = new System.Text.StringBuilder(parts[0]);
        for (int i = 1; i < parts.Count; i++)
        {
            var p = parts[i];
            if (p.Length == 0) continue;
            var kind = joins != null && i < joins.Count ? joins[i] : JoinKind.Natural;
            // v2.0.0 语义边界纠偏：即使物理停顿较长，前段以悬空介词结尾或后段以续接连词开头时自动取消硬句号
            if (kind == JoinKind.Natural && sb.Length > 0 && sb[^1] == '。')
            {
                int downgrade = SemanticPunctuationRepair.SuggestBoundaryDowngrade(sb.ToString(), p);
                if (downgrade == 2) kind = JoinKind.Direct;
                else if (downgrade == 1) kind = JoinKind.Comma;
            }
            if (kind == JoinKind.Direct)
            {
                // 词组之间的短停顿：去掉模型补的句号直接相连（问号、感叹号保留）
                while (sb.Length > 0 && (sb[^1] is '。' or '.' || char.IsWhiteSpace(sb[^1]))) sb.Length--;
                if (sb.Length > 0 && CharUtil.IsLatinOrDigit(sb[^1]) && CharUtil.IsLatinOrDigit(p[0])) sb.Append(' ');
                sb.Append(p);
                continue;
            }
            if (kind == JoinKind.Comma)
            {
                while (sb.Length > 0 && (sb[^1] is '。' or '.' or '！' or '？' || char.IsWhiteSpace(sb[^1]))) sb.Length--;
                if (sb.Length > 0 && !CharUtil.IsPunct(sb[^1]))
                    sb.Append(CharUtil.IsLatinOrDigit(sb[^1]) && CharUtil.IsLatinOrDigit(p[0]) ? " " : "，");
                sb.Append(p);
                continue;
            }
            char last = sb.Length > 0 ? sb[^1] : '。';
            if (!CharUtil.IsPunct(last) && !char.IsWhiteSpace(last))
                sb.Append(CharUtil.IsLatinOrDigit(last) && CharUtil.IsLatinOrDigit(p[0]) ? " " : "，");
            sb.Append(p);
        }
        return sb.ToString();
    }
}
