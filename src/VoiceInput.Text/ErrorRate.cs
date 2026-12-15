using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace VoiceInput.Text;

/// <summary>字错率结果。</summary>
public readonly record struct ErrorRateResult(int Substitutions, int Deletions, int Insertions, int ReferenceLength)
{
    public int Errors => Substitutions + Deletions + Insertions;
    public double Rate => ReferenceLength == 0 ? (Errors == 0 ? 0 : 1) : (double)Errors / ReferenceLength;
}

/// <summary>
/// 字错率计算（PRD 9.1）：统一全半角、去标点、数字归一化后再比对。
/// 汉字按字计，连续的英文字母按一个词计，连续数字按一个数计。
/// </summary>
public static class ErrorRate
{
    private static readonly Regex NumberRun = new(
        "[0-9.]*[零〇一二两三四五六七八九十百千万亿点0-9.]+", RegexOptions.Compiled);

    /// <summary>归一化并切分为比对单元。</summary>
    public static List<string> Tokenize(string text)
    {
        var s = (text ?? "").Normalize(NormalizationForm.FormKC).ToLowerInvariant();
        s = ChineseNumber.Normalize(s); // 百分之X、日期等先按输出规则转换
        s = s.Replace("%", "");
        s = NormalizeNumbers(s);
        var tokens = new List<string>();
        var latin = new StringBuilder();
        void Flush() { if (latin.Length > 0) { tokens.Add(latin.ToString()); latin.Clear(); } }
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            bool decimalPoint = c == '.' && latin.Length > 0 && char.IsAsciiDigit(latin[^1]) && i + 1 < s.Length && char.IsAsciiDigit(s[i + 1]);
            if (char.IsAsciiLetterOrDigit(c) || c == '#' || decimalPoint)
            {
                latin.Append(c);
                continue;
            }
            Flush();
            if (CharUtil.IsCjk(c)) tokens.Add(c.ToString());
            // 其它（标点、空白、符号）忽略
        }
        Flush();
        return tokens;
    }

    /// <summary>把中文数字和阿拉伯数字统一成阿拉伯数字（激进转换，仅用于评测，参考与识别结果同样处理）。</summary>
    public static string NormalizeNumbers(string s)
    {
        return NumberRun.Replace(s, m =>
        {
            var v = m.Value;
            if (v.All(c => "点十百千万亿".Contains(c))) return v;
            if (TryParseMixed(v, out var d)) return d.ToString("0.############", CultureInfo.InvariantCulture);
            // “九点”“十二点”（钟点）：只把数字部分归一化
            if (v.EndsWith('点') && v.Length > 1 && TryParseMixed(v[..^1], out var h))
                return h.ToString("0.############", CultureInfo.InvariantCulture) + "点";
            return v;
        });
    }

    private static bool TryParseMixed(string v, out decimal d)
    {
        d = 0;
        // 纯阿拉伯数字
        if (decimal.TryParse(v, NumberStyles.Number, CultureInfo.InvariantCulture, out d) && v.All(c => char.IsAsciiDigit(c) || c == '.'))
            return true;
        // 阿拉伯数字 + 万/亿，如 “3.5万”“300万”
        var m = Regex.Match(v, "^([0-9.]+)(万|亿|万亿)$");
        if (m.Success && decimal.TryParse(m.Groups[1].Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var b))
        {
            d = b * (m.Groups[2].Value == "万" ? 10_000m : m.Groups[2].Value == "亿" ? 100_000_000m : 1_000_000_000_000m);
            return true;
        }
        var cn = v.Replace('.', '点');
        // “3亿5000万”这类混写：把阿拉伯数字逐位转回中文再解析
        if (cn.Any(char.IsAsciiDigit))
        {
            var t = Regex.Replace(cn, "[0-9]+", mm =>
            {
                if (!long.TryParse(mm.Value, out var n)) return mm.Value;
                return ToChinese(n);
            });
            cn = t;
        }
        return ChineseNumber.TryParse(cn, out d);
    }

    private static string ToChinese(long n)
    {
        if (n == 0) return "零";
        const string ds = "零一二三四五六七八九";
        string[] units = { "", "十", "百", "千" };
        string Section(long x)
        {
            var sb = new StringBuilder();
            bool zero = false;
            for (int i = 3; i >= 0; i--)
            {
                long p = (long)Math.Pow(10, i);
                long dd = x / p % 10;
                if (dd == 0) { if (sb.Length > 0) zero = true; continue; }
                if (zero) { sb.Append('零'); zero = false; }
                sb.Append(ds[(int)dd]).Append(units[i]);
            }
            return sb.ToString();
        }
        var parts = new List<string>();
        long yi = n / 100_000_000, wan = n / 10_000 % 10_000, rest = n % 10_000;
        var r = new StringBuilder();
        if (yi > 0) r.Append(Section(yi)).Append('亿');
        if (wan > 0) { if (yi > 0 && wan < 1000) r.Append('零'); r.Append(Section(wan)).Append('万'); }
        if (rest > 0) { if ((yi > 0 || wan > 0) && rest < 1000) r.Append('零'); r.Append(Section(rest)); }
        return r.ToString();
    }

    /// <summary>计算字错率（编辑距离）。</summary>
    public static ErrorRateResult Compute(string reference, string hypothesis)
    {
        var r = Tokenize(reference);
        var h = Tokenize(hypothesis);
        return Compute(r, h);
    }

    public static ErrorRateResult Compute(IReadOnlyList<string> r, IReadOnlyList<string> h)
    {
        int n = r.Count, m = h.Count;
        // dp[i,j] = (cost, sub, del, ins)
        var cost = new int[n + 1, m + 1];
        var op = new byte[n + 1, m + 1]; // 0 match,1 sub,2 del,3 ins
        for (int i = 0; i <= n; i++) { cost[i, 0] = i; op[i, 0] = 2; }
        for (int j = 0; j <= m; j++) { cost[0, j] = j; op[0, j] = 3; }
        for (int i = 1; i <= n; i++)
            for (int j = 1; j <= m; j++)
            {
                bool eq = r[i - 1] == h[j - 1];
                int c0 = cost[i - 1, j - 1] + (eq ? 0 : 1);
                int c1 = cost[i - 1, j] + 1;
                int c2 = cost[i, j - 1] + 1;
                if (c0 <= c1 && c0 <= c2) { cost[i, j] = c0; op[i, j] = (byte)(eq ? 0 : 1); }
                else if (c1 <= c2) { cost[i, j] = c1; op[i, j] = 2; }
                else { cost[i, j] = c2; op[i, j] = 3; }
            }
        int s = 0, d = 0, ins = 0;
        int a = n, b = m;
        while (a > 0 || b > 0)
        {
            if (a == 0) { ins++; b--; continue; }
            if (b == 0) { d++; a--; continue; }
            switch (op[a, b])
            {
                case 0: a--; b--; break;
                case 1: s++; a--; b--; break;
                case 2: d++; a--; break;
                default: ins++; b--; break;
            }
        }
        return new ErrorRateResult(s, d, ins, n);
    }
}
