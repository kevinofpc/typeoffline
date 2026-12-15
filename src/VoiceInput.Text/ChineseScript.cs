using System.Text;

namespace VoiceInput.Text;

/// <summary>
/// 繁体 → 简体（Qwen3-ASR 偶尔会输出繁体字，例如“開放時間”）。数据来源 OpenCC（Apache-2.0），见 Data/t2s.txt。
/// 只转换“不兼作简体”的繁体字，本来就是简体的文本保持不变。
/// </summary>
public static class ChineseScript
{
    private static readonly Lazy<(Dictionary<char, char> Chars, Dictionary<string, string> Phrases, int MaxPhrase)> Table = new(Load);

    private static (Dictionary<char, char>, Dictionary<string, string>, int) Load()
    {
        var chars = new Dictionary<char, char>();
        var phrases = new Dictionary<string, string>(StringComparer.Ordinal);
        int max = 1;
        foreach (var line in PinyinTable.ReadResource("VoiceInput.Text.t2s.txt"))
        {
            if (line.Length == 0 || line[0] == '#') continue;
            int tab = line.IndexOf('\t');
            if (tab <= 0) continue;
            var a = line[..tab];
            var b = line[(tab + 1)..];
            if (a.Length == 1 && b.Length == 1) chars[a[0]] = b[0];
            else if (a.Length > 1 && a.Length == b.Length) { phrases[a] = b; max = Math.Max(max, a.Length); }
        }
        return (chars, phrases, max);
    }

    public static bool ContainsTraditional(string s)
    {
        var t = Table.Value.Chars;
        foreach (var c in s) if (t.ContainsKey(c)) return true;
        return false;
    }

    public static string ToSimplified(string s)
    {
        if (string.IsNullOrEmpty(s) || !ContainsTraditional(s)) return s ?? "";
        var (chars, phrases, max) = Table.Value;
        var sb = new StringBuilder(s.Length);
        int i = 0;
        while (i < s.Length)
        {
            bool matched = false;
            for (int len = Math.Min(max, s.Length - i); len >= 2; len--)
            {
                if (phrases.TryGetValue(s.Substring(i, len), out var rep)) { sb.Append(rep); i += len; matched = true; break; }
            }
            if (matched) continue;
            sb.Append(chars.TryGetValue(s[i], out var c) ? c : s[i]);
            i++;
        }
        return sb.ToString();
    }
}
