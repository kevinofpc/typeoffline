namespace VoiceInput.Text;

/// <summary>一条强制替换规则（“原词 = 目标词”）。</summary>
public sealed record ReplaceRule(string From, string To);

/// <summary>
/// 词库（FR-20、FR-21）。UTF-8 文本，一行一个，# 开头为注释，空行忽略。
/// 合并时企业词库优先：企业规则覆盖同名个人规则；热词去重后企业词在前。
/// </summary>
public sealed class Lexicon
{
    public IReadOnlyList<string> Hotwords { get; }
    public IReadOnlyList<ReplaceRule> Rules { get; }

    public Lexicon(IEnumerable<string> hotwords, IEnumerable<ReplaceRule> rules)
    {
        Hotwords = hotwords.ToList();
        Rules = rules.ToList();
    }

    public static Lexicon Empty { get; } = new(Array.Empty<string>(), Array.Empty<ReplaceRule>());

    /// <summary>FR-21 解析热词文件内容。</summary>
    public static List<string> ParseHotwords(string content)
    {
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in SplitLines(content))
        {
            var line = raw.Trim().Trim('﻿');
            if (line.Length == 0 || line.StartsWith('#')) continue;
            line = CollapseSpaces(line);
            if (seen.Add(line)) list.Add(line);
        }
        return list;
    }

    /// <summary>FR-21 解析替换规则文件内容（“原词 = 目标词”）；格式不对的行忽略。</summary>
    public static List<ReplaceRule> ParseRules(string content)
    {
        var list = new List<ReplaceRule>();
        foreach (var raw in SplitLines(content))
        {
            var line = raw.Trim().Trim('﻿');
            if (line.Length == 0 || line.StartsWith('#')) continue;
            int eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var from = line[..eq].Trim();
            var to = line[(eq + 1)..].Trim();
            if (from.Length == 0) continue;
            list.Add(new ReplaceRule(from, to));
        }
        return list;
    }

    /// <summary>FR-20 合并：企业词库优先。</summary>
    public static Lexicon Merge(IEnumerable<string> enterpriseHotwords, IEnumerable<ReplaceRule> enterpriseRules,
                                IEnumerable<string> personalHotwords, IEnumerable<ReplaceRule> personalRules)
    {
        var hw = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var w in enterpriseHotwords.Concat(personalHotwords))
            if (seen.Add(w)) hw.Add(w);

        var rules = new Dictionary<string, ReplaceRule>(StringComparer.Ordinal);
        foreach (var r in personalRules) rules[r.From] = r;
        foreach (var r in enterpriseRules) rules[r.From] = r; // 企业覆盖个人
        return new Lexicon(hw, rules.Values);
    }

    private static IEnumerable<string> SplitLines(string s) => (s ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

    private static string CollapseSpaces(string s) => string.Join(' ', s.Split(new[] { ' ', '\t', '　' }, StringSplitOptions.RemoveEmptyEntries));

    /// <summary>应用强制替换规则，长的原词优先。</summary>
    public string ApplyRules(string text)
    {
        if (Rules.Count == 0 || string.IsNullOrEmpty(text)) return text;
        foreach (var r in Rules.OrderByDescending(r => r.From.Length))
            text = text.Replace(r.From, r.To, StringComparison.Ordinal);
        return text;
    }
}
