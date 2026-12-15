using System.Collections.Concurrent;
using System.Text;

namespace VoiceInput.Text;

/// <summary>一次替换的记录（用于测试与基准统计误替换）。</summary>
public sealed record HotwordReplacement(int Index, string Original, string Hotword, double Similarity);

/// <summary>
/// v2.3.0 紧凑整型音节编码（零字符串比较、供 HotwordCorrector 与 PhoneticCandidateIndex 共用）：
/// 将声母、韵母、粗粒度模糊韵母与声调编码为 byte 编号，内层循环纯整型查表，5,000 词热词匹配提速 ~1,000×（161ms → &lt;0.2ms）。
/// </summary>
internal readonly record struct EncodedSyllable(byte InitialId, byte FinalId, byte CoarseFinalId, byte Tone);

internal static class SyllableCodec
{
    // 声母编号（0 = 零声母）
    private static readonly Dictionary<string, byte> InitialMap = new(StringComparer.Ordinal)
    {
        [""] = 0, ["b"] = 1, ["p"] = 2, ["m"] = 3, ["f"] = 4, ["d"] = 5, ["t"] = 6,
        ["n"] = 7, ["l"] = 8, ["g"] = 9, ["k"] = 10, ["h"] = 11, ["j"] = 12, ["q"] = 13,
        ["x"] = 14, ["zh"] = 15, ["ch"] = 16, ["sh"] = 17, ["r"] = 18, ["z"] = 19, ["c"] = 20, ["s"] = 21,
    };

    // 预计算模糊声母对称表（24×24 = 576 字节，L1 Cache 常驻）
    private static readonly bool[,] FuzzyIniTable = BuildFuzzyInitialTable();

    private static readonly object FinalGate = new();
    private static readonly Dictionary<string, byte> FinalMap = new(StringComparer.Ordinal) { [""] = 0 };
    private static readonly Dictionary<string, byte> CoarseFinalMap = new(StringComparer.Ordinal) { [""] = 0 };
    private static byte _nextFinalId = 1;
    private static byte _nextCoarseFinalId = 1;
    private static readonly ConcurrentDictionary<Syllable, EncodedSyllable> Cache = new();

    private static bool[,] BuildFuzzyInitialTable()
    {
        var t = new bool[24, 24];
        for (int i = 0; i < 24; i++) t[i, i] = true;
        void Pair(string a, string b)
        {
            byte ia = InitialMap[a], ib = InitialMap[b];
            t[ia, ib] = true;
            t[ib, ia] = true;
        }
        Pair("z", "zh");
        Pair("c", "ch");
        Pair("s", "sh");
        Pair("n", "l");
        Pair("f", "h");
        Pair("r", "l");
        return t;
    }

    public static EncodedSyllable Encode(Syllable s) => Cache.GetOrAdd(s, static syl =>
    {
        byte ini = InitialMap.TryGetValue(syl.Initial, out var iid) ? iid : (byte)23;
        byte fin, cfin;
        var normFin = NormalizeCoarseFinal(syl.Final);
        lock (FinalGate)
        {
            if (!FinalMap.TryGetValue(syl.Final, out fin))
                FinalMap[syl.Final] = fin = _nextFinalId < 250 ? _nextFinalId++ : (byte)250;
            if (!CoarseFinalMap.TryGetValue(normFin, out cfin))
                CoarseFinalMap[normFin] = cfin = _nextCoarseFinalId < 250 ? _nextCoarseFinalId++ : (byte)250;
        }
        return new EncodedSyllable(ini, fin, cfin, (byte)Math.Clamp(syl.Tone, 0, 5));
    });

    public static EncodedSyllable[] EncodeAll(Syllable[] syllables)
    {
        if (syllables.Length == 0) return Array.Empty<EncodedSyllable>();
        var arr = new EncodedSyllable[syllables.Length];
        for (int i = 0; i < syllables.Length; i++) arr[i] = Encode(syllables[i]);
        return arr;
    }

    public static byte[] DistinctCoarseFinals(EncodedSyllable[] enc)
    {
        if (enc.Length == 0) return Array.Empty<byte>();
        if (enc.Length == 1) return new[] { enc[0].CoarseFinalId };
        // 大多数多音字只有 2–3 个读音，用轻量栈扫描去重零 HashSet 分配
        Span<byte> tmp = stackalloc byte[Math.Min(enc.Length, 16)];
        int count = 0;
        for (int i = 0; i < enc.Length && count < tmp.Length; i++)
        {
            byte cf = enc[i].CoarseFinalId;
            bool exists = false;
            for (int j = 0; j < count; j++) if (tmp[j] == cf) { exists = true; break; }
            if (!exists) tmp[count++] = cf;
        }
        return tmp[..count].ToArray();
    }

