using System.Text;
using System.Text.RegularExpressions;

namespace VoiceInput.Text;

/// <summary>整理强度（FR-15）。</summary>
public enum CleanupLevel
{
    /// <summary>原样：只做热词替换。</summary>
    Raw,
    /// <summary>标准：去语气词、合并口吃重复、合并重复标点。</summary>
    Standard,
    /// <summary>精简：标准 + 去掉句首或独立出现的“那个、就是说、然后呢”。</summary>
    Concise,
}

/// <summary>
/// 规则整理（FR-15、FR-19）。全部为纯函数，无状态、无 I/O。
/// </summary>
public static class TextCleaner
{
    // FR-15 语气词：嗯、呃、唔 只作语气词，边界一侧即可删除；啊、额 有实词用法（“好啊”“额度”），两侧都是边界才删除。
    private static readonly HashSet<char> AlwaysFillers = new() { '嗯', '呃', '唔' };
    private static readonly HashSet<char> BothSideFillers = new() { '啊', '额' };

    // 允许叠字（“谢谢”“看看”）的字：3 次及以上的连续重复合并为 2 个。
    private static readonly HashSet<char> Reduplicable = new(
        "谢看试想听说走等聊常天人妈爸哥姐弟妹宝刚渐慢好轻悄静明白清楚干净高兴快乐哈呵嘻嘿嘛啦拜星偏略稍匆冷热满深暗红绿蓝圆");

    // 口吃常见的单字：连续出现 2 次也合并（“我我觉得”→“我觉得”）。
    private static readonly HashSet<char> StutterChars = new("我你他她它这那就在要把给也都还但如因所的");

    // 口头禅词组，连续重复（可隔一个逗号）时合并（“就是就是”→“就是”）。
    private static readonly string[] RepeatPhrases =
    {
        "就是说", "我觉得", "怎么说", "就是", "然后", "那个", "这个", "我们", "因为", "所以", "但是",
        "如果", "其实", "可能", "还是", "我想", "你看", "对吧", "反正", "应该", "感觉",
    };

    private static readonly string[] ConcisePhrases = { "就是说", "然后呢", "那个" };

    public static string Clean(string text, CleanupLevel level)
    {
        if (string.IsNullOrEmpty(text) || level == CleanupLevel.Raw) return text ?? "";
        var s = text;
        s = RemoveFillers(s);
        s = MergeRepeatedPhrases(s);
        s = MergeRepeatedChars(s);
        if (level == CleanupLevel.Concise) s = RemoveConcisePhrases(s);
        s = MergePunctuation(s);
        return s;
    }

    /// <summary>FR-15 去掉独立出现的“嗯、啊、呃、额、唔”。</summary>
    public static string RemoveFillers(string s)
    {
        var sb = new StringBuilder(s.Length);
        int i = 0;
        while (i < s.Length)
        {
            char c = s[i];
            if (AlwaysFillers.Contains(c) || BothSideFillers.Contains(c))
            {
                int j = i;
                while (j < s.Length && (AlwaysFillers.Contains(s[j]) || BothSideFillers.Contains(s[j]))) j++;
                bool leftB = sb.Length == 0 || CharUtil.IsBoundary(sb[^1]);
                bool rightB = j >= s.Length || CharUtil.IsBoundary(s[j]);
                bool allAlways = true;
                for (int k = i; k < j; k++) if (!AlwaysFillers.Contains(s[k])) { allAlways = false; break; }
                bool remove = (leftB && rightB) || (allAlways && (leftB || rightB));
                if (remove)
                {
                    // 连带去掉语气词后面紧跟的逗号/顿号
                    if (j < s.Length && "，,、".IndexOf(s[j]) >= 0 && leftB) j++;
                    i = j;
                    continue;
                }
                sb.Append(s, i, j - i);
                i = j;
                continue;
            }
            sb.Append(c);
            i++;
        }
        return TrimLeadingPunct(sb.ToString());
    }

