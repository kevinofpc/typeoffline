using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace VoiceInput.Text;

public static partial class PolishGuardrail
{
    /// <summary>提取文本中所有可解析的数值集合（阿拉伯数字 + 中文数字，统一为 decimal，用于防幻觉白名单）。</summary>
    public static HashSet<decimal> ExtractAllNumbers(string text)
    {
        var set = new HashSet<decimal>();
        if (string.IsNullOrEmpty(text)) return set;

        CollectArabicNumbers(text, set);
        var norm = ChineseNumber.Normalize(text);
        CollectArabicNumbers(norm, set);

        // 扫描原文本与归一化文本中的中文数字片段，加入允许池（支持“四十八万五千”=485000、“三点”=3、“第一”=1）
        foreach (var src in new[] { text, norm })
        {
            foreach (Match m in ChineseNumRunRegex.Matches(src))
            {
                var candidate = m.Value.Trim('点');
                if (candidate.Length == 0) continue;
                if (candidate.All(c => "点十百千万亿".Contains(c)) && candidate != "十") continue;
                if (ChineseNumber.TryParse(candidate, out var v)) set.Add(v);
                else if (candidate.Contains('万') || candidate.Contains('亿'))
                {
                    if (TryParseCompoundChinese(candidate, out var cv)) set.Add(cv);
                }
            }
        }
        return set;
    }

    /// <summary>提取文本中所有显式阿拉伯数字（含 48.5万 这类带大单位的写法，统一换算为 decimal）。</summary>
    public static List<decimal> ExtractArabicNumbers(string text)
    {
        var list = new List<decimal>();
        if (string.IsNullOrEmpty(text)) return list;
        var seen = new HashSet<decimal>();
        CollectArabicNumbers(text, seen, list);
        return list;
    }

    /// <summary>
    /// 提取文本中的核心数字（经 FR-16 规范化后的阿拉伯数字：日期、金额、百分比、带单位数量以及原有阿拉伯数字）。
    /// 无口误自纠时，这些核心数字不得在润色输出中丢失。
    /// </summary>
    public static List<decimal> ExtractCoreNumbers(string text)
    {
        if (string.IsNullOrEmpty(text)) return new List<decimal>();
        var norm = ChineseNumber.Normalize(text);
        var list = ExtractArabicNumbers(norm);
        // 保护中文整点时间（如“下午三点”“十点半”“上午一点”），防润色或热词回写误吞时间点；在 norm 上扫描，避开小数（如“十二点五”）和口语虚指“一点小事”
        foreach (Match m in ChineseClockHourRegex.Matches(norm))
        {
            var tok = m.Groups["h1"].Success ? m.Groups["h1"].Value : m.Groups["h2"].Value;
            if (ChineseNumber.TryParse(tok, out var v) && !list.Contains(v))
                list.Add(v);
        }
        return list;
    }