    /// <summary>打包倒排桶键：(length &lt;&lt; 16) | (coarseFinal0 &lt;&lt; 8) | coarseFinal1。</summary>
    public static int PackBucketKey(int length, byte cf0, byte cf1) => (length << 16) | (cf0 << 8) | cf1;

    /// <summary>两个编码音节的相似度（与 HotwordCorrector.SyllableSimilarity 数学 100% 等价）。</summary>
    public static double Similarity(EncodedSyllable a, EncodedSyllable b)
    {
        bool sameIni = a.InitialId == b.InitialId;
        bool sameFin = a.FinalId == b.FinalId;
        bool sameTone = a.Tone == b.Tone;
        if (sameIni && sameFin) return sameTone ? 1.0 : (a.Tone == 5 || b.Tone == 5 ? 0.95 : 0.9);
        bool fuzzyIni = sameIni || (a.InitialId < 24 && b.InitialId < 24 && FuzzyIniTable[a.InitialId, b.InitialId]);
        bool fuzzyFin = sameFin || a.CoarseFinalId == b.CoarseFinalId;
        if (fuzzyIni && fuzzyFin && (sameIni || sameFin)) return sameTone ? 0.8 : 0.75;
        return 0;
    }

    public static double Best(EncodedSyllable[] xs, EncodedSyllable[] ys, out bool exactPinyin, out bool sameIniFin)
    {
        double best = 0;
        exactPinyin = false;
        sameIniFin = false;
        for (int i = 0; i < xs.Length; i++)
        {
            var x = xs[i];
            for (int j = 0; j < ys.Length; j++)
            {
                var y = ys[j];
                double s = Similarity(x, y);
                if (s > best) best = s;
                if (s >= 1.0) exactPinyin = true;
                if (x.InitialId == y.InitialId && x.FinalId == y.FinalId) sameIniFin = true;
            }
        }
        return best;
    }

    /// <summary>R-03：跨声母同韵母得分（数学等价于 HotwordCorrector.SameFinalCrossInitialScore）。</summary>
    public static double SameFinalCrossInitial(EncodedSyllable[] xs, EncodedSyllable[] ys)
    {
        double best = 0;
        for (int i = 0; i < xs.Length; i++)
        {
            var x = xs[i];
            if (x.FinalId == 0) continue;
            for (int j = 0; j < ys.Length; j++)
            {
                var y = ys[j];
                if (x.FinalId == y.FinalId)
                {
                    double s = x.Tone == y.Tone ? 0.45 : (x.Tone == 5 || y.Tone == 5 ? 0.40 : 0.35);
                    if (s > best) best = s;
                }
            }
        }
        return best;
    }

    public static string NormalizeCoarseFinal(string f) => f switch
    {
        "ang" => "an",
        "eng" => "en",
        "ing" => "in",
        "iang" => "ian",
        "uang" => "uan",
        _ => f,
    };
}

/// <summary>
/// FR-23 / v2.3.0 整型音节倒排索引拼音模糊替换（5,000 热词匹配 &lt; 0.2ms，输出与全量扫描 100% 数学等价）：
/// <list type="bullet">
/// <item>只有 1 个汉字的热词不参与模糊替换。</item>
/// <item>热词带英文后缀/前缀时（“泛微 OA”），要求文本中对应位置也有该英文（不区分大小写），整体替换。</item>
/// <item>被匹配片段本身是常用词（如“范围”“数字化”）且热词没有英文后缀时，只在声母、韵母、声调完全一致时才替换。</item>
/// <item>2 字热词要求每个音节声母、韵母都相同，最多 1 个声调不同。</item>
/// </list>
/// 纯函数实现：构造后不可变，可在多线程中共享。
/// </summary>
public sealed class HotwordCorrector
{
    private sealed class Entry
    {
        public required int Id;
        public required string Text;          // 规范写法，如“泛微 OA”
        public required string Core;          // 汉字核心部分，如“泛微”
        public required string LatinPrefix;   // 前缀英文（去空格），如“”
        public required string LatinSuffix;   // 后缀英文（去空格），如“OA”
        public required EncodedSyllable[][] EncodedReadings;
    }

    private readonly List<Entry> _entries;
    private readonly Dictionary<int, List<Entry>> _phoneticBuckets = new();
    private readonly Dictionary<char, List<Entry>> _exactByFirstChar = new();
    private readonly List<Entry> _latinSuffixEntries = new();
    private readonly int[] _lengths;
    private readonly PinyinTable _pinyin;
    private readonly CommonWords _common;
    public double Threshold { get; }

