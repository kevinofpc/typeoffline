using System.Text.RegularExpressions;

namespace VoiceInput.Text;

/// <summary>
/// R-04 纯本地专词候选提取器（纯函数，不留存原文）：
/// 从成功上屏的文本中提取 2–10 字的领域专词 / 机构平台名 / 罕见专有名词，过滤常用词与口语停用词，
/// 用于本地词频沉淀与 R-05 动态近音候选召回。
/// </summary>
public static partial class TermExtractor
{
    private static readonly string[] BoundaryWords =
    {
        "请", "麻烦", "帮我", "帮忙", "一下", "我们", "你们", "他们", "大家", "自己", "这边", "那边",
        "已经", "可以", "需要", "应该", "可能", "还是", "或者", "以及", "通过", "按照", "关于", "根据",
        "针对", "进行", "开展", "完成", "做好", "落实", "核对", "查询", "办理", "提交", "发送", "上传",
        "审批", "确认", "修改", "查看", "打开", "关闭", "使用", "支持", "登录", "进入", "点击", "下载",
        "今天", "明天", "昨天", "上午", "下午", "晚上", "现在", "目前", "当前", "最近", "今年", "明年",
        "去年", "本月", "本周", "本次", "因为", "所以", "但是", "如果", "然后", "就是", "那个", "这个",
        "什么", "怎么", "多少", "哪里", "非常", "比较", "一起", "一下吧", "发我", "给我", "告诉", "问一下",
    };

    private static readonly string[] DomainSuffixes =
    {
        "监管平台", "管理平台", "服务平台", "业务平台", "监控平台", "交易平台", "运营平台",
        "信息系统", "管理系统", "审批系统", "支付系统", "业务系统", "监管系统",
        "国资监管", "司库体系", "司库管理", "司库平台", "财资管理", "银企直联", "账户直联",
        "有限公司", "商业银行", "城商银行", "金融租赁", "管理中心", "服务中心", "运营中心",
        "办公室", "委员会", "监察室", "法务部", "财务部", "人资部", "安环部", "战投部",
        "分公司", "支行", "分行", "网点", "数据中台", "业务中台", "中台", "平台", "系统", "中心", "银行", "基金", "理财",
        "存单", "快贷", "快存", "快付", "专项贷", "信用贷", "贷款", "资金池", "票据池",
        "保函", "汇票", "信用证", "协议", "工程", "项目", "系列", "会员", "体系", "监管",
    };

    private static readonly HashSet<char> StopChars = new(new[]
    {
        '的', '了', '在', '是', '我', '你', '他', '她', '它', '们', '这', '那', '有', '和', '与', '及',
        '把', '被', '给', '向', '对', '从', '到', '去', '来', '要', '会', '能', '可', '不', '没', '都',
        '也', '就', '还', '又', '再', '很', '太', '更', '最', '只', '才', '吧', '呢', '吗', '啊', '呀',
        '哦', '嗯', '呃', '额', '唔', '哈', '哇', '啦', '嘛', '个', '些', '件', '条', '份', '次', '下',
        '上', '里', '外', '前', '后', '年', '月', '日', '点', '分', '元', '万', '亿', '块', '号',
    });

    [GeneratedRegex(@"[\u4e00-\u9fff]{2,6}\s*[A-Za-z][A-Za-z0-9]{1,5}")]
    private static partial Regex MixedCjkLatinRegex();