    private static void CollectArabicNumbers(string text, HashSet<decimal> set, List<decimal>? ordered = null)
    {
        foreach (Match m in CompoundArabicNumberRegex.Matches(text))
        {
            decimal canonical;
            decimal? baseVal = null;
            if (m.Groups["yi"].Success)
            {
                decimal yi = decimal.Parse(m.Groups["yi"].Value, CultureInfo.InvariantCulture);
                decimal wan = decimal.Parse(m.Groups["wan_after_yi"].Value, CultureInfo.InvariantCulture);
                decimal rest = m.Groups["rest_after_yiwan"].Success ? decimal.Parse(m.Groups["rest_after_yiwan"].Value, CultureInfo.InvariantCulture) : 0m;
                canonical = yi * 100_000_000m + wan * 10_000m + rest;
            }
            else if (m.Groups["yi2"].Success)
            {
                decimal yi = decimal.Parse(m.Groups["yi2"].Value, CultureInfo.InvariantCulture);
                decimal rest = m.Groups["rest_after_yi"].Success ? decimal.Parse(m.Groups["rest_after_yi"].Value, CultureInfo.InvariantCulture) : 0m;
                canonical = yi * 100_000_000m + rest;
                baseVal = yi;
            }
            else if (m.Groups["wan"].Success)
            {
                decimal wan = decimal.Parse(m.Groups["wan"].Value, CultureInfo.InvariantCulture);
                decimal rest = m.Groups["rest_after_wan"].Success ? decimal.Parse(m.Groups["rest_after_wan"].Value, CultureInfo.InvariantCulture) : 0m;
                canonical = wan * 10_000m + rest;
                baseVal = wan;
            }
            else if (m.Groups["plain"].Success)
            {
                if (!decimal.TryParse(m.Groups["plain"].Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var val)) continue;
                string unit = m.Groups["small"].Value;
                decimal mult = unit switch
                {
                    "万亿" => 1_000_000_000_000m,
                    "千" => 1_000m,
                    "百" => 100m,
                    _ => 1m,
                };
                canonical = val * mult;
                if (mult > 1m) baseVal = val;
            }
            else continue;

            canonical = NormalizeDecimal(canonical);
            set.Add(canonical);
            if (ordered != null) ordered.Add(canonical);
            if (ordered == null && baseVal.HasValue) set.Add(NormalizeDecimal(baseVal.Value));
        }
    }

    private static bool TryParseCompoundChinese(string s, out decimal value)
    {
        value = 0;
        var m = Regex.Match(s, "^(?:(?<y>[^亿万]+)亿)?(?:(?<w>[^亿万]+)万)?(?<r>[^亿万]*)$");
        if (!m.Success) return false;
        decimal total = 0;
        string y = m.Groups["y"].Value, w = m.Groups["w"].Value, r = m.Groups["r"].Value;
        if (y.Length > 0) { if (!ChineseNumber.TryParse(y, out var v)) return false; total += v * 100_000_000m; }
        if (w.Length > 0) { if (!ChineseNumber.TryParse(w.TrimStart('零'), out var v)) return false; total += v * 10_000m; }
        if (r.Length > 0)
        {
            var rr = r.TrimStart('零');
            if (rr.Length > 0)
            {
                if (!ChineseNumber.TryParse(rr, out var v)) return false;
                // “四十八万五” → 485000；“四十八万五千” → 485000
                if (rr.Length == 1 && !r.StartsWith('零') && w.Length > 0) total += v * 1000m;
                else total += v;
            }
        }
        value = NormalizeDecimal(total);
        return true;
    }

    private static decimal NormalizeDecimal(decimal d) => d / 1.000000000000000000000000000000m;

    private static string TrimLeadingQuotes(string s) => s.TrimStart(' ', '\t', '\r', '\n', '"', '\'', '“', '‘', '「', '『');

    /// <summary>提取口误自纠句中最后一个自纠信号词（或隐式改口转折点）之后的文本（说话人最终更正的内容）。</summary>
    internal static string ExtractTailAfterLastCorrection(string raw)
    {
        int bestEnd = -1;
        foreach (var sig in PolishRouter.SelfCorrectionSignals)
        {
            int idx = raw.LastIndexOf(sig, StringComparison.Ordinal);
            if (idx >= 0)
            {
                int end = idx + sig.Length;
                if (end > bestEnd) bestEnd = end;
            }
        }
        int implicitPivot = PolishRouter.FindImplicitCorrectionPivotIndex(raw);
        int pivot = Math.Max(bestEnd, implicitPivot);
        return pivot >= 0 && pivot < raw.Length ? raw[pivot..] : "";
    }

    private static string NormalizeForContainment(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
        {
            if (char.IsWhiteSpace(c)) continue;
            sb.Append(char.ToUpperInvariant(c));
        }
        return sb.ToString();
    }