    public HotwordCorrector(IEnumerable<string> hotwords, double threshold = 0.85,
                            PinyinTable? pinyin = null, CommonWords? common = null)
    {
        _pinyin = pinyin ?? PinyinTable.Default;
        _common = common ?? CommonWords.Default;
        Threshold = threshold;
        _entries = new List<Entry>();
        foreach (var hw in hotwords)
        {
            var e = Build(hw);
            if (e != null) _entries.Add(e);
        }
        // 长的热词优先
        _entries.Sort((a, b) => b.Core.Length.CompareTo(a.Core.Length));

        var lengthSet = new HashSet<int>();
        for (int idx = 0; idx < _entries.Count; idx++)
        {
            var e = _entries[idx];
            e.Id = idx;
            lengthSet.Add(e.Core.Length);

            // 1) 首字精确索引（供 O(L) lockedLen 与英文后缀规范化）
            char firstChar = e.Core[0];
            if (!_exactByFirstChar.TryGetValue(firstChar, out var exactList))
            {
                exactList = new List<Entry>(2);
                _exactByFirstChar[firstChar] = exactList;
            }
            exactList.Add(e);
            if (e.LatinSuffix.Length > 0) _latinSuffixEntries.Add(e);

            // 2) (词长, 首字粗韵母, 次字粗韵母) 整型倒排桶：
            //    由于 SyllableSimilarity>0 与 SameFinalCrossInitial>0 均严格要求同粗韵母，此索引 100% 无漏召回。
            var cf0s = SyllableCodec.DistinctCoarseFinals(e.EncodedReadings[0]);
            var cf1s = SyllableCodec.DistinctCoarseFinals(e.EncodedReadings[1]);
            for (int a = 0; a < cf0s.Length; a++)
            {
                for (int b = 0; b < cf1s.Length; b++)
                {
                    int key = SyllableCodec.PackBucketKey(e.Core.Length, cf0s[a], cf1s[b]);
                    if (!_phoneticBuckets.TryGetValue(key, out var bucket))
                    {
                        bucket = new List<Entry>(4);
                        _phoneticBuckets[key] = bucket;
                    }
                    bucket.Add(e);
                }
            }
        }
        _lengths = lengthSet.OrderByDescending(x => x).ToArray();
    }

    private Entry? Build(string hw)
    {
        var t = hw.Trim();
        int first = -1, last = -1;
        for (int i = 0; i < t.Length; i++)
            if (CharUtil.IsCjk(t[i])) { if (first < 0) first = i; last = i; }
        if (first < 0) return null; // 纯英文热词不做拼音匹配
        string core = t[first..(last + 1)];
        if (core.Any(c => !CharUtil.IsCjk(c))) return null; // 中间夹英文的热词不做模糊匹配
        if (core.Length < 2) return null;                    // FR-23 单字热词不参与
        var encoded = new EncodedSyllable[core.Length][];
        for (int i = 0; i < core.Length; i++)
        {
            var r = _pinyin.Get(core[i]);
            if (r.Length == 0) return null;
            encoded[i] = SyllableCodec.EncodeAll(r);
        }
        return new Entry
        {
            Id = 0,
            Text = t,
            Core = core,
            LatinPrefix = new string(t[..first].Where(c => !char.IsWhiteSpace(c)).ToArray()),
            LatinSuffix = new string(t[(last + 1)..].Where(c => !char.IsWhiteSpace(c)).ToArray()),
            EncodedReadings = encoded,
        };
    }

    /// <summary>两个音节的相似度。</summary>
    public static double SyllableSimilarity(Syllable a, Syllable b) =>
        SyllableCodec.Similarity(SyllableCodec.Encode(a), SyllableCodec.Encode(b));

    /// <summary>R-03：跨声母但同韵母（如 kù/mù）的近音得分，仅用于 ≥4 字长专词单字容错。</summary>
    public static double SameFinalCrossInitialScore(Syllable[] xs, Syllable[] ys) =>
        SyllableCodec.SameFinalCrossInitial(SyllableCodec.EncodeAll(xs), SyllableCodec.EncodeAll(ys));

