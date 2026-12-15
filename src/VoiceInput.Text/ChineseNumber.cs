using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace VoiceInput.Text;

/// <summary>
/// 中文数字解析与保守的数字规整（FR-16 + v1.6.0 T1-2）。规则宁可少转，不可错转：
/// 转换日期、金额、百分比、带单位数量、无单位纯小数与连续报读编号（含口语“幺”、手机号、身份证）；
/// “一个”“第一”“下午三点”“一点一滴”“九点一刻”等日常词组保持原样。
/// </summary>
public static class ChineseNumber
{
    private const string Digits = "零〇一二两三四五六七八九";
    private const string NumChars = "零〇一二两三四五六七八九十百千万亿";

    private static int DigitValue(char c) => c switch
    {
        '零' or '〇' => 0, '一' => 1, '二' or '两' => 2, '三' => 3, '四' => 4,
        '五' => 5, '六' => 6, '七' => 7, '八' => 8, '九' => 9, _ => -1,
    };

    private static int SpokenDigitValue(char c) => c switch
    {
        >= '0' and <= '9' => c - '0',
        '零' or '〇' => 0,
        '一' or '幺' => 1,
        '二' => 2,
        '三' => 3,
        '四' => 4,
        '五' => 5,
        '六' => 6,
        '七' => 7,
        '八' => 8,
        '九' => 9,
        _ => -1,
    };

    public static bool IsNumChar(char c) => NumChars.IndexOf(c) >= 0;

