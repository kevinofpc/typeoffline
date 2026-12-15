using System.Reflection;

namespace VoiceInput.Text;

/// <summary>一个音节：声母、韵母、声调（1–5，5 为轻声）。</summary>
public readonly record struct Syllable(string Initial, string Final, int Tone)
{
    private static readonly string[] Initials =
        { "zh", "ch", "sh", "b", "p", "m", "f", "d", "t", "n", "l", "g", "k", "h", "j", "q", "x", "r", "z", "c", "s", "y", "w" };

    public static Syllable Parse(string s)
    {
        int tone = 5;
        if (s.Length > 0 && char.IsAsciiDigit(s[^1])) { tone = s[^1] - '0'; s = s[..^1]; }
        string ini = "";
        foreach (var i in Initials)
            if (s.StartsWith(i, StringComparison.Ordinal) && s.Length > i.Length) { ini = i; break; }
        string fin = s[ini.Length..];
        // 统一 y/w 开头的写法与 j/q/x 后的 u(=ü)，便于比较韵母
        if (ini == "y") { ini = ""; fin = fin.StartsWith('i') ? fin : fin.StartsWith('u') ? "v" + fin[1..] : "i" + fin; }
        else if (ini == "w") { ini = ""; fin = fin.StartsWith('u') ? fin : "u" + fin; }
        else if ((ini == "j" || ini == "q" || ini == "x") && fin.StartsWith('u')) fin = "v" + fin[1..];
        return new Syllable(ini, fin, tone);
    }

    public override string ToString() => Initial + Final + Tone;
}

/// <summary>离线拼音表（来源 pypinyin，MIT；见 Data/pinyin.txt）。</summary>
public sealed class PinyinTable
{
    private readonly Dictionary<char, Syllable[]> _map;

    private PinyinTable(Dictionary<char, Syllable[]> map) => _map = map;

    private static readonly Lazy<PinyinTable> _default = new(() => Load(ReadResource("VoiceInput.Text.pinyin.txt")));

    public static PinyinTable Default => _default.Value;

    internal static IEnumerable<string> ReadResource(string name)
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(name)
                      ?? throw new InvalidOperationException("missing resource " + name);
        using var r = new StreamReader(s);
        string? line;
        while ((line = r.ReadLine()) != null) yield return line;
    }

    public static PinyinTable Load(IEnumerable<string> lines)
    {
        var map = new Dictionary<char, Syllable[]>(30000);
        foreach (var line in lines)
        {
            if (line.Length < 3 || line[0] == '#') continue;
            int tab = line.IndexOf('\t');
            if (tab != 1) continue;
            map[line[0]] = line[(tab + 1)..].Split(',').Select(Syllable.Parse).ToArray();
        }
        return new PinyinTable(map);
    }

    public Syllable[] Get(char c) => _map.TryGetValue(c, out var v) ? v : Array.Empty<Syllable>();

    public bool Contains(char c) => _map.ContainsKey(c);
}

/// <summary>常用词表（来源 jieba，MIT；见 Data/common_words.txt），用于 FR-23 常用词保护。</summary>
public sealed class CommonWords
{
    private readonly HashSet<string> _set;

    private CommonWords(HashSet<string> set) => _set = set;

    private static readonly Lazy<CommonWords> _default = new(() =>
        new CommonWords(new HashSet<string>(PinyinTable.ReadResource("VoiceInput.Text.common_words.txt")
            .Where(l => l.Length > 0 && l[0] != '#'), StringComparer.Ordinal)));

    public static CommonWords Default => _default.Value;

    public static CommonWords From(IEnumerable<string> words) => new(new HashSet<string>(words, StringComparer.Ordinal));

    public bool Contains(string w) => _set.Contains(w);
}