    /// <summary>
    /// v1.7.0 G-01 精准热词回写修复：当本地 1.5B 模型仅在某个热词内部插入了标点/空格或微改了 1–2 个近音字，
    /// 导致触发 <see cref="PolishRejectReason.HotwordAltered"/> 时，定位对应片段并精准恢复原热词写法，
    /// 避免整句回退而白白丢弃 1.5B 已完成的去口语废话与自然标点整理成果。调用方须再次通过完整护栏校验。
    /// </summary>
    public static string? TryRepairAlteredHotwords(string rawInput, string candidate, IReadOnlyList<string>? hotwords)
    {
        if (string.IsNullOrWhiteSpace(rawInput) || string.IsNullOrWhiteSpace(candidate) || hotwords == null || hotwords.Count == 0)
            return null;

        bool hasSelfCorr = PolishRouter.HasSelfCorrectionSignal(rawInput) || PolishRouter.HasImplicitSelfCorrection(rawInput);
        string mustKeep = hasSelfCorr ? ExtractTailAfterLastCorrection(rawInput) : rawInput;
        if (mustKeep.Length == 0) return null;

        var keepNorm = NormalizeForContainment(mustKeep);
        var current = candidate;
        var missing = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var hw in hotwords.OrderByDescending(h => h.Length))
        {
            var trimmed = hw.Trim();
            var hn = NormalizeForContainment(trimmed);
            if (hn.Length < 2 || !seen.Add(hn)) continue;
            if (keepNorm.Contains(hn, StringComparison.Ordinal) &&
                !NormalizeForContainment(current).Contains(hn, StringComparison.Ordinal))
            {
                missing.Add(trimmed);
            }
        }
        if (missing.Count == 0) return null;

