using System.Text;

namespace VoiceInput.Text;

/// <summary>P1-2 个人热词批量导入统计与合并结果。</summary>
public sealed record HotwordImportResult(
    int Added,
    int SkippedDuplicate,
    int SkippedHeader,
    int SkippedSingleChar,
    int SkippedInvalid,
    string MergedContent,
    string DetectedEncoding);

/// <summary>P1-2 替换规则批量导入统计与合并结果。</summary>
public sealed record RuleImportResult(
    int Added,
    int SkippedDuplicate,
    int SkippedHeader,
    int SkippedConflict,
    int SkippedInvalid,
    string MergedContent,
    string DetectedEncoding);

/// <summary>
/// P1-2 个人热词与替换规则抗脏数据批量导入/导出引擎（纯函数，零外部依赖）：
/// <list type="bullet">
/// <item>编码自动识别：UTF-8 BOM / UTF-16 LE&amp;BE / 严格 UTF-8 / GBK（CP936，兼容中文 Excel 导出的 CSV）；</item>
/// <item>对抗性防护：限制文件 ≤ 5MB、拦截二进制 NUL/控制字节伪装文件、剔除零宽与双向欺骗字符（U+202A–U+202E）、拒绝纯数字/超长/自循环规则；</item>
/// <item>无损合并：保留原有个人词库注释与顺序，去重追加新词条；规则冲突不静默覆盖用户既有规则。</item>
/// </list>
/// </summary>
public static class LexiconIo
{
    public const int MaxImportBytes = 5 * 1024 * 1024; // 5 MB
    public const int MaxImportEntries = 5000;
    public const int MaxTermLength = 40;
    public const int MaxRuleTargetLength = 80;