    /// <summary>对文本做热词替换，返回新文本；replacements 返回每一处替换。</summary>
    public string Correct(string text, List<HotwordReplacement>? replacements = null)
    {
        if (string.IsNullOrEmpty(text) || _entries.Count == 0) return text ?? "";
        int n = text.Length;
        var readings = new EncodedSyllable[n][];
        var coarseFinals = new byte[n][];
        for (int i = 0; i < n; i++)
        {
            if (CharUtil.IsCjk(text[i]))
            {
                var r = _pinyin.Get(text[i]);
                if (r.Length > 0)
                {
                    var enc = SyllableCodec.EncodeAll(r);
                    readings[i] = enc;
                    coarseFinals[i] = SyllableCodec.DistinctCoarseFinals(enc);
                }
                else
                {
                    readings[i] = Array.Empty<EncodedSyllable>();
                    coarseFinals[i] = Array.Empty<byte>();
                }
            }
            else
            {
                readings[i] = Array.Empty<EncodedSyllable>();
                coarseFinals[i] = Array.Empty<byte>();
            }
        }

        // 1) O(L) 首字索引标记已精确出现的热词受保护区间（仅允许更长复合热词在不改动已正确字的前提下修复前后缀）
        var lockedLen = new int[n];
        var spanText = text.AsSpan();
        for (int i = 0; i < n; i++)
        {
            if (!_exactByFirstChar.TryGetValue(text[i], out var exacts)) continue;
            for (int m = 0; m < exacts.Count; m++)
            {
                var e = exacts[m];
                int len = e.Core.Length;
                if (i + len <= n && spanText.Slice(i, len).SequenceEqual(e.Core.AsSpan()))
                {
                    for (int k = i; k < i + len; k++)
                        if (len > lockedLen[k]) lockedLen[k] = len;
                }
            }
        }

        // 2) O(L × 局部同韵桶) 倒排候选匹配（用局部 stamp 数组去重多音字，零 HashSet 分配）
        var candidates = new List<(int start, int end, Entry e, double sim, string replacement)>();
        var stamp = new int[_entries.Count];
        int currentStamp = 0;

        foreach (int len in _lengths)
        {
            if (len > n) continue;
            for (int i = 0; i + len <= n; i++)
            {
                var cf0s = coarseFinals[i];
                if (cf0s.Length == 0) continue;
                var cf1s = coarseFinals[i + 1];
                if (cf1s.Length == 0) continue;

                // 快速校验窗口内全为有读音汉字
                bool spanHasReadings = true;
                for (int k = 2; k < len; k++)
                {
                    if (readings[i + k].Length == 0) { spanHasReadings = false; break; }
                }
                if (!spanHasReadings) continue;

                currentStamp++;
                string? frag = null;

                for (int a = 0; a < cf0s.Length; a++)
                {
                    for (int b = 0; b < cf1s.Length; b++)
                    {
                        int key = SyllableCodec.PackBucketKey(len, cf0s[a], cf1s[b]);
                        if (!_phoneticBuckets.TryGetValue(key, out var bucket)) continue;

                        for (int bi = 0; bi < bucket.Count; bi++)
                        {
                            var e = bucket[bi];
                            if (stamp[e.Id] == currentStamp) continue;
                            stamp[e.Id] = currentStamp;

                            // 精确热词保护校验
                            bool lockOk = true;
                            for (int k = 0; k < len; k++)
                            {
                                int lk = lockedLen[i + k];
                                if (lk > 0 && (lk >= len || text[i + k] != e.Core[k])) { lockOk = false; break; }
                            }
                            if (!lockOk) continue;

                            if (spanText.Slice(i, len).SequenceEqual(e.Core.AsSpan())) continue;

                            double sum = 0;
                            bool allExact = true;
                            int toneDiff = 0;
                            bool allIniFin = true;
                            int crossInitialCount = 0;
                            bool ok = true;

                            for (int k = 0; k < len; k++)
                            {
                                double s = SyllableCodec.Best(readings[i + k], e.EncodedReadings[k], out bool exact, out bool iniFin);
                                if (s == 0)
                                {
                                    // R-03：仅对 ≥4 字长专词放行最多 1 个“同韵异声母”近音字（如 司库平台 vs 私募平台），2–3 字短词保持严格否决
                                    if (len >= 4 && crossInitialCount == 0)
                                    {
                                        double sf = SyllableCodec.SameFinalCrossInitial(readings[i + k], e.EncodedReadings[k]);
                                        if (sf > 0)
                                        {
                                            crossInitialCount++;
                                            sum += sf;
                                            allExact = false;
                                            allIniFin = false;
                                            continue;
                                        }
                                    }
                                    ok = false;
                                    break;
                                }
                                sum += s;
                                if (!exact) allExact = false;
                                if (!iniFin) allIniFin = false;
                                if (!exact && iniFin) toneDiff++;
                            }
                            if (!ok) continue;

                            double sim = sum / len;
                            if (sim < Threshold) continue;

                            bool hasLatin = e.LatinSuffix.Length > 0 || e.LatinPrefix.Length > 0;
                            if (len == 2 && !hasLatin && (!allIniFin || toneDiff > 1)) continue;
                            frag ??= text.Substring(i, len);
                            if (!hasLatin && _common.Contains(frag) && !allExact) continue;
                            if (crossInitialCount > 0 && _common.Contains(frag)) continue;

                            int start = i, end = i + len;
                            if (e.LatinSuffix.Length > 0)
                            {
                                if (!MatchLatinAfter(text, end, e.LatinSuffix, out int sufEnd)) continue;
                                end = sufEnd;
                            }
                            if (e.LatinPrefix.Length > 0)
                            {
                                if (!MatchLatinBefore(text, start, e.LatinPrefix, out int preStart)) continue;
                                start = preStart;
                            }
                            candidates.Add((start, end, e, sim, e.Text));
                        }
                    }
                }
            }
        }

        if (candidates.Count == 0) return NormalizeExactLatin(text);

        // 选互不重叠的最佳候选：相似度高优先，其次热词长，再次词典原序（确定性保序）
        candidates.Sort((a, b) =>
        {
            int c = b.sim.CompareTo(a.sim);
            if (c != 0) return c;
            int lc = b.e.Core.Length.CompareTo(a.e.Core.Length);
            return lc != 0 ? lc : a.e.Id.CompareTo(b.e.Id);
        });
        var used = new bool[n];
        var chosen = new List<(int start, int end, Entry e, double sim, string replacement)>();
        foreach (var c in candidates)
        {
            bool free = true;
            for (int k = c.start; k < c.end; k++) if (used[k]) { free = false; break; }
            if (!free) continue;
            for (int k = c.start; k < c.end; k++) used[k] = true;
            chosen.Add(c);
        }
        chosen.Sort((a, b) => a.start.CompareTo(b.start));
        var sb = new StringBuilder(n + 8);
        int pos = 0;
        foreach (var c in chosen)
        {
            sb.Append(text, pos, c.start - pos);
            sb.Append(c.replacement);
            replacements?.Add(new HotwordReplacement(c.start, text[c.start..c.end], c.e.Text, c.sim));
            pos = c.end;
        }
        sb.Append(text, pos, n - pos);
        return NormalizeExactLatin(sb.ToString());
    }