        bool repairedAny = false;
        foreach (var hw in missing)
        {
            if (NormalizeForContainment(current).Contains(NormalizeForContainment(hw), StringComparison.Ordinal))
                continue;

            var next = RepairSingleHotword(mustKeep, current, hw);
            if (next != null)
            {
                current = next;
                repairedAny = true;
            }
        }
        return repairedAny ? current : null;
    }

    private static string? RepairSingleHotword(string mustKeep, string candidate, string hotword)
    {
        var hwCore = ExtractContentChars(hotword, out _);
        if (hwCore.Length < 2) return null;

        var candCore = ExtractContentChars(candidate, out var candMap);
        if (candCore.Length < 2) return null;

        // 策略 1：热词字符完整存在，只是被模型在中间插入了标点/空格（如“司库、国资监管平台”）
        for (int i = 0; i + hwCore.Length <= candCore.Length; i++)
        {
            bool exact = true;
            for (int k = 0; k < hwCore.Length; k++)
            {
                if (char.ToUpperInvariant(candCore[i + k]) != char.ToUpperInvariant(hwCore[k])) { exact = false; break; }
            }
            if (exact)
            {
                int origStart = candMap[i];
                int origEnd = candMap[i + hwCore.Length - 1] + 1;
                return candidate[..origStart] + hotword + candidate[origEnd..];
            }
        }

        // 获取原文中热词的左右邻字锚点（忽略标点/空白），提升定位精准度
        var rawCore = ExtractContentChars(mustKeep, out _);
        char rawLeft = '\0', rawRight = '\0';
        int rawPos = FindCoreIndex(rawCore, hwCore);
        if (rawPos >= 0)
        {
            if (rawPos > 0) rawLeft = rawCore[rawPos - 1];
            if (rawPos + hwCore.Length < rawCore.Length) rawRight = rawCore[rawPos + hwCore.Length];
        }

        // 策略 2：滑窗定位近音/高重叠受损片段（允许长度误差 ±1 字），并严防吞并相邻时间/数字
        var hwNums = ExtractAllNumbers(hotword);
        int minWin = hwCore.Length <= 2 ? hwCore.Length : Math.Max(2, hwCore.Length - 1);
        int maxWin = hwCore.Length <= 2 ? hwCore.Length : Math.Min(candCore.Length, hwCore.Length + 1);
        double minScore = hwCore.Length <= 2 ? 0.85 : 0.72;

        int bestStart = -1, bestLen = 0;
        double bestScore = 0;
        for (int len = minWin; len <= maxWin; len++)
        {
            for (int i = 0; i + len <= candCore.Length; i++)
            {
                double baseScore = ScoreHotwordWindow(hwCore, candCore, i, len);
                if (baseScore < 0.50) continue;

                // 严防热词滑窗把相邻时间/数字（如“三点财务部”里的“三点”）误吞替换为“资产财务部”
                var winSlice = candidate[candMap[i]..(candMap[i + len - 1] + 1)];
                bool eatsExternalNumber = false;
                foreach (var num in ExtractAllNumbers(winSlice))
                {
                    if (!hwNums.Contains(num)) { eatsExternalNumber = true; break; }
                }
                if (eatsExternalNumber) continue;

                bool leftMatch = rawLeft != '\0' && i > 0 && char.ToUpperInvariant(candCore[i - 1]) == char.ToUpperInvariant(rawLeft);
                bool rightMatch = rawRight != '\0' && i + len < candCore.Length && char.ToUpperInvariant(candCore[i + len]) == char.ToUpperInvariant(rawRight);

                // 2 字短热词必须至少有一侧上下文锚点匹配，严防误替换句子中无关位置的词
                if (hwCore.Length <= 2 && !leftMatch && !rightMatch) continue;

                double bonus = (leftMatch ? 0.08 : 0.0) + (rightMatch ? 0.08 : 0.0);
                double total = baseScore + bonus;
                if (total >= minScore && total > bestScore)
                {
                    bestScore = total;
                    bestStart = i;
                    bestLen = len;
                }
            }
        }

        if (bestStart < 0) return null;
        int sIdx = candMap[bestStart];
        int eIdx = candMap[bestStart + bestLen - 1] + 1;
        return candidate[..sIdx] + hotword + candidate[eIdx..];
    }

    private static char[] ExtractContentChars(string s, out int[] indexMap)
    {
        var chars = new List<char>(s.Length);
        var map = new List<int>(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (CharUtil.IsCjk(c) || CharUtil.IsLatinOrDigit(c))
            {
                chars.Add(c);
                map.Add(i);
            }
        }
        indexMap = map.ToArray();
        return chars.ToArray();
    }

    private static int FindCoreIndex(char[] haystack, char[] needle)
    {
        for (int i = 0; i + needle.Length <= haystack.Length; i++)
        {
            bool ok = true;
            for (int k = 0; k < needle.Length; k++)
            {
                if (char.ToUpperInvariant(haystack[i + k]) != char.ToUpperInvariant(needle[k])) { ok = false; break; }
            }
            if (ok) return i;
        }
        return -1;
    }

    private static double ScoreHotwordWindow(char[] hw, char[] cand, int start, int len)
    {
        int n = hw.Length;
        // 采用加权对齐 DP，既兼容逐字替换，也兼容模型漏字/多字 1 个字符的情况
        var dp = new double[n + 1, len + 1];
        for (int i = 1; i <= n; i++)
        {
            for (int j = 1; j <= len; j++)
            {
                double sim = CharRepairSimilarity(hw[i - 1], cand[start + j - 1]);
                double diag = dp[i - 1, j - 1] + sim;
                double best = dp[i - 1, j] >= dp[i, j - 1] ? dp[i - 1, j] : dp[i, j - 1];
                dp[i, j] = diag >= best ? diag : best;
            }
        }
        return dp[n, len] / Math.Max(n, len);
    }

    private static double CharRepairSimilarity(char a, char b)
    {
        if (char.ToUpperInvariant(a) == char.ToUpperInvariant(b)) return 1.0;
        if (!CharUtil.IsCjk(a) || !CharUtil.IsCjk(b)) return 0.0;
        if (ArePhoneticallyPlausible(a, b)) return 0.72;
        var ra = PinyinTable.Default.Get(a);
        var rb = PinyinTable.Default.Get(b);
        if (ra.Length > 0 && rb.Length > 0 && HotwordCorrector.SameFinalCrossInitialScore(ra, rb) > 0)
            return 0.55;
        return 0.0;
    }
}
