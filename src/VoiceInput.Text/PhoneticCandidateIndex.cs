namespace VoiceInput.Text;

/// <summary>
/// R-05 / v2.3.0 整型音韵倒排候选召回器（纯函数，构造后不可变，多线程安全）：
/// 为企业词库 + 个人词库 + 本地学到的专词（含 2 字词如“司库”）+ 本次会话实体池 + 随包内置热词建立整型粗韵母倒排索引，
/// 在识别后 &lt;0.2ms 内召回与 ASR 原稿中片段同音/同韵近音的 Top-K 候选专词，供本地 1.5B 纠错模型结合语境择优纠偏。
/// </summary>
public sealed class PhoneticCandidateIndex
{
    private sealed class Item
    {
        public required int Id;
        public required string Text;
        public required string Core;
        public required EncodedSyllable[][] Readings;
        public required int Priority; // 越小优先级越高（会话实体 > 企业 > 个人 > 本地记忆 > 内置默认）
    }

    public static PhoneticCandidateIndex Empty { get; } = new(Array.Empty<string>());

    private readonly PinyinTable _pinyin;
    private readonly Dictionary<int, List<Item>> _buckets = new();
    private readonly int[] _lengths;

    public int Count { get; }

    public PhoneticCandidateIndex(IEnumerable<string> words, PinyinTable? pinyin = null)
    {
        _pinyin = pinyin ?? PinyinTable.Default;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var lengths = new HashSet<int>();
        int prio = 0;

        foreach (var raw in words)
        {
            var t = (raw ?? "").Trim();
            if (t.Length < 2 || !seen.Add(t)) continue;
            int first = -1, last = -1;
            for (int i = 0; i < t.Length; i++)
                if (CharUtil.IsCjk(t[i])) { if (first < 0) first = i; last = i; }
            if (first < 0) continue;
            var core = t[first..(last + 1)];
            if (core.Length is < 2 or > 10 || core.Any(c => !CharUtil.IsCjk(c))) continue;

            var readings = new EncodedSyllable[core.Length][];
            bool ok = true;
            for (int i = 0; i < core.Length; i++)
            {
                var r = _pinyin.Get(core[i]);
                if (r.Length == 0) { ok = false; break; }
                readings[i] = SyllableCodec.EncodeAll(r);
            }
            if (!ok) continue;

            var item = new Item { Id = Count, Text = t, Core = core, Readings = readings, Priority = prio++ };
            lengths.Add(core.Length);
            Count++;

            // 按前两字的粗粒度整型韵母建桶，支持多音字多桶挂载
            var f0s = SyllableCodec.DistinctCoarseFinals(readings[0]);
            var f1s = SyllableCodec.DistinctCoarseFinals(readings[1]);
            for (int a = 0; a < f0s.Length; a++)
            {
                for (int b = 0; b < f1s.Length; b++)
                {
                    int key = SyllableCodec.PackBucketKey(core.Length, f0s[a], f1s[b]);
                    if (!_buckets.TryGetValue(key, out var list))
                    {
                        list = new List<Item>(4);
                        _buckets[key] = list;
                    }
                    if (!list.Contains(item)) list.Add(item);
                }
            }
        }
        _lengths = lengths.OrderByDescending(x => x).ToArray();
    }

    /// <summary>从原文中召回与任意片段读音相近（含跨声母同韵如“私募↔司库”）的 Top-K 候选专词。</summary>
    public List<string> Recall(string? text, int maxCandidates = 5)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(text) || _lengths.Length == 0 || maxCandidates <= 0) return result;

        int n = text.Length;
        var readings = new EncodedSyllable[n][];
        var finals = new byte[n][];
        for (int i = 0; i < n; i++)
        {
            if (CharUtil.IsCjk(text[i]))
            {
                var r = _pinyin.Get(text[i]);
                if (r.Length > 0)
                {
                    var enc = SyllableCodec.EncodeAll(r);
                    readings[i] = enc;
                    finals[i] = SyllableCodec.DistinctCoarseFinals(enc);
                }
                else
                {
                    readings[i] = Array.Empty<EncodedSyllable>();
                    finals[i] = Array.Empty<byte>();
                }
            }
            else
            {
                readings[i] = Array.Empty<EncodedSyllable>();
                finals[i] = Array.Empty<byte>();
            }
        }

        var scored = new Dictionary<string, (double Score, int Length, int Priority)>(StringComparer.Ordinal);
        var stamp = new int[Count];
        int currentStamp = 0;
        var textSpan = text.AsSpan();

        foreach (int len in _lengths)
        {
            if (len > n) continue;
            for (int i = 0; i + len <= n; i++)
            {
                var f0s = finals[i];
                if (f0s.Length == 0) continue;
                var f1s = finals[i + 1];
                if (f1s.Length == 0) continue;

                bool spanCjk = true;
                for (int k = 2; k < len; k++)
                    if (readings[i + k].Length == 0) { spanCjk = false; break; }
                if (!spanCjk) continue;

                currentStamp++;
                for (int a = 0; a < f0s.Length; a++)
                {
                    for (int b = 0; b < f1s.Length; b++)
                    {
                        int key = SyllableCodec.PackBucketKey(len, f0s[a], f1s[b]);
                        if (!_buckets.TryGetValue(key, out var bucket)) continue;
                        for (int bi = 0; bi < bucket.Count; bi++)
                        {
                            var item = bucket[bi];
                            if (stamp[item.Id] == currentStamp) continue;
                            stamp[item.Id] = currentStamp;
                            if (textSpan.Slice(i, len).SequenceEqual(item.Core.AsSpan())) continue;
                            double score = ScoreWindow(readings, i, item);
                            if (score <= 0) continue;
                            if (!scored.TryGetValue(item.Text, out var prev) || score > prev.Score)
                                scored[item.Text] = (score, len, item.Priority);
                        }
                    }
                }
            }
        }

        foreach (var kv in scored
            .OrderByDescending(x => x.Value.Score)
            .ThenByDescending(x => x.Value.Length)
            .ThenBy(x => x.Value.Priority)
            .Take(maxCandidates))
        {
            result.Add(kv.Key);
        }
        return result;
    }

    private static double ScoreWindow(EncodedSyllable[][] readings, int offset, Item item)
    {
        int len = item.Core.Length;
        double sum = 0;
        int crossInitial = 0;
        int strongMatches = 0;

        for (int k = 0; k < len; k++)
        {
            double best = SyllableCodec.Best(readings[offset + k], item.Readings[k], out _, out _);
            if (best >= 0.75)
            {
                sum += best;
                if (best >= 0.85) strongMatches++;
            }
            else
            {
                // 跨声母同韵近音（如 kù/mù）：2 字词要求另一字强匹配（≥0.85）且本字同韵同调/轻声（≥0.40）；长词最多容忍 1 字
                double sf = SyllableCodec.SameFinalCrossInitial(readings[offset + k], item.Readings[k]);
                if (sf <= 0) return 0;
                if (len == 2 && sf < 0.40) return 0;
                crossInitial++;
                if (crossInitial > 1) return 0;
                sum += sf;
            }
        }

        double avg = sum / len;
        if (len == 2)
        {
            if (crossInitial == 1 && strongMatches < 1) return 0;
            return avg >= 0.70 ? avg : 0;
        }
        return avg >= 0.78 ? avg : 0;
    }
}
