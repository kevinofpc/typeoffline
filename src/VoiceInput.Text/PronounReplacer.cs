using System.Text;

namespace VoiceInput.Text;

/// <summary>
/// v1.7.0 G-04 中文高频第三人称代词（他/她/它/ta）一键批量替换（纯函数）。
/// 严格保护“其他/其它/他人/他乡/他日/利他/排他/吉他/维他命/table/data”等非人称固定词与英文词子串。
/// </summary>
public static class PronounReplacer
{
    private const string BlockedPrevChars = "其利排吉维耳犹无之";
    private const string BlockedNextChars = "人乡日国处方山杀物命";

    /// <summary>检查文本中是否包含至少 1 处可安全替换的“他/她/它/ta”。</summary>
    public static bool ContainsReplaceable(string? text) => CountReplaceable(text) > 0;

    /// <summary>统计文本中可安全替换的第三人称代词个数。</summary>
    public static int CountReplaceable(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        return ReplaceWithCount(text, '他').Count;
    }

    /// <summary>将文本中的第三人称代词（他/她/它及独立词边界 ta/TA）统一替换为目标字（'他'/'她'/'它'）。</summary>
    public static string Replace(string? text, char target) => ReplaceWithCount(text, target).Text;

    /// <summary>执行替换并返回实际命中替换位置数（即使原字已与目标一致也计为可替换代词数中的命位置，实际变动见 Changed）。</summary>
    public static (string Text, int Count, int Changed) ReplaceWithCount(string? text, char target)
    {
        if (string.IsNullOrEmpty(text)) return ("", 0, 0);
        if (target is not ('他' or '她' or '它')) return (text, 0, 0);

        var sb = new StringBuilder(text.Length);
        int count = 0;
        int changed = 0;
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (c is '他' or '她' or '它')
            {
                if (IsProtectedFixedWord(text, i))
                {
                    sb.Append(c);
                }
                else
                {
                    sb.Append(target);
                    count++;
                    if (c != target) changed++;
                }
                i++;
                continue;
            }

            // 独立词边界的 "ta" / "TA" / "Ta"（绝不触碰 table/data/start/task 等英文词）
            if ((c == 't' || c == 'T') && i + 1 < text.Length && (text[i + 1] == 'a' || text[i + 1] == 'A') &&
                IsCleanLatinBoundary(text, i, i + 2))
            {
                sb.Append(target);
                count++;
                changed++;
                i += 2;
                continue;
            }

            sb.Append(c);
            i++;
        }
        return (sb.ToString(), count, changed);
    }

    private static bool IsProtectedFixedWord(string s, int index)
    {
        char c = s[index];
        // “她”几乎只作第三人称女性代词，无固定非代词复词
        if (c == '她') return false;

        if (index > 0 && BlockedPrevChars.IndexOf(s[index - 1]) >= 0) return true;
        if (index + 1 < s.Length && BlockedNextChars.IndexOf(s[index + 1]) >= 0) return true;
        return false;
    }

    private static bool IsCleanLatinBoundary(string s, int start, int end)
    {
        if (start > 0 && IsBlockedAscii(s[start - 1])) return false;
        if (end < s.Length && IsBlockedAscii(s[end])) return false;
        return true;
    }

    private static bool IsBlockedAscii(char c) =>
        CharUtil.IsLatinOrDigit(c) || c is '_' or '.' or '/' or '\\' or '@' or ':' or '-';
}