    /// <summary>FR-15 合并连续重复的字（“我我我”→“我”）。</summary>
    public static string MergeRepeatedChars(string s)
    {
        var sb = new StringBuilder(s.Length);
        int i = 0;
        while (i < s.Length)
        {
            char c = s[i];
            int j = i + 1;
            while (j < s.Length && s[j] == c) j++;
            int run = j - i;
            if (CharUtil.IsCjk(c) && run >= 2)
            {
                if (run >= 3)
                    sb.Append(c, Reduplicable.Contains(c) ? 2 : 1);
                else
                {
                    // AABB 叠词（“实实在在”“的的确确”）不是口吃，保留
                    bool nextPair = j + 1 < s.Length && s[j] == s[j + 1] && CharUtil.IsCjk(s[j]);
                    bool prevPair = sb.Length >= 2 && sb[^1] == sb[^2] && CharUtil.IsCjk(sb[^1]);
                    bool merge = StutterChars.Contains(c) && !nextPair && !prevPair;
                    sb.Append(c, merge ? 1 : 2);
                }
            }
            else sb.Append(s, i, run);
            i = j;
        }
        return sb.ToString();
    }

    /// <summary>FR-15 合并连续重复的词（“就是就是”→“就是”，可隔一个逗号）。</summary>
    public static string MergeRepeatedPhrases(string s)
    {
        foreach (var p in RepeatPhrases)
        {
            // 把 “p，p，p” 合并成一个 p
            s = Regex.Replace(s, "(" + Regex.Escape(p) + ")(?:[，,、]?" + Regex.Escape(p) + ")+", "$1");
        }
        return s;
    }

    /// <summary>FR-15 精简：去掉句首或独立出现的“那个、就是说、然后呢”。</summary>
    public static string RemoveConcisePhrases(string s)
    {
        foreach (var p in ConcisePhrases)
        {
            int idx = 0;
            while ((idx = s.IndexOf(p, idx, StringComparison.Ordinal)) >= 0)
            {
                int end = idx + p.Length;
                bool sentenceStart = idx == 0 || CharUtil.IsBoundary(s[idx - 1]);
                bool followedByBoundary = end >= s.Length || CharUtil.IsBoundary(s[end]);
                bool remove;
                if (p == "那个")
                {
                    // “那个文件”是指示代词，不能删；只在独立出现或句首后接人称/语气词时删除
                    remove = sentenceStart && (followedByBoundary ||
                             (end < s.Length && "我你他她咱嗯就".IndexOf(s[end]) >= 0));
                }
                else
                {
                    remove = sentenceStart || followedByBoundary;
                }
                if (remove)
                {
                    int e = end;
                    if (e < s.Length && "，,、".IndexOf(s[e]) >= 0 && sentenceStart) e++;
                    s = s.Remove(idx, e - idx);
                }
                else idx = end;
            }
        }
        return TrimLeadingPunct(s);
    }

    /// <summary>FR-15 合并重复标点；去掉开头多余的逗号顿号。</summary>
    public static string MergePunctuation(string s)
    {
        if (s.Length == 0) return s;
        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
        {
            if (sb.Length > 0 && IsMergeablePunct(c) && IsMergeablePunct(sb[^1]))
            {
                char prev = sb[^1];
                if (prev == c) continue;
                // 不同标点相邻：保留“更强”的那个（句末 > 分号 > 逗号/顿号）
                if (Strength(c) > Strength(prev)) sb[^1] = c;
                continue;
            }
            sb.Append(c);
        }
        return TrimLeadingPunct(sb.ToString());
    }

    private static bool IsMergeablePunct(char c) => "，。！？、；：,.!?;:".IndexOf(c) >= 0;

    private static int Strength(char c) => c switch
    {
        '。' or '！' or '？' or '.' or '!' or '?' => 3,
        '；' or ';' or '：' or ':' => 2,
        _ => 1,
    };

    private static string TrimLeadingPunct(string s)
    {
        int i = 0;
        while (i < s.Length && ("，。、；：,.;:！？!?".IndexOf(s[i]) >= 0 || char.IsWhiteSpace(s[i]))) i++;
        return i == 0 ? s : s[i..];
    }
}