    /// <summary>从一句文本中提取适合本机词频记忆的去重专词候选（2–10 字）。</summary>
    public static List<string> Extract(string? text, CommonWords? common = null)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(text)) return result;
        common ??= CommonWords.Default;
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void AddIfValid(string w)
        {
            w = w.Trim();
            if (w.Length < 2 || w.Length > 12) return;
            if (IsNoise(w)) return;
            if (seen.Add(w)) result.Add(w);
        }

        // 1) 中英组合专词（如 泛微 OA、蓝凌 KMS、用友 NC）
        foreach (Match m in MixedCjkLatinRegex().Matches(text))
        {
            var raw = CollapseInnerSpace(m.Value);
            // 仅取汉字前缀中最后一个停用字之后的部分，避免把“和泛微 OA”连前词一起截进来
            int split = 0;
            for (int i = 0; i < raw.Length && CharUtil.IsCjk(raw[i]); i++)
                if (StopChars.Contains(raw[i])) split = i + 1;
            var trimmed = raw[split..].Trim();
            int cjkCount = 0;
            while (cjkCount < trimmed.Length && CharUtil.IsCjk(trimmed[cjkCount])) cjkCount++;
            if (cjkCount >= 2) AddIfValid(trimmed);
        }

        // 2) 按标点、空白与数字切分成纯汉字片段
        foreach (var chunk in SplitCjkChunks(text))
        {
            if (chunk.Length < 2) continue;
            // 再按高频功能词与动词短语切分，剥离“请核对一下”“麻烦打开”等外壳
            foreach (var seg in SplitByBoundaries(chunk))
            {
                var clean = TrimStopEdges(seg);
                if (clean.Length < 2) continue;

                // 2a) 含机构/平台/金融业务尾词的复合专词（3–10 字），如“司库国资监管平台”
                bool matchedSuffix = false;
                foreach (var suf in DomainSuffixes)
                {
                    int idx = clean.IndexOf(suf, StringComparison.Ordinal);
                    while (idx >= 0)
                    {
                        int end = idx + suf.Length;
                        int start = Math.Max(0, end - 10);
                        // 向前找到停用字之后作为词首
                        for (int p = idx - 1; p >= start; p--)
                        {
                            if (StopChars.Contains(clean[p])) { start = p + 1; break; }
                        }
                        var cand = TrimStopEdges(clean[start..end]);
                        if (cand.Length >= 3 && cand.Length <= 10 && !common.Contains(cand))
                        {
                            AddIfValid(cand);
                            matchedSuffix = true;
                            // 若复合词前段（2–4 字）本身也不在常用词表中（如“司库国资监管平台”的前 2 字“司库”），一并提取作短词记忆
                            int prefixLen = idx - start;
                            if (prefixLen >= 2 && prefixLen <= 4)
                            {
                                var pre = TrimStopEdges(clean[start..idx]);
                                if (pre.Length >= 2 && pre.Length <= 4 && !common.Contains(pre) && !ContainsStopChar(pre))
                                    AddIfValid(pre);
                            }
                        }
                        idx = clean.IndexOf(suf, end, StringComparison.Ordinal);
                    }
                }

                // 2b) 整段本身较短（2–6 字）且不在常用词表中、无停用字 → 可能是专有名词（人名、司库、新品牌等）
                if (!matchedSuffix && clean.Length is >= 2 and <= 6 && !common.Contains(clean) && !ContainsStopChar(clean))
                {
                    AddIfValid(clean);
                }
            }
        }

        return result;
    }

    private static IEnumerable<string> SplitCjkChunks(string text)
    {
        int start = -1;
        for (int i = 0; i < text.Length; i++)
        {
            if (CharUtil.IsCjk(text[i]))
            {
                if (start < 0) start = i;
            }
            else if (start >= 0)
            {
                yield return text[start..i];
                start = -1;
            }
        }
        if (start >= 0) yield return text[start..];
    }

    private static List<string> SplitByBoundaries(string chunk)
    {
        var parts = new List<string> { chunk };
        foreach (var bw in BoundaryWords)
        {
            if (!chunk.Contains(bw, StringComparison.Ordinal)) continue;
            var next = new List<string>(parts.Count + 2);
            foreach (var p in parts)
            {
                if (!p.Contains(bw, StringComparison.Ordinal)) { next.Add(p); continue; }
                foreach (var sub in p.Split(bw, StringSplitOptions.RemoveEmptyEntries))
                    if (sub.Length >= 2) next.Add(sub);
            }
            parts = next;
        }
        return parts;
    }

    private static string TrimStopEdges(string s)
    {
        int a = 0, b = s.Length;
        while (a < b && StopChars.Contains(s[a])) a++;
        while (b > a && StopChars.Contains(s[b - 1])) b--;
        return a < b ? s[a..b] : "";
    }

    private static string TrimLeadingStopChars(string s)
    {
        int a = 0;
        while (a < s.Length && StopChars.Contains(s[a])) a++;
        return s[a..];
    }

    private static bool ContainsStopChar(string s)
    {
        foreach (var c in s) if (StopChars.Contains(c)) return true;
        return false;
    }

    private static bool IsNoise(string w)
    {
        // 全相同字符（如“哈哈”“嗯嗯”）或不含汉字
        bool hasCjk = false;
        bool allSame = true;
        for (int i = 0; i < w.Length; i++)
        {
            if (CharUtil.IsCjk(w[i])) hasCjk = true;
            if (i > 0 && w[i] != w[0]) allSame = false;
        }
        return !hasCjk || allSame;
    }

    private static string CollapseInnerSpace(string s) =>
        string.Join(' ', s.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries));
}
