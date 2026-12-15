namespace VoiceInput.Text;

/// <summary>字符分类工具（纯函数）。</summary>
public static class CharUtil
{
    public static bool IsCjk(char c) =>
        (c >= '一' && c <= '鿿') || (c >= '㐀' && c <= '䶿') || c == '〇' ||
        (c >= '豈' && c <= '﫿');

    public static bool IsLatinOrDigit(char c) =>
        (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9');

    public static bool IsLatin(char c) => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');

    /// <summary>中英文标点（不含空白）。</summary>
    public static bool IsPunct(char c) =>
        "，。！？、；：,.!?;:…—–-·\"'“”‘’（）()《》<>【】[]{}「」『』~～".IndexOf(c) >= 0;

    /// <summary>句子/分句边界：标点、空白。</summary>
    public static bool IsBoundary(char c) => IsPunct(c) || char.IsWhiteSpace(c);

    public static bool IsSentenceEnd(char c) => "。！？!?；;".IndexOf(c) >= 0;
}