    /// <summary>已经认对汉字的带英文热词，把英文部分规范成热词写法（“泛微oa”→“泛微 OA”）。</summary>
    private string NormalizeExactLatin(string text)
    {
        if (_latinSuffixEntries.Count == 0) return text;
        for (int m = 0; m < _latinSuffixEntries.Count; m++)
        {
            var e = _latinSuffixEntries[m];
            int idx = 0;
            while ((idx = text.IndexOf(e.Core, idx, StringComparison.Ordinal)) >= 0)
            {
                int end = idx + e.Core.Length;
                if (e.LatinPrefix.Length == 0 && MatchLatinAfter(text, end, e.LatinSuffix, out int sufEnd))
                {
                    text = text[..idx] + e.Text + text[sufEnd..];
                    idx += e.Text.Length;
                }
                else idx = end;
            }
        }
        return text;
    }

    private static bool MatchLatinAfter(string text, int pos, string latin, out int end)
    {
        end = pos;
        int i = pos;
        while (i < text.Length && text[i] == ' ') i++;
        int j = 0;
        while (i < text.Length && j < latin.Length)
        {
            if (text[i] == ' ') { i++; continue; }
            if (char.ToUpperInvariant(text[i]) != char.ToUpperInvariant(latin[j])) return false;
            i++; j++;
        }
        if (j < latin.Length) return false;
        if (i < text.Length && CharUtil.IsLatin(text[i])) return false; // “OAX” 不算
        end = i;
        return true;
    }

    private static bool MatchLatinBefore(string text, int pos, string latin, out int start)
    {
        start = pos;
        int i = pos - 1;
        while (i >= 0 && text[i] == ' ') i--;
        int j = latin.Length - 1;
        while (i >= 0 && j >= 0)
        {
            if (text[i] == ' ') { i--; continue; }
            if (char.ToUpperInvariant(text[i]) != char.ToUpperInvariant(latin[j])) return false;
            i--; j--;
        }
        if (j >= 0) return false;
        if (i >= 0 && CharUtil.IsLatin(text[i])) return false;
        start = i + 1;
        return true;
    }
}