    /// <summary>解析整数部分（不含小数点）。支持“十一”“一百零五”“三千万”“二〇二六”（逐位读法）。</summary>
    public static bool TryParseInteger(string s, out long value)
    {
        value = 0;
        if (string.IsNullOrEmpty(s)) return false;
        foreach (char c in s) if (!IsNumChar(c)) return false;

        // 逐位读法：全是数字字符（无 十百千万亿），且长度 ≥ 2，如 “二〇二六”
        bool allDigits = s.All(c => DigitValue(c) >= 0);
        if (allDigits)
        {
            if (s.Length == 1) { value = DigitValue(s[0]); return true; }
            if (s.Contains('两')) return false;
            long v = 0;
            foreach (char c in s) v = v * 10 + DigitValue(c);
            value = v;
            return true;
        }

        long total = 0, section = 0, number = 0;
        bool lastWasDigit = false, sawZero = false;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            int d = DigitValue(c);
            if (d >= 0)
            {
                if (lastWasDigit && d != 0 && !sawZero) return false; // “三五” 这类连读不在这里处理
                if (d == 0) { sawZero = true; lastWasDigit = false; continue; }
                number = d; lastWasDigit = true; sawZero = false;
                continue;
            }
            int unit = c switch { '十' => 10, '百' => 100, '千' => 1000, _ => 0 };
            if (unit > 0)
            {
                if (number == 0 && !(unit == 10 && (i == 0 || !lastWasDigit))) return false;
                if (number == 0) number = 1; // “十一” “一百一十”中的“十”
                section += number * unit;
                number = 0; lastWasDigit = false;
                continue;
            }
            long big = c == '万' ? 10_000 : 100_000_000;
            section += number;
            if (section == 0 && total == 0) return false;
            if (big == 10_000)
            {
                total += section * big;
            }
            else
            {
                total = (total + section) * big;
            }
            section = 0; number = 0; lastWasDigit = false;
        }
        // “两” 只能用在量词/单位前，作为结尾的个位数字不合法（“十两”是重量，交给上层判断）
        value = total + section + number;
        return true;
    }

    /// <summary>解析可能带“点”的小数，如“十二点五”。</summary>
    public static bool TryParse(string s, out decimal value)
    {
        value = 0;
        int p = s.IndexOf('点');
        if (p < 0)
        {
            if (!TryParseInteger(s, out long iv)) return false;
            value = iv; return true;
        }
        string ip = s[..p], fp = s[(p + 1)..];
        if (ip.Length == 0 || fp.Length == 0) return false;
        if (!TryParseInteger(ip, out long intPart)) return false;
        var frac = new StringBuilder();
        foreach (char c in fp)
        {
            int d = DigitValue(c);
            if (d < 0 || c == '两') return false;
            frac.Append((char)('0' + d));
        }
        value = decimal.Parse(intPart + "." + frac, CultureInfo.InvariantCulture);
        return true;
    }

    private static string Fmt(decimal d) => d.ToString("0.############", CultureInfo.InvariantCulture);

    /// <summary>把带“万/亿”的数写成“300万”“3亿5000万”的公文习惯写法。</summary>
    private static bool TryFormatWithBigUnits(string s, out string result)
    {
        result = "";
        // 拆成 [段][亿|万] 序列
        var m = Regex.Match(s, "^(?:(?<y>[^亿万]+)亿)?(?:(?<w>[^亿万]+)万)?(?<r>[^亿万]*)$");
        if (!m.Success) return false;
        var sb = new StringBuilder();
        string y = m.Groups["y"].Value, w = m.Groups["w"].Value, r = m.Groups["r"].Value;
        if (y.Length > 0) { if (!TryParse(y, out var v)) return false; sb.Append(Fmt(v)).Append('亿'); }
        if (w.Length > 0) { if (!TryParse(w.TrimStart('零'), out var v)) return false; sb.Append(Fmt(v)).Append('万'); }
        if (r.Length > 0)
        {
            if (y.Length == 0 && w.Length == 0) { if (!TryParse(r, out var v0)) return false; sb.Append(Fmt(v0)); }
            else
            {
                // “三万五”这类口语省略单位的说法不转换
                var rr = r.TrimStart('零');
                if (rr.Length == 0) { }
                else if (!TryParse(rr, out var v) || (rr.Length == 1 && !r.StartsWith('零'))) return false;
                else sb.Append(Fmt(v));
            }
        }
        if (sb.Length == 0) return false;
        result = sb.ToString();
        return true;
    }

    // 带单位数量：单位列表（不含“个、次、年、天、点”等容易误转的量词）
    private static readonly string[] Units =
    {
        "平方公里", "平方米", "立方米", "千瓦时", "公里", "千米", "厘米", "毫米", "千克", "公斤", "公顷", "千瓦", "兆瓦",
        "个百分点", "小时", "分钟", "周岁", "人次", "万元", "亿元", "千元", "美元", "欧元", "港元", "块钱",
        "米", "克", "吨", "亩", "元", "台", "套", "件", "份", "户", "家", "项", "条", "篇", "名", "位", "辆", "岁", "秒", "页", "张", "所", "股", "倍",
    };

    private static readonly string[] MoneyUnits = { "万元", "亿元", "千元", "美元", "欧元", "港元", "块钱", "元" };

    private static readonly Regex NumRun = new("[零〇一二两三四五六七八九十百千万亿点]+", RegexOptions.Compiled);

    private static readonly Regex StandaloneDecimalRx = new(
        "(?<![零〇一二两三四五六七八九十百千万亿第星礼A-Za-z0-9.])(?<int>[零〇一二两三四五六七八九十百千]+)点(?<frac>[零〇一二三四五六七八九]{1,12})",
        RegexOptions.Compiled);

    private static readonly Regex SpokenDigitRunRx = new(
        "([0-9零〇一幺二三四五六七八九]+)([Xx])?",
        RegexOptions.Compiled);

    // 紧跟在无单位小数后时属于时间/成语/量词用法，绝不误转
    private const string StandaloneDecimalBlockedNext = "零〇一二两三四五六七八九十百千万亿点刻分秒滴线下步次个条项位名天年月日号钟整差半";

    private static readonly string[] TimePrefixWords =
    {
        "早上", "上午", "中午", "下午", "晚上", "傍晚", "凌晨", "今晚", "明早", "明晚", "今天", "明天", "昨天",
    };

    /// <summary>FR-16 + v1.6.0 T1-2 保守地规整日期、金额、百分比、带单位数量、无单位纯小数与连续编号。</summary>
    public static string Normalize(string text) => Normalize(text, formatNumberGroups: false);

    /// <summary>FR-16 + v1.6.0 T1-2 规整中文数字与连续编号；formatNumberGroups 为 true 时按习惯分段手机号与身份证。</summary>
    public static string Normalize(string text, bool formatNumberGroups)
    {
        if (string.IsNullOrEmpty(text)) return text ?? "";
        var s = text;
        s = ConvertPercent(s);
        s = ConvertDates(s);
        s = ConvertQuantities(s);
        s = ConvertStandaloneDecimals(s);
        s = ConvertSpokenDigitRuns(s, formatNumberGroups);
        return s;
    }

    private static string ConvertPercent(string s) =>
        Regex.Replace(s, "百分之([零〇一二两三四五六七八九十百千点]+)", m =>
        {
            var n = m.Groups[1].Value;
            if (n == "百") return "100%";
            if (n.EndsWith('点')) return m.Value;
            return TryParse(n, out var v) ? Fmt(v) + "%" : m.Value;
        });

    private static string ConvertDates(string s)
    {
        // 年：四位逐位读法，“二〇二六年”→“2026年”
        s = Regex.Replace(s, "(?<![零〇一二三四五六七八九十百千万第])([零〇一二三四五六七八九]{4})年", m =>
            TryParseInteger(m.Groups[1].Value, out var y) ? y + "年" : m.Value);
        // 月日：“十一月七日”“3月十五号”
        s = Regex.Replace(s, "(?<![零〇一二三四五六七八九十百千万第0-9])([一二三四五六七八九十]{1,3}|[0-9]{1,2})月([一二三四五六七八九十]{1,3}|[0-9]{1,2})(日|号)", m =>
        {
            if (!TryMonthDay(m.Groups[1].Value, 12, out var mo) || !TryMonthDay(m.Groups[2].Value, 31, out var d)) return m.Value;
            return mo + "月" + d + m.Groups[3].Value;
        });
        // 年后面紧跟的月：“2026年十一月”
        s = Regex.Replace(s, "([0-9]{4}年)([一二三四五六七八九十]{1,3})月", m =>
            TryMonthDay(m.Groups[2].Value, 12, out var mo) ? m.Groups[1].Value + mo + "月" : m.Value);
        return s;
    }

    private static bool TryMonthDay(string v, int max, out long n)
    {
        n = 0;
        if (v.All(char.IsAsciiDigit)) { n = long.Parse(v, CultureInfo.InvariantCulture); return n >= 1 && n <= max; }
        if (v.Contains('两')) return false;
        if (!TryParseInteger(v, out n)) return false;
        // 月、日只接受“十一”“二十三”这类读法，不接受逐位读法“一二”
        if (v.Length >= 2 && !v.Contains('十')) return false;
        return n >= 1 && n <= max;
    }

    private static string ConvertQuantities(string s)
    {
        var sb = new StringBuilder(s.Length);
        int pos = 0;
        foreach (Match m in NumRun.Matches(s))
        {
            sb.Append(s, pos, m.Index - pos);
            pos = m.Index + m.Length;
            string run = m.Value;
            string rest = s[pos..];
            string? unit = Units.FirstOrDefault(u => rest.StartsWith(u, StringComparison.Ordinal));
            // 后面紧跟英文单位（“五千mAh”“二十GB”）也视为带单位数量
            if (unit == null && rest.Length > 0 && CharUtil.IsLatin(rest[0]) && !run.Contains('万') && !run.Contains('亿')) unit = "";
            char prev = m.Index > 0 ? s[m.Index - 1] : '\0';
            if (unit == null || prev == '第' || prev == '星' || prev == '礼' || CharUtil.IsLatinOrDigit(prev) || run.StartsWith('点') || run.EndsWith('点'))
            {
                sb.Append(run);
                continue;
            }
            bool isMoney = MoneyUnits.Contains(unit);
            string? converted = null;
            if (unit is "万元" or "亿元" or "千元")
            {
                // 单位里已经带“万/亿”：“三百万元”中 run=“三百”，unit=“万元”
                if (TryFormatWithBigUnits(run, out var r) && !r.Contains('亿') && !r.Contains('万')) converted = r;
            }
            else if (run.Contains('万') || run.Contains('亿'))
            {
                if (TryFormatWithBigUnits(run, out var r)) converted = r;
            }
            else if (TryParse(run, out var v))
            {
                // 非金额的数量：只转 ≥ 10 或带小数的，避免“一台电脑”“三条建议”被改成阿拉伯数字
                bool ok = isMoney || v >= 10 || run.Contains('点');
                // 逐位读法（“一二台”）不是数量
                if (run.Length >= 2 && run.All(c => DigitValue(c) >= 0) && !run.Contains('点')) ok = false;
                if (run == "两" && !isMoney) ok = false;
                if (ok) converted = Fmt(v);
            }
            sb.Append(converted ?? run);
        }
        sb.Append(s, pos, s.Length - pos);
        return sb.ToString();
    }

    /// <summary>
    /// v1.6.0 T1-2 无单位纯小数规整（如“三点一四”→“3.14”、“零点八五”→“0.85”、“三点一零”→“3.10”）。
    /// 严格保护“下午三点”“早上九点半”“三点意见”“一点小事”“一点一滴”“三点一线”“九点一刻”“下午三点零五出发”等反例。
    /// </summary>
    private static string ConvertStandaloneDecimals(string s)
    {
        if (!s.Contains('点')) return s;
        return StandaloneDecimalRx.Replace(s, m =>
        {
            string ip = m.Groups["int"].Value;
            string fp = m.Groups["frac"].Value;
            int nextIdx = m.Index + m.Length;
            char next = nextIdx < s.Length ? s[nextIdx] : '\0';

            if (next != '\0' && (StandaloneDecimalBlockedNext.IndexOf(next) >= 0 || CharUtil.IsLatinOrDigit(next)))
                return m.Value;

            // 整数部分不允许逐位连读（如“一二点五”），只允许单数字或含十/百/千的规范读法
            if (ip.Length >= 2 && ip.All(c => DigitValue(c) >= 0))
                return m.Value;

            if (!TryParseInteger(ip, out long intPart))
                return m.Value;

            // 保护“下午三点零五出发”“上午九点零五开会”等时刻表达
            if (intPart is >= 0 and <= 24 && fp.Length == 2 && (fp[0] == '零' || fp[0] == '〇') && HasTimePrefix(s, m.Index))
                return m.Value;

            var frac = new StringBuilder(fp.Length);
            foreach (char c in fp)
            {
                int d = DigitValue(c);
                if (d < 0 || c == '两') return m.Value;
                frac.Append((char)('0' + d));
            }
            return intPart.ToString(CultureInfo.InvariantCulture) + "." + frac;
        });
    }

    private static bool HasTimePrefix(string s, int index)
    {
        foreach (var w in TimePrefixWords)
        {
            if (index >= w.Length && string.Compare(s, index - w.Length, w, 0, w.Length, StringComparison.Ordinal) == 0)
                return true;
        }
        return false;
    }

    /// <summary>
    /// v1.6.0 T1-2 连续逐位数字串规整（支持口语“幺”=1、混合数字串、11 位手机号、18 位身份证末位大写 X、5 位银行客服热线与 6–19 位账号/验证码）。
    /// </summary>
    private static string ConvertSpokenDigitRuns(string s, bool formatNumberGroups)
    {
        return SpokenDigitRunRx.Replace(s, m =>
        {
            string core = m.Groups[1].Value;
            string trailX = m.Groups[2].Value;
            int start = m.Index;
            int coreEnd = start + core.Length;
            char prev = start > 0 ? s[start - 1] : '\0';

            if (prev != '\0' && (IsSpokenDigitBlockedBoundary(prev) || CharUtil.IsLatin(prev)))
                return m.Value;

            // 转换每个字符为 0-9，并统计中文数字个数与是否含“幺”
            var digits = new char[core.Length];
            int chineseCount = 0;
            bool hasYao = false;
            for (int i = 0; i < core.Length; i++)
            {
                char ch = core[i];
                int d = SpokenDigitValue(ch);
                if (d < 0) return m.Value;
                digits[i] = (char)('0' + d);
                if (!char.IsAsciiDigit(ch)) chineseCount++;
                if (ch == '幺') hasYao = true;
            }
            string numStr = new string(digits);

            // 特例：17 位数字 + 末尾 X/x 且校验为有效 18 位中国居民身份证
            if (numStr.Length == 17 && trailX.Length == 1)
            {
                int fullEnd = start + m.Length;
                char afterX = fullEnd < s.Length ? s[fullEnd] : '\0';
                if (afterX == '\0' || (!CharUtil.IsLatinOrDigit(afterX) && !IsSpokenDigitBlockedBoundary(afterX)))
                {
                    string id18 = numStr + "X";
                    if (IsValidChinaId18(id18))
                        return formatNumberGroups ? FormatChinaId18(id18) : id18;
                }
            }

            // 非身份证末位 X：不吞并后面的 x/X，检查数字核心之后的边界
            char afterCore = coreEnd < s.Length ? s[coreEnd] : '\0';
            if (afterCore != '\0' && (IsSpokenDigitBlockedBoundary(afterCore) || CharUtil.IsLatin(afterCore)))
                return m.Value;

            if (chineseCount > 0)
            {
                bool eligible = numStr.Length >= 6
                                || (numStr.Length >= 3 && hasYao)
                                || (numStr.Length == 5 && IsKnownFiveDigitHotline(numStr));
                if (!eligible) return m.Value;
            }

            string result = numStr;
            if (formatNumberGroups && !IsMeasurementUnitStart(afterCore))
            {
                if (IsChinaMobile11(numStr))
                    result = FormatChinaMobile11(numStr);
                else if (numStr.Length == 18 && IsValidChinaId18(numStr))
                    result = FormatChinaId18(numStr);
            }

            return result + trailX;
        });
    }

    private static bool IsMeasurementUnitStart(char c) =>
        c != '\0' && "%元万亿块美港欧米吨克公千平立倍股件台套个份项条名位辆岁秒页张所".IndexOf(c) >= 0;

    private static bool IsSpokenDigitBlockedBoundary(char c) =>
        "零〇一二两三四五六七八九十百千万亿点第._".IndexOf(c) >= 0;

    private static bool IsKnownFiveDigitHotline(string s) =>
        s.StartsWith("95", StringComparison.Ordinal) ||
        s.StartsWith("100", StringComparison.Ordinal) ||
        s.StartsWith("123", StringComparison.Ordinal);

    public static bool IsChinaMobile11(string s)
    {
        if (s.Length != 11 || s[0] != '1' || s[1] < '3' || s[1] > '9') return false;
        for (int i = 2; i < 11; i++) if (!char.IsAsciiDigit(s[i])) return false;
        return true;
    }

    public static bool IsValidChinaId18(string s)
    {
        if (s.Length != 18 || s[0] < '1' || s[0] > '9') return false;
        for (int i = 1; i < 17; i++) if (!char.IsAsciiDigit(s[i])) return false;
        if (!char.IsAsciiDigit(s[17]) && s[17] != 'X') return false;
        int year = int.Parse(s.AsSpan(6, 4), CultureInfo.InvariantCulture);
        int month = int.Parse(s.AsSpan(10, 2), CultureInfo.InvariantCulture);
        int day = int.Parse(s.AsSpan(12, 2), CultureInfo.InvariantCulture);
        if (year < 1900 || year > 2099 || month < 1 || month > 12) return false;
        return day >= 1 && day <= DateTime.DaysInMonth(year, month);
    }

    private static string FormatChinaMobile11(string s) => $"{s[..3]} {s[3..7]} {s[7..]}";
    private static string FormatChinaId18(string s) => $"{s[..6]} {s[6..14]} {s[14..]}";
}