    private static readonly HashSet<string> HotwordHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "热词", "词条", "词汇", "词语", "专词", "名称", "姓名", "人名", "机构", "术语",
        "word", "words", "hotword", "hotwords", "term", "terms", "name", "keyword", "keywords",
    };

    private static readonly HashSet<string> RuleFromHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "原词", "错误词", "错词", "误识", "源词", "替换前", "原文",
        "from", "source", "wrong", "before", "old", "pattern",
    };

    static LexiconIo()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    /// <summary>读取文件字节并自动解码（带体积上限与二进制文件拦截）。</summary>
    public static (string Text, string EncodingName) ReadFileAutoEncoding(string path)
    {
        var fi = new FileInfo(path);
        if (!fi.Exists) throw new FileNotFoundException("找不到导入文件", path);
        if (fi.Length > MaxImportBytes)
            throw new InvalidDataException($"文件过大（{fi.Length / 1048576.0:F1} MB），超过 5 MB 安全上限，请确认选择的是纯文本或 CSV 词表。");
        return DecodeBytes(File.ReadAllBytes(path));
    }

    /// <summary>自动识别 UTF-8 / UTF-16 / GBK 并拦截二进制伪装文件。</summary>
    public static (string Text, string EncodingName) DecodeBytes(byte[]? raw)
    {
        if (raw == null || raw.Length == 0) return ("", "UTF-8");
        if (raw.Length > MaxImportBytes)
            throw new InvalidDataException($"内容过大（{raw.Length / 1048576.0:F1} MB），超过 5 MB 安全上限。");

        // 1) 显式 BOM 识别
        if (raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF)
        {
            AssertNotBinary(raw, 3);
            return (new UTF8Encoding(false, throwOnInvalidBytes: false).GetString(raw, 3, raw.Length - 3), "UTF-8 BOM");
        }
        if (raw.Length >= 2 && raw[0] == 0xFF && raw[1] == 0xFE)
        {
            if (raw.Length >= 4 && raw[2] == 0x00 && raw[3] == 0x00)
                return (Encoding.UTF32.GetString(raw, 4, raw.Length - 4), "UTF-32 LE");
            return (Encoding.Unicode.GetString(raw, 2, raw.Length - 2), "UTF-16 LE");
        }
        if (raw.Length >= 2 && raw[0] == 0xFE && raw[1] == 0xFF)
            return (Encoding.BigEndianUnicode.GetString(raw, 2, raw.Length - 2), "UTF-16 BE");

        // 2) 非 UTF-16 文件禁止出现 NUL 字节或高比例二进制控制字节（防把 exe/png/zip 改名 .txt 导入）
        AssertNotBinary(raw, 0);

        // 3) 优先严格 UTF-8
        try
        {
            var utf8Strict = new UTF8Encoding(false, throwOnInvalidBytes: true);
            return (utf8Strict.GetString(raw), "UTF-8");
        }
        catch (DecoderFallbackException)
        {
            // 4) 回退中文 Windows Excel 默认 GBK (CP936)
            var gbk = Encoding.GetEncoding(936);
            return (gbk.GetString(raw), "GBK");
        }
    }

    private static void AssertNotBinary(byte[] raw, int offset)
    {
        int checkLen = Math.Min(raw.Length, offset + 65536);
        int suspicious = 0;
        int total = Math.Max(1, checkLen - offset);
        for (int i = offset; i < checkLen; i++)
        {
            byte b = raw[i];
            if (b == 0x00)
                throw new InvalidDataException("检测到二进制文件内容（含 NUL 字节），仅支持 UTF-8 / GBK 纯文本或 CSV 词表。");
            if (b < 0x09 || (b >= 0x0E && b <= 0x1F)) suspicious++;
        }
        if ((double)suspicious / total > 0.10)
            throw new InvalidDataException("检测到大量不可打印控制字节，文件可能不是有效的文本词表。");
    }

    /// <summary>导入热词并无损去重合并到现有个人热词文本中。</summary>
    public static HotwordImportResult ImportHotwords(string existingContent, string importedText, bool isTabular = false, string encodingName = "UTF-8")
    {
        existingContent ??= "";
        var existingList = Lexicon.ParseHotwords(existingContent);
        var seen = new HashSet<string>(existingList, StringComparer.Ordinal);
        var toAdd = new List<string>();
        int dup = 0, header = 0, single = 0, invalid = 0;

        bool firstNonEmptySeen = false;
        foreach (var rawLine in SplitLines(importedText))
        {
            var line = SanitizeLine(rawLine);
            if (line.Length == 0 || line.StartsWith('#')) continue;

            // 首条有效行若命中常见表头（如 “热词” 或 “姓名,部门”），自动跳过并判定为表格格式
            if (!firstNonEmptySeen)
            {
                firstNonEmptySeen = true;
                var cols0 = ParseDelimitedLine(line, out bool hasDelim);
                if (cols0.Count > 0 && HotwordHeaders.Contains(SanitizeToken(cols0[0])))
                {
                    header++;
                    if (hasDelim) isTabular = true;
                    continue;
                }
            }

            IEnumerable<string> candidates;
            if (isTabular)
            {
                var cols = ParseDelimitedLine(line, out _);
                candidates = cols.Count > 0 ? new[] { cols[0] } : Array.Empty<string>();
            }
            else if (line.Contains('\t'))
            {
                var cols = ParseDelimitedLine(line, out _);
                candidates = cols.Count > 0 ? new[] { cols[0] } : Array.Empty<string>();
            }
            else if (line.IndexOfAny(new[] { '、', '，', ';', '；' }) >= 0)
            {
                // 支持用户直接把微信/文档里用顿号或中文逗号分隔的一行热词导入
                candidates = line.Split(new[] { '、', '，', ';', '；' }, StringSplitOptions.RemoveEmptyEntries);
            }
            else if (line.Contains(','))
            {
                var cols = ParseDelimitedLine(line, out _);
                // 若像“词1,词2,词3”且每列都像短词，优先当多词行？稳妥起见：若列数 == 2 且第 2 列像说明/数字/长句，取第 1 列；否则拆全部有效词
                if (cols.Count == 2 && (cols[1].Length > 12 || IsAllDigitsOrSymbols(cols[1])))
                    candidates = new[] { cols[0] };
                else
                    candidates = cols;
            }
            else
            {
                candidates = new[] { line };
            }

            foreach (var rawCand in candidates)
            {
                var w = SanitizeToken(rawCand);
                if (w.Length == 0 || w.StartsWith('#')) continue;
                if (HotwordHeaders.Contains(w) && toAdd.Count == 0 && dup == 0) { header++; continue; }
                if (w.Length == 1) { single++; continue; }
                if (w.Length > MaxTermLength || !ContainsCjkOrLatin(w) || IsAllDigitsOrSymbols(w)) { invalid++; continue; }
                if (toAdd.Count >= MaxImportEntries) { invalid++; continue; }
                if (!seen.Add(w)) { dup++; continue; }
                toAdd.Add(w);
            }
        }

        var merged = AppendLinesPreservingExisting(existingContent, toAdd, "# 个人热词：一行一个，# 开头为注释，空行忽略\n");
        return new HotwordImportResult(toAdd.Count, dup, header, single, invalid, merged, encodingName);
    }

    /// <summary>导入替换规则（兼容 “原词 = 目标词” 以及 CSV/TSV 两列 “原词,目标词”），冲突时不静默覆盖既有规则。</summary>
    public static RuleImportResult ImportRules(string existingContent, string importedText, string encodingName = "UTF-8")
    {
        existingContent ??= "";
        var existingRules = Lexicon.ParseRules(existingContent);
        var existingMap = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var r in existingRules) existingMap[r.From] = r.To;

        var toAdd = new List<string>();
        int dup = 0, header = 0, conflict = 0, invalid = 0;
        bool firstNonEmptySeen = false;

        foreach (var rawLine in SplitLines(importedText))
        {
            var line = SanitizeLine(rawLine);
            if (line.Length == 0 || line.StartsWith('#')) continue;

            string from, to;
            int eq = line.IndexOf('=');
            if (eq > 0)
            {
                from = SanitizeToken(line[..eq]);
                to = SanitizeToken(line[(eq + 1)..]);
            }
            else
            {
                var cols = ParseDelimitedLine(line, out bool hasDelim);
                if (!hasDelim || cols.Count < 2)
                {
                    if (!firstNonEmptySeen && cols.Count > 0 && RuleFromHeaders.Contains(SanitizeToken(cols[0])))
                    {
                        firstNonEmptySeen = true;
                        header++;
                    }
                    else invalid++;
                    continue;
                }
                from = SanitizeToken(cols[0]);
                to = SanitizeToken(cols[1]);
            }

            if (!firstNonEmptySeen)
            {
                firstNonEmptySeen = true;
                if (RuleFromHeaders.Contains(from)) { header++; continue; }
            }

            if (from.Length == 0 || from.Length > MaxTermLength || to.Length > MaxRuleTargetLength || string.Equals(from, to, StringComparison.Ordinal))
            {
                invalid++;
                continue;
            }
            if (toAdd.Count >= MaxImportEntries) { invalid++; continue; }

            if (existingMap.TryGetValue(from, out var prevTo))
            {
                if (string.Equals(prevTo, to, StringComparison.Ordinal)) dup++;
                else conflict++;
                continue;
            }

            existingMap[from] = to;
            toAdd.Add($"{from} = {to}");
        }

        var merged = AppendLinesPreservingExisting(existingContent, toAdd, "# 替换规则：原词 = 目标词\n# 例如：毫安时 = mAh\n");
        return new RuleImportResult(toAdd.Count, dup, header, conflict, invalid, merged, encodingName);
    }

    public static string ExportHotwords(IEnumerable<string> words)
    {
        var sb = new StringBuilder();
        sb.Append("# typeoffline 个人热词导出表（UTF-8，一行一个）\n");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var w in words)
        {
            var t = SanitizeToken(w);
            if (t.Length >= 2 && seen.Add(t)) sb.Append(t).Append('\n');
        }
        return sb.ToString();
    }

    public static string ExportRules(IEnumerable<ReplaceRule> rules)
    {
        var sb = new StringBuilder();
        sb.Append("# typeoffline 强制替换规则导出表（UTF-8，每行：原词 = 目标词）\n");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in rules)
        {
            var from = SanitizeToken(r.From);
            var to = SanitizeToken(r.To);
            if (from.Length > 0 && !string.Equals(from, to, StringComparison.Ordinal) && seen.Add(from))
                sb.Append(from).Append(" = ").Append(to).Append('\n');
        }
        return sb.ToString();
    }

    private static string AppendLinesPreservingExisting(string existing, List<string> newLines, string defaultHeader)
    {
        if (newLines.Count == 0) return existing;
        var sb = new StringBuilder(existing.Length + newLines.Count * 16);
        if (string.IsNullOrWhiteSpace(existing))
        {
            sb.Append(defaultHeader);
        }
        else
        {
            sb.Append(existing);
            if (!existing.EndsWith('\n')) sb.Append('\n');
        }
        foreach (var l in newLines) sb.Append(l).Append('\n');
        return sb.ToString();
    }

    private static IEnumerable<string> SplitLines(string? s) =>
        (s ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

    private static string SanitizeLine(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
        {
            if (IsForbiddenControlOrBidi(c)) continue;
            sb.Append(c);
        }
        return sb.ToString().Trim();
    }

    private static string SanitizeToken(string s)
    {
        s = SanitizeLine(s);
        if (s.Length >= 2 && s[0] == '"' && s[^1] == '"') s = s[1..^1].Replace("\"\"", "\"").Trim();
        return string.Join(' ', s.Split(new[] { ' ', '\t', '　' }, StringSplitOptions.RemoveEmptyEntries));
    }

    private static bool IsForbiddenControlOrBidi(char c)
    {
        if (c == '\t') return false;
        if (c < 0x20 || c == 0x7F) return true;
        // 零宽与 Unicode 双向文本欺骗字符
        if (c is '\uFEFF' or (>= '\u200B' and <= '\u200F') or (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069'))
            return true;
        return false;
    }

    private static bool ContainsCjkOrLatin(string s)
    {
        foreach (char c in s)
            if (CharUtil.IsCjk(c) || CharUtil.IsLatin(c)) return true;
        return false;
    }

    private static bool IsAllDigitsOrSymbols(string s)
    {
        foreach (char c in s)
            if (CharUtil.IsCjk(c) || CharUtil.IsLatin(c)) return false;
        return true;
    }

    /// <summary>RFC-4180 兼容 CSV/TSV 单行解析（支持双引号转义与内含逗号）。</summary>
    public static List<string> ParseDelimitedLine(string line, out bool hasDelimiter)
    {
        hasDelimiter = false;
        char delim = line.Contains('\t') ? '\t' : ',';
        var cols = new List<string>();
        var cur = new StringBuilder();
        bool inQuotes = false;

        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < line.Length && line[i + 1] == '"') { cur.Append('"'); i++; }
                    else inQuotes = false;
                }
                else cur.Append(c);
            }
            else
            {
                if (c == '"' && cur.Length == 0) inQuotes = true;
                else if (c == delim)
                {
                    hasDelimiter = true;
                    cols.Add(cur.ToString().Trim());
                    cur.Clear();
                }
                else cur.Append(c);
            }
        }
        cols.Add(cur.ToString().Trim());
        return cols;
    }
}
