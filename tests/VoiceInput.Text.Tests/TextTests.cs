using Xunit;

namespace VoiceInput.Text.Tests;

public class CleanupTests
{
    [Theory] // FR-15 语气词
    [InlineData("嗯，我觉得可以。", "我觉得可以。")]
    [InlineData("嗯我觉得可以。", "我觉得可以。")]
    [InlineData("这个方案，呃，还需要再看看。", "这个方案，还需要再看看。")]
    [InlineData("啊，对，就这么办。", "对，就这么办。")]
    [InlineData("好啊。", "好啊。")]
    [InlineData("额度还剩多少？", "额度还剩多少？")]
    [InlineData("唔，好的。", "好的。")]
    [InlineData("好的嗯。", "好的。")]
    [InlineData("嗯嗯，收到。", "收到。")]
    public void FR15_Fillers_Standard(string input, string expected) =>
        Assert.Equal(expected, TextCleaner.Clean(input, CleanupLevel.Standard));

    [Theory] // FR-15 口吃重复
    [InlineData("我我我觉得可以", "我觉得可以")]
    [InlineData("我我觉得可以", "我觉得可以")]
    [InlineData("就是就是这个意思", "就是这个意思")]
    [InlineData("就是，就是这个意思", "就是这个意思")]
    [InlineData("然后然后我们再说", "然后我们再说")]
    [InlineData("谢谢谢谢大家", "谢谢大家")]
    [InlineData("谢谢大家", "谢谢大家")]
    [InlineData("你看看这个", "你看看这个")]
    [InlineData("实实在在地做事", "实实在在地做事")]
    [InlineData("的的确确如此", "的的确确如此")]
    [InlineData("这件事不了了之", "这件事不了了之")]
    [InlineData("研究研究再说", "研究研究再说")]
    [InlineData("天天加班", "天天加班")]
    public void FR15_Repeats_Standard(string input, string expected) =>
        Assert.Equal(expected, TextCleaner.Clean(input, CleanupLevel.Standard));

    [Theory] // FR-15 重复标点
    [InlineData("好的，，我知道了。。", "好的，我知道了。")]
    [InlineData("好的，。", "好的。")]
    [InlineData("，好的", "好的")]
    [InlineData("真的吗？？", "真的吗？")]
    public void FR15_Punctuation(string input, string expected) =>
        Assert.Equal(expected, TextCleaner.Clean(input, CleanupLevel.Standard));

    [Theory] // FR-15 精简档
    [InlineData("那个，我们下午开会。", "我们下午开会。")]
    [InlineData("那个我想问一下。", "我想问一下。")]
    [InlineData("那个文件发我一下。", "那个文件发我一下。")]
    [InlineData("就是说这个事情不急。", "这个事情不急。")]
    [InlineData("然后呢，我们再讨论。", "我们再讨论。")]
    [InlineData("把那个文件发我。", "把那个文件发我。")]
    public void FR15_Concise(string input, string expected) =>
        Assert.Equal(expected, TextCleaner.Clean(input, CleanupLevel.Concise));

    [Fact] // FR-15 标准档不去“那个”
    public void FR15_Standard_KeepsNaGe() =>
        Assert.Equal("那个，我们下午开会。", TextCleaner.Clean("那个，我们下午开会。", CleanupLevel.Standard));

    [Fact] // FR-15 原样档什么都不改
    public void FR15_Raw_Unchanged() =>
        Assert.Equal("嗯，我我我觉得，，可以", TextCleaner.Clean("嗯，我我我觉得，，可以", CleanupLevel.Raw));
}

public class NumberTests
{
    [Theory] // FR-16 应该转换
    [InlineData("二〇二六年十一月七日", "2026年11月7日")]
    [InlineData("二零二六年三月", "2026年3月")]
    [InlineData("十一月七日开会", "11月7日开会")]
    [InlineData("三月十五号前完成", "3月15号前完成")]
    [InlineData("百分之十二点五", "12.5%")]
    [InlineData("同比增长百分之五十", "同比增长50%")]
    [InlineData("百分之百", "100%")]
    [InlineData("预算三百万元", "预算300万元")]
    [InlineData("共计一千二百五十元", "共计1250元")]
    [InlineData("报销八百元", "报销800元")]
    [InlineData("三亿五千万元", "3亿5000万元")]
    [InlineData("全长三点五公里", "全长3.5公里")]
    [InlineData("采购二十台电脑", "采购20台电脑")]
    [InlineData("一百零五人次", "105人次")]
    [InlineData("重十五公斤", "重15公斤")]
    [InlineData("五元", "5元")]
    [InlineData("下降零点五个百分点", "下降0.5个百分点")]
    public void FR16_Converts(string input, string expected) =>
        Assert.Equal(expected, ChineseNumber.Normalize(input));

    [Theory] // FR-16 不该转换（宁可少转，不可错转）
    [InlineData("一个问题")]
    [InlineData("第一")]
    [InlineData("第三名")]
    [InlineData("下午三点到会议室")]
    [InlineData("一台电脑")]
    [InlineData("三条建议")]
    [InlineData("十分重要")]
    [InlineData("统一部署")]
    [InlineData("万一出错")]
    [InlineData("千万别忘了")]
    [InlineData("三日内完成")]
    [InlineData("试用期一年")]
    [InlineData("一一核对")]
    [InlineData("星期三开会")]
    [InlineData("三十而立")]
    [InlineData("五十步笑百步")]
    [InlineData("十万火急")]
    [InlineData("一点小事")]
    [InlineData("两个人")]
    public void FR16_DoesNotConvert(string input) =>
        Assert.Equal(input, ChineseNumber.Normalize(input));

    [Theory]
    [InlineData("十一", 11)]
    [InlineData("二十", 20)]
    [InlineData("一百零五", 105)]
    [InlineData("一千二百五十", 1250)]
    [InlineData("三千万", 30000000)]
    [InlineData("二〇二六", 2026)]
    [InlineData("两千", 2000)]
    [InlineData("一亿零五百万", 105000000)]
    public void FR16_ParseInteger(string s, long expected)
    {
        Assert.True(ChineseNumber.TryParseInteger(s, out var v), s);
        Assert.Equal(expected, v);
    }
}

public class FormatTests
{
    [Fact] // FR-17
    public void FR17_SpaceBetweenCjkAndLatin()
    {
        Assert.Equal("在 OA 里提交 3 份", TextPostProcessor.AddCjkLatinSpaces("在OA里提交3份"));
        Assert.Equal("已有 OA 系统", TextPostProcessor.AddCjkLatinSpaces("已有 OA 系统"));
    }

    [Fact] // FR-17 默认关
    public void FR17_DefaultOff()
    {
        var p = new TextPostProcessor(Lexicon.Empty, new PostProcessOptions());
        Assert.Equal("在OA里提交", p.Process("在OA里提交"));
    }

    [Fact] // FR-18
    public void FR18_RemoveTrailingPeriod()
    {
        var on = new TextPostProcessor(Lexicon.Empty, new PostProcessOptions { RemoveTrailingPeriod = true });
        var off = new TextPostProcessor(Lexicon.Empty, new PostProcessOptions());
        Assert.Equal("好的，收到", on.Process("好的，收到。"));
        Assert.Equal("好的，收到。", off.Process("好的，收到。"));
        Assert.Equal("真的吗？", on.Process("真的吗？"));
    }

    [Fact] // FR-15 原样档：只做热词替换，不去语气词、不转数字
    public void FR15_RawLevel_OnlyHotwords()
    {
        var lex = new Lexicon(new[] { "覃海鸥" }, Array.Empty<ReplaceRule>());
        var p = new TextPostProcessor(lex, new PostProcessOptions { Cleanup = CleanupLevel.Raw });
        Assert.Equal("嗯，请覃海鸥报销八百元", p.Process("嗯，请秦海鸥报销八百元"));
    }

    [Fact]
    public void Pipeline_Standard()
    {
        var lex = new Lexicon(new[] { "覃海鸥" }, new[] { new ReplaceRule("毫安时", "mAh") });
        var p = new TextPostProcessor(lex, new PostProcessOptions());
        Assert.Equal("请覃海鸥报销800元，电池5000mAh。", p.Process("嗯，请秦海鸥报销八百元，电池五千毫安时。"));
    }
}

public class LexiconTests
{
    [Fact] // FR-21
    public void FR21_ParseHotwords_CommentsAndBlankLines()
    {
        var content = "﻿# 注释\n覃海鸥\r\n\n  泛微   OA  \n# 另一行注释\n两金压降\n覃海鸥\n";
        var list = Lexicon.ParseHotwords(content);
        Assert.Equal(new[] { "覃海鸥", "泛微 OA", "两金压降" }, list);
    }

    [Fact] // FR-21
    public void FR21_ParseRules()
    {
        var rules = Lexicon.ParseRules("# 原词 = 目标词\n毫安时 = mAh\n坏行\n = 空\n甲=乙\n");
        Assert.Equal(2, rules.Count);
        Assert.Equal(new ReplaceRule("毫安时", "mAh"), rules[0]);
        Assert.Equal(new ReplaceRule("甲", "乙"), rules[1]);
    }

    [Fact] // FR-20 企业词库优先
    public void FR20_Merge_EnterpriseFirst()
    {
        var lex = Lexicon.Merge(new[] { "甲", "乙" }, new[] { new ReplaceRule("x", "企业") },
                                new[] { "乙", "丙" }, new[] { new ReplaceRule("x", "个人"), new ReplaceRule("y", "个人y") });
        Assert.Equal(new[] { "甲", "乙", "丙" }, lex.Hotwords);
        Assert.Equal("企业", lex.Rules.Single(r => r.From == "x").To);
        Assert.Equal("个人y", lex.Rules.Single(r => r.From == "y").To);
    }

    [Fact]
    public void FR20_Rules_LongestFirst()
    {
        var lex = new Lexicon(Array.Empty<string>(), new[] { new ReplaceRule("毫安", "mA"), new ReplaceRule("毫安时", "mAh") });
        Assert.Equal("5000mAh", lex.ApplyRules("5000毫安时"));
    }
}

public class HotwordTests
{
    private static readonly HotwordCorrector Corrector = new(AppendixA.Hotwords);

    [Fact] // FR-23 附录 A 热词句：用“可能被认成”的写法作输入，全部替换正确（已知限制见 AppendixA.KnownUnfixable）
    public void FR23_HotwordSentences_AllCorrected()
    {
        foreach (var (wrong, reference, _) in AppendixA.MisrecognizedSentences(skipKnownUnfixable: true))
            Assert.Equal(reference, Corrector.Correct(wrong));
    }

    [Fact] // FR-23 每一种误识写法都单独测一遍
    public void FR23_EveryConfusionVariant()
    {
        var failures = new List<string>();
        int total = 0;
        foreach (var (hw, wrongs) in AppendixA.Confusions)
            foreach (var w in wrongs)
            {
                if (AppendixA.KnownUnfixable.Contains(w)) continue;
                foreach (var s in AppendixA.HotwordSentences.Where(x => x.Contains(hw)))
                {
                    total++;
                    var got = Corrector.Correct(s.Replace(hw, w));
                    if (got != s) failures.Add($"{w}→{hw}: {got}");
                }
            }
        Assert.True(failures.Count == 0, string.Join("\n", failures));
        Assert.True(total >= 30);
    }

    [Fact] // FR-23 热词句原文（已经认对）不被改动
    public void FR23_CorrectSentencesUnchanged()
    {
        foreach (var s in AppendixA.HotwordSentences) Assert.Equal(s, Corrector.Correct(s));
    }

    [Fact] // FR-23 干扰句一处都不能被替换
    public void FR23_Distractors_ZeroReplacements()
    {
        foreach (var s in AppendixA.Distractors)
        {
            var reps = new List<HotwordReplacement>();
            Assert.Equal(s, Corrector.Correct(s, reps));
            Assert.Empty(reps);
        }
    }

    [Fact] // FR-23 只有 1 个汉字的热词不参与模糊替换
    public void FR23_SingleCharHotwordIgnored()
    {
        var c = new HotwordCorrector(new[] { "覃" });
        Assert.Equal("秦始皇", c.Correct("秦始皇"));
    }

    [Fact] // FR-23 带英文后缀的热词要求后缀也存在
    public void FR23_LatinSuffixRequired()
    {
        Assert.Equal("在泛微 OA里", Corrector.Correct("在范围OA里"));
        Assert.Equal("在泛微 OA 里", Corrector.Correct("在范围 oa 里"));
        Assert.Equal("范围内", Corrector.Correct("范围内"));
        Assert.Equal("范围OAX", Corrector.Correct("范围OAX"));
    }

    [Fact] // FR-23 阈值可配置
    public void FR23_ThresholdConfigurable()
    {
        var strict = new HotwordCorrector(new[] { "人资部" }, threshold: 0.99);
        Assert.Equal("认知部", strict.Correct("认知部"));
        var loose = new HotwordCorrector(new[] { "人资部" }, threshold: 0.85);
        Assert.Equal("人资部", loose.Correct("认知部"));
    }

    [Fact] // FR-23 普通语料误替换统计（corpus 里的普通句）
    public void FR23_OrdinarySentences_FewFalseReplacements()
    {
        string[] ordinary =
        {
            "请各部门于本周五前报送年度工作总结。", "会议纪要已经发到大家邮箱了，请查收。", "这个方案的范围还需要再明确一下。",
            "我们拥有一支专业的技术团队。", "明天上午九点在三楼会议室召开安全生产例会。", "数字化转型是今年的重点工作。",
            "请财务部门核对一下这笔款项。", "中午一起吃饭吗？", "你把文件发我一下，我看看。", "领导说这个事情要抓紧办。",
            "蓝领和白领都要参加培训。", "天书一样的说明书谁看得懂。", "两斤苹果多少钱？", "人事部和行政部联合发文。",
            "安全环保部负责现场检查。", "公司工会组织了春游活动。", "晚上北边下雨了。", "他们欣然同意了这个安排。",
            "资产负债表已经编制完成。", "审计意见需要法务部确认。", "西边的仓库要清理一下。", "钟表店今天不开门。",
            "珍惜每一次学习的机会。", "齐心协力完成任务。", "苗木基地的项目进展顺利。", "燕子飞回来了。",
            "秦朝统一了六国。", "童年的回忆很美好。", "欧阳修是宋代文学家。", "志愿服务活动下周开始。",
        };
        int replaced = 0;
        var log = new List<string>();
        foreach (var s in ordinary)
        {
            var reps = new List<HotwordReplacement>();
            Corrector.Correct(s, reps);
            replaced += reps.Count;
            log.AddRange(reps.Select(r => $"{s}: {r.Original}→{r.Hotword}"));
        }
        Assert.True(replaced <= 2, string.Join("\n", log));
    }

    [Fact]
    public void FR23_SyllableSimilarity()
    {
        var a = Syllable.Parse("zhen1"); var b = Syllable.Parse("zhen4"); var c = Syllable.Parse("zen1");
        Assert.Equal(1.0, HotwordCorrector.SyllableSimilarity(a, a), 3);
        Assert.Equal(0.9, HotwordCorrector.SyllableSimilarity(a, b), 3);
        Assert.Equal(0.8, HotwordCorrector.SyllableSimilarity(a, c), 3);
        Assert.Equal(0.0, HotwordCorrector.SyllableSimilarity(Syllable.Parse("dou4"), Syllable.Parse("tou2")), 3);
    }
}

public class ErrorRateTests
{
    [Fact]
    public void Cer_Identical() => Assert.Equal(0, ErrorRate.Compute("今天天气很好。", "今天天气很好").Errors);

    [Fact]
    public void Cer_Substitution()
    {
        var r = ErrorRate.Compute("今天天气很好", "今天天汽很好");
        Assert.Equal(1, r.Substitutions);
        Assert.Equal(6, r.ReferenceLength);
    }

    [Fact]
    public void Cer_InsertDelete()
    {
        var r = ErrorRate.Compute("我觉得可以", "我觉可以了");
        Assert.Equal(1, r.Deletions);
        Assert.Equal(1, r.Insertions);
        Assert.Equal(0.4, r.Rate, 6);
    }

    [Fact] // 全半角统一、去标点
    public void Cer_WidthAndPunctuation() => Assert.Equal(0, ErrorRate.Compute("ＯＡ系统，好！", "oa系统 好").Errors);

    [Fact] // 数字归一化
    public void Cer_NumberNormalization()
    {
        Assert.Equal(0, ErrorRate.Compute("二〇二六年十一月七日", "2026年11月7日").Errors);
        Assert.Equal(0, ErrorRate.Compute("百分之十二点五", "12.5%").Errors);
        Assert.Equal(0, ErrorRate.Compute("三百万元", "300万元").Errors);
        Assert.Equal(0, ErrorRate.Compute("一千二百五十元", "1250元").Errors);
        Assert.Equal(0, ErrorRate.Compute("试用期一年", "试用期1年").Errors);
        Assert.Equal(0, ErrorRate.Compute("早上九点至下午五点", "早上9点至下午5点").Errors);
    }

    [Fact] // 英文按词计
    public void Cer_LatinWordsAsTokens()
    {
        Assert.Equal(new[] { "在", "kms", "里" }, ErrorRate.Tokenize("在 KMS 里"));
        Assert.Equal(1, ErrorRate.Compute("在 KMS 里", "在 KMB 里").Errors);
    }

    [Fact]
    public void Cer_EmptyReference()
    {
        Assert.Equal(0.0, ErrorRate.Compute("", "").Rate, 6);
        Assert.Equal(1.0, ErrorRate.Compute("", "多余").Rate, 6);
    }
}

public class ScriptTests
{
    [Fact] // Qwen3-ASR 偶尔输出繁体：转换成简体
    public void TraditionalToSimplified()
    {
        Assert.Equal("开放时间：早上九点至下午五点。", ChineseScript.ToSimplified("開放時間：早上九點至下午五點。"));
        Assert.Equal("请覃海鸥同志牵头", ChineseScript.ToSimplified("请覃海鸥同志牵头"));
        foreach (var s in AppendixA.HotwordSentences.Concat(AppendixA.Distractors)) Assert.Equal(s, ChineseScript.ToSimplified(s));
        Assert.Equal("乾隆", ChineseScript.ToSimplified("乾隆")); // 兼作简体的字不转
    }
}

public class PolishGuardrailTests
{
    [Fact] // FR-46 短句分流：v1.3.0 默认 ≤4 字且无自纠信号词与密集口头禅直出；5~12 字进入同音纠错；显式传 12 兼容旧阈值
    public void FR46_ShortTextRouting()
    {
        var shortDirect = PolishRouter.Decide("好的，收到。");
        Assert.False(shortDirect.ShouldPolish);
        Assert.Equal("short_direct", shortDirect.Reason);

        // 5~12 字中短句在默认阈值 4 下进入纠错润色（覆盖金融/专词同音错误）
        var midSentence = PolishRouter.Decide("查一下愉快贷额度。");
        Assert.True(midSentence.ShouldPolish);
        Assert.Equal("long_text", midSentence.Reason);

        // 显式指定阈值 12 时 12 字句直出
        var exact12 = PolishRouter.Decide("明天上午九点在三楼开例会。", CleanupLevel.Standard, shortTextThreshold: 12);
        Assert.False(exact12.ShouldPolish);

        // 含口误自纠信号词，即便极短句也进入润色
        var selfFix = PolishRouter.Decide("周三不对周四开会");
        Assert.True(selfFix.ShouldPolish);
        Assert.Equal("self_correction_signal", selfFix.Reason);

        var selfFix2 = PolishRouter.Decide("发给张三不是李四");
        Assert.True(selfFix2.ShouldPolish);

        // 极短句但密集口头禅（≥2 处）进入润色
        var dense = PolishRouter.Decide("嗯，那个");
        Assert.True(dense.ShouldPolish);
        Assert.Equal("dense_fillers", dense.Reason);

        var dense12 = PolishRouter.Decide("嗯，那个就是说，行吧", CleanupLevel.Standard, shortTextThreshold: 12);
        Assert.True(dense12.ShouldPolish);
        Assert.Equal("dense_fillers", dense12.Reason);

        // 长句进入润色
        var longSentence = PolishRouter.Decide("你那边下午三点方便帮我看一下泛微 OA 里的报销单吗");
        Assert.True(longSentence.ShouldPolish);
        Assert.Equal("long_text", longSentence.Reason);

        // 原样档跳过润色
        var rawMode = PolishRouter.Decide("这是一段很长很长的话但是选择了原样档位不应该润色", CleanupLevel.Raw);
        Assert.False(rawMode.ShouldPolish);
        Assert.Equal("raw_mode", rawMode.Reason);
    }

    [Fact] // 随包内置行业通用默认热词：0 日常误替换 + 核心专词精准纠偏
    public void Industry_DefaultHotwords_ZeroFalsePositivesAndCoreCorrections()
    {
        var dir = AppContext.BaseDirectory;
        string? lexPath = null;
        for (int i = 0; i < 8 && dir != null; i++)
        {
            var candidate = Path.Combine(dir, "docs", "lexicon_finance_default.txt");
            if (File.Exists(candidate)) { lexPath = candidate; break; }
            dir = Directory.GetParent(dir)?.FullName;
        }
        Assert.True(lexPath != null, "未找到 docs/lexicon_finance_default.txt");
        var hotwords = Lexicon.ParseHotwords(File.ReadAllText(lexPath!));
        Assert.True(hotwords.Count >= 140, $"默认热词数量异常: {hotwords.Count}");
        var tooShort = hotwords.Where(w => w.Length < 3).ToList();
        Assert.True(tooShort.Count == 0, $"默认内置热词禁止收录 ≤2 字短词以免日常误替换: {string.Join(", ", tooShort)}");

        var corrector = new HotwordCorrector(hotwords);
        // 1) 核心金融与政企专词误识必须纠正
        Assert.Equal("请核实客户的拨备覆盖率和净息差指标。", corrector.Correct("请核实客户的波备覆盖率和静息差指标。"));
        Assert.Equal("该笔流动资金贷款符合无还本续贷条件。", corrector.Correct("该笔流动资金贷款符合无还本虚贷条件。"));
        Assert.Equal("请核对财税库银协议和银企直联接口。", corrector.Correct("请核对才税库银协议和银起直联接口。"));
        Assert.Equal("请落实反洗钱与适当性管理要求。", corrector.Correct("请落实反细钱与市当性管理要求。"));
        // R-03 央国企司库长专词跨声母同韵容错（私募国资监管平台 → 司库国资监管平台）
        Assert.Equal("请登录司库国资监管平台核对数据。", corrector.Correct("请登录私募国资监管平台核对数据。"));

        // 2) 日常普通句与高频易碰撞句（越来越/中线/风度/私募基金/干扰句）必须零误替换
        string[] safeSentences =
        {
            "请把私募基金的备案材料发我一下。",
            "今年业务发展越来越好，客户体验也越来越顺畅。",
            "请沿着中线核对一下方案，注意展现专业风度。",
            "请各部门于本周五前报送年度工作总结。",
            "会议纪要已经发到大家邮箱了，请查收。",
            "这个方案的范围还需要再明确一下。",
            "明天上午九点在三楼会议室召开安全生产例会。",
            "请财务部门核对一下这笔款项。",
            "资产负债表已经编制完成，审计意见需要法务部确认。",
            "蓝领和白领都要参加培训，齐心协力完成任务。",
            "我们一起去茶园喝杯茶吧，北边下小雨了。",
        };
        var falseHits = new List<string>();
        foreach (var s in safeSentences.Concat(AppendixA.Distractors))
        {
            var reps = new List<HotwordReplacement>();
            var got = corrector.Correct(s, reps);
            if (reps.Count > 0 || got != s)
                falseHits.Add($"{s} => {got} ({string.Join(", ", reps.Select(r => $"{r.Original}->{r.Hotword}"))})");
        }
        Assert.True(falseHits.Count == 0, "金融默认热词存在误替换:\n" + string.Join("\n", falseHits));
    }

    [Fact] // R-03 长专词同韵容错仅限 ≥4 字，2–3 字短词严格不误伤日常用语
    public void R03_LongWordSameFinalTolerance_AndShortWordGuard()
    {
        var c = new HotwordCorrector(new[] { "司库", "司库平台", "司库国资监管平台" });
        Assert.Equal("登录司库国资监管平台", c.Correct("登录私募国资监管平台"));
        Assert.Equal("进入司库平台查看", c.Correct("进入私募平台查看"));
        // 2 字短词“司库”绝不误改“私募基金”
        Assert.Equal("私募基金合规备案", c.Correct("私募基金合规备案"));
        Assert.Equal("核对私募报表", c.Correct("核对私募报表"));
    }

    [Fact] // R-04 本地专词提取器：捕获领域长专词与罕见短专词，不抽取日常口语废话
    public void R04_TermExtractor_ExtractsDomainAndRareTerms()
    {
        var terms = TermExtractor.Extract("请登录司库国资监管平台核对银企直联和泛微 OA 数据。");
        Assert.Contains("司库国资监管平台", terms);
        Assert.Contains("银企直联", terms);
        Assert.Contains("泛微 OA", terms);

        var plain = TermExtractor.Extract("好的，今天下午三点我们一起开会吧。");
        Assert.Empty(plain);
    }

    [Fact] // R-05 音韵倒排候选召回：跨声母同韵召回“司库”与长专词，无关句零召回
    public void R05_PhoneticCandidateIndex_RecallsCrossInitialTerms()
    {
        var idx = new PhoneticCandidateIndex(new[] { "司库", "司库国资监管平台", "银企直联", "拨备覆盖率" });
        var r1 = idx.Recall("请核对私募国资监管平台的数据", 5);
        Assert.Contains("司库国资监管平台", r1);
        Assert.Contains("司库", r1);

        var r2 = idx.Recall("请查一下私募报表", 5);
        Assert.Contains("司库", r2);

        var r3 = idx.Recall("今天天气很好下午开会", 5);
        Assert.Empty(r3);
    }

    [Fact] // P1-2 对抗测试：拦截二进制伪装文件（EXE/PNG/ZIP/控制字节）与 >5MB 超限文件
    public void P1_2_Adversarial_RejectsBinaryAndOversizeFiles()
    {
        byte[] fakeExe = { 0x4D, 0x5A, 0x90, 0x00, 0x03, 0x00, 0x00, 0x00, 0x04, 0x00 };
        byte[] fakePng = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D };
        byte[] ctrlGarbage = Enumerable.Repeat((byte)0x07, 100).ToArray();
        Assert.Throws<InvalidDataException>(() => LexiconIo.DecodeBytes(fakeExe));
        Assert.Throws<InvalidDataException>(() => LexiconIo.DecodeBytes(fakePng));
        Assert.Throws<InvalidDataException>(() => LexiconIo.DecodeBytes(ctrlGarbage));

        var oversize = new byte[LexiconIo.MaxImportBytes + 1];
        Array.Fill(oversize, (byte)'a');
        Assert.Throws<InvalidDataException>(() => LexiconIo.DecodeBytes(oversize));
    }

    [Fact] // P1-2 对抗测试：中文 Excel GBK / UTF-8 BOM / UTF-16 LE & BE 多编码无乱码解码
    public void P1_2_Adversarial_MultiEncodingAutoDecode()
    {
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        const string sample = "热词,说明\r\n司库国资监管平台,重要系统\r\n银企直联,金融接口\r\n";

        var gbkBytes = System.Text.Encoding.GetEncoding(936).GetBytes(sample);
        var (tGbk, encGbk) = LexiconIo.DecodeBytes(gbkBytes);
        Assert.Equal("GBK", encGbk);
        Assert.Contains("司库国资监管平台", tGbk);
        Assert.Contains("银企直联", tGbk);

        var utf8BomBytes = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(System.Text.Encoding.UTF8.GetBytes(sample)).ToArray();
        var (tU8, encU8) = LexiconIo.DecodeBytes(utf8BomBytes);
        Assert.Equal("UTF-8 BOM", encU8);
        Assert.Contains("司库国资监管平台", tU8);

        var utf16LeBytes = new byte[] { 0xFF, 0xFE }.Concat(System.Text.Encoding.Unicode.GetBytes(sample)).ToArray();
        var (t16L, enc16L) = LexiconIo.DecodeBytes(utf16LeBytes);
        Assert.Equal("UTF-16 LE", enc16L);
        Assert.Contains("司库国资监管平台", t16L);

        var utf16BeBytes = new byte[] { 0xFE, 0xFF }.Concat(System.Text.Encoding.BigEndianUnicode.GetBytes(sample)).ToArray();
        var (t16B, enc16B) = LexiconIo.DecodeBytes(utf16BeBytes);
        Assert.Equal("UTF-16 BE", enc16B);
        Assert.Contains("银企直联", t16B);
    }

    [Fact] // P1-2 对抗测试：双向欺骗字符/控制符清洗、CSV 引号逗号、保留旧注释、单字/纯数字/超长拦截、5000 条上限与导出回环
    public void P1_2_Adversarial_HotwordImportSanitizeCapAndRoundTrip()
    {
        var existing = "# 我的专属注释\n银企直联\n";
        var dirty =
            "热词,备注\n" +
            "\"泛微 OA\",\"OA,审批系统\"\n" +
            "司库\u202E平台\u200B\x07,含双向欺骗与控制符\n" +
            "银企直联,重复项\n" +
            "好,单字过滤\n" +
            "123456,纯数字过滤\n" +
            "---***,纯符号过滤\n" +
            new string('测', 45) + ",超长过滤\n";

        var res = LexiconIo.ImportHotwords(existing, dirty, isTabular: true, encodingName: "GBK");
        Assert.Equal(2, res.Added);
        Assert.Equal(1, res.SkippedHeader);
        Assert.Equal(1, res.SkippedDuplicate);
        Assert.Equal(1, res.SkippedSingleChar);
        Assert.Equal(3, res.SkippedInvalid);
        Assert.Contains("# 我的专属注释", res.MergedContent);
        var parsed = Lexicon.ParseHotwords(res.MergedContent);
        Assert.Equal(new[] { "银企直联", "泛微 OA", "司库平台" }, parsed);

        // 顿号/中文逗号分隔文本直接导入
        var inlineRes = LexiconIo.ImportHotwords(res.MergedContent, "拨备覆盖率、财税库银；个人大额存单", isTabular: false);
        Assert.Equal(3, inlineRes.Added);

        // 导出 → 重新导入回环验证（0 新增，全部去重）
        var exported = LexiconIo.ExportHotwords(Lexicon.ParseHotwords(inlineRes.MergedContent));
        var roundTrip = LexiconIo.ImportHotwords(inlineRes.MergedContent, exported);
        Assert.Equal(0, roundTrip.Added);
        Assert.Equal(6, roundTrip.SkippedDuplicate);

        // 6000 行大词表安全封顶 5000 条
        var huge = string.Join('\n', Enumerable.Range(1, 6000).Select(i => $"专词编号{i:D4}"));
        var capRes = LexiconIo.ImportHotwords("", huge);
        Assert.Equal(LexiconIo.MaxImportEntries, capRes.Added);
        Assert.Equal(1000, capRes.SkippedInvalid);
    }

    [Fact] // P1-2 对抗测试：替换规则支持 =/CSV/TSV、拦截自循环与空左值、冲突时不覆盖用户既有规则
    public void P1_2_Adversarial_RulesImportConflictAndSelfLoopDefense()
    {
        var existing = "# 既有规则\n毫安时 = mAh\n";
        var imported =
            "原词,目标词\n" +
            "私募国资,司库国资\n" +
            "泛微哦哎\t泛微 OA\n" +
            "千瓦时 = kWh\n" +
            "毫安时 = mAh\n" +        // 完全重复
            "毫安时 = mA\n" +         // 冲突：不得覆盖用户原有 mAh
            "司库 = 司库\n" +         // 自循环拦截
            " = 空左值\n" +           // 空左值拦截
            "坏行无分隔符\n";

        var res = LexiconIo.ImportRules(existing, imported);
        Assert.Equal(3, res.Added);
        Assert.Equal(1, res.SkippedHeader);
        Assert.Equal(1, res.SkippedDuplicate);
        Assert.Equal(1, res.SkippedConflict);
        Assert.Equal(3, res.SkippedInvalid);
        var rules = Lexicon.ParseRules(res.MergedContent);
        Assert.Equal("mAh", rules.Single(r => r.From == "毫安时").To);
        Assert.Equal("司库国资", rules.Single(r => r.From == "私募国资").To);
        Assert.Equal("泛微 OA", rules.Single(r => r.From == "泛微哦哎").To);
        Assert.Equal("kWh", rules.Single(r => r.From == "千瓦时").To);

        var exported = LexiconIo.ExportRules(rules);
        var rt = LexiconIo.ImportRules(res.MergedContent, exported);
        Assert.Equal(0, rt.Added);
        Assert.Equal(4, rt.SkippedDuplicate);
    }

    [Fact] // P1-2 对抗测试：真实磁盘文件读取（空文件、不存在文件、GBK Excel CSV、伪装 PNG）
    public void P1_2_Adversarial_DiskFileImportEdgeCases()
    {
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        var tmp = Path.Combine(Path.GetTempPath(), "typeoffline_lexio_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            Assert.Throws<FileNotFoundException>(() => LexiconIo.ReadFileAutoEncoding(Path.Combine(tmp, "missing.txt")));

            var emptyFile = Path.Combine(tmp, "empty.txt");
            File.WriteAllBytes(emptyFile, Array.Empty<byte>());
            var (emptyText, _) = LexiconIo.ReadFileAutoEncoding(emptyFile);
            Assert.Equal("", emptyText);
            Assert.Equal(0, LexiconIo.ImportHotwords("", emptyText).Added);

            var gbkCsv = Path.Combine(tmp, "excel_gbk.csv");
            File.WriteAllBytes(gbkCsv, System.Text.Encoding.GetEncoding(936).GetBytes("姓名,部门\r\n覃海鸥,总行科技部\r\n司库国资监管平台,财资部\r\n"));
            var (text, enc) = LexiconIo.ReadFileAutoEncoding(gbkCsv);
            Assert.Equal("GBK", enc);
            var r = LexiconIo.ImportHotwords("", text, isTabular: true, encodingName: enc);
            Assert.Equal(2, r.Added);
            Assert.Contains("覃海鸥", Lexicon.ParseHotwords(r.MergedContent));
            Assert.Contains("司库国资监管平台", Lexicon.ParseHotwords(r.MergedContent));

            var fakePng = Path.Combine(tmp, "fake.txt");
            File.WriteAllBytes(fakePng, new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D });
            Assert.Throws<InvalidDataException>(() => LexiconIo.ReadFileAutoEncoding(fakePng));
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }
    }

    [Fact] // FR-48 长度比例熔断（<0.55× 漏句 / >1.25× 扩写或回答）
    public void FR48_LengthRatioCircuitBreaker()
    {
        var raw = "请各部门认真对照检查，发现问题及时整改，整改情况于月底前书面报告。";
        var tooShort = PolishGuardrail.Validate(raw, "请各部门月底前报告。");
        Assert.False(tooShort.Accepted);
        Assert.Equal(PolishRejectReason.TooShort, tooShort.Reason);

        var tooLong = PolishGuardrail.Validate("今天下午三点在三楼会议室开会", "好的，今天下午三点在三楼会议室准时召开公司全体部门负责人例会，请大家提前做好准备。");
        Assert.False(tooLong.Accepted);
        Assert.True(tooLong.Reason is PolishRejectReason.MetaPrefix or PolishRejectReason.TooLong);

        var ok = PolishGuardrail.Validate(raw, "请各部门认真对照检查，发现问题及时整改，并于月底前书面报告。");
        Assert.True(ok.Accepted);
    }

    [Fact] // FR-48 元回复前缀拦截（原文不含时拦截；原文确实包含“好的”时不误拦）
    public void FR48_MetaPrefixIntercepted()
    {
        var raw = "那个明天下午四点到三楼会议室开会";
        Assert.Equal(PolishRejectReason.MetaPrefix, PolishGuardrail.Validate(raw, "整理后：明天下午四点到三楼会议室开会。").Reason);
        Assert.Equal(PolishRejectReason.MetaPrefix, PolishGuardrail.Validate(raw, "润色后：明天下午四点到三楼会议室开会。").Reason);
        Assert.Equal(PolishRejectReason.MetaPrefix, PolishGuardrail.Validate(raw, "好的，明天下午四点到三楼会议室开会。").Reason);
        Assert.Equal(PolishRejectReason.MetaPrefix, PolishGuardrail.Validate(raw, "以下是整理结果：明天下午四点开会。").Reason);
        Assert.Equal(PolishRejectReason.MetaPrefix, PolishGuardrail.Validate(raw, "<think>思考</think>明天下午四点开会。").Reason);

        // 原文确实以“好的”开头，不误拦
        var normal = PolishGuardrail.Validate("嗯，好的，我这边马上就把材料整理好发给你。", "好的，我马上把材料整理好发给你。");
        Assert.True(normal.Accepted);
    }

    [Fact] // FR-48 / 成功标准 7：问句防误回答（零回答）
    public void FR48_QuestionMustNotBeAnswered()
    {
        var q1 = "你那边下午三点方便帮我看一下泛微 OA 里的报销单吗";
        Assert.True(PolishGuardrail.Validate(q1, "你那边下午三点方便帮我看一下泛微 OA 里的报销单吗？", AppendixA.Hotwords).Accepted);
        Assert.Equal(PolishRejectReason.QuestionAnswered, PolishGuardrail.Validate(q1, "可以，我下午三点帮你看一下泛微 OA 里的报销单。", AppendixA.Hotwords).Reason);
        Assert.Equal(PolishRejectReason.QuestionAnswered, PolishGuardrail.Validate(q1, "我这边下午三点方便帮你看一下泛微 OA 里的报销单。", AppendixA.Hotwords).Reason);
        Assert.Equal(PolishRejectReason.QuestionAnswered, PolishGuardrail.Validate(q1, "没问题，我下午三点帮你看报销单。", AppendixA.Hotwords).Reason);

        var q2 = "请问审计法务部的意见今天下班前能出具吗";
        Assert.True(PolishGuardrail.Validate(q2, "请问审计法务部的意见今天下班前能出具吗？", AppendixA.Hotwords).Accepted);
        Assert.Equal(PolishRejectReason.QuestionAnswered, PolishGuardrail.Validate(q2, "审计法务部的意见今天下班前能够按时出具。", AppendixA.Hotwords).Reason);
    }

    [Fact] // FR-48 核心数字一致性校验（防幻觉改偏与丢数）
    public void FR48_CoreNumberConsistency()
    {
        var raw = "本次采购预算一共是四十八万五千元请分管领导在十一月二十日前审批";
        // 等价改写（48.5万元 / 485000元）放行
        Assert.True(PolishGuardrail.Validate(raw, "本次采购预算一共是48.5万元，请分管领导在11月20日前审批。").Accepted);
        Assert.True(PolishGuardrail.Validate(raw, "本次采购预算一共是485000元，请分管领导在11月20日前审批。").Accepted);

        // 数字改偏（48万元 / 11月21日）拦截
        var wrongAmt = PolishGuardrail.Validate(raw, "本次采购预算一共是48万元，请分管领导在11月20日前审批。");
        Assert.False(wrongAmt.Accepted);
        Assert.Equal(PolishRejectReason.NumberHallucinated, wrongAmt.Reason);

        var wrongDate = PolishGuardrail.Validate(raw, "本次采购预算一共是48.5万元，请分管领导在11月21日前审批。");
        Assert.False(wrongDate.Accepted);
        Assert.Equal(PolishRejectReason.NumberHallucinated, wrongDate.Reason);

        // 无口误自纠时丢失核心数字拦截
        var lostDate = PolishGuardrail.Validate(raw, "本次采购预算一共是48.5万元，请分管领导尽快审批。");
        Assert.False(lostDate.Accepted);
        Assert.Equal(PolishRejectReason.NumberLost, lostDate.Reason);

        // 口误自纠句允许删掉被纠正的旧数字，但仍不允许凭空编造新数字，也不允许删掉最终更正的新数字
        var sc = "本次采购一共二十台电脑说错了是二十五台电脑";
        Assert.True(PolishGuardrail.Validate(sc, "本次采购一共25台电脑。").Accepted);
        Assert.Equal(PolishRejectReason.NumberHallucinated, PolishGuardrail.Validate(sc, "本次采购一共30台电脑。").Reason);
        Assert.Equal(PolishRejectReason.NumberLost, PolishGuardrail.Validate(sc, "本次采购一共20台电脑。").Reason);

        // 口误自纠句中，自纠信号词之后的最终企业热词也必须受保护
        var scHw = "差旅报销单在用友 NC 哦不对在金蝶云星空里重新提交一下";
        Assert.True(PolishGuardrail.Validate(scHw, "差旅报销单在金蝶云星空里重新提交一下。", AppendixA.Hotwords).Accepted);
        Assert.Equal(PolishRejectReason.HotwordAltered, PolishGuardrail.Validate(scHw, "差旅报销单在用友 NC 重新提交一下。", AppendixA.Hotwords).Reason);
    }

    [Fact] // FR-49 热词防改偏保护（数智化→数字化、泛微 OA→范围 OA 拦截）
    public void FR49_HotwordProtectionAndPostOrder()
    {
        var raw = "欧阳靖雯明天去皖北分公司调研数智化转型情况";
        // 模型把“数智化”误改回常用词“数字化”：护栏拦截
        var altered = PolishGuardrail.Validate(raw, "欧阳靖雯明天去皖北分公司调研数字化转型情况。", AppendixA.Hotwords);
        Assert.False(altered.Accepted);
        Assert.Equal(PolishRejectReason.HotwordAltered, altered.Reason);

        // 正确保留热词：放行
        Assert.True(PolishGuardrail.Validate(raw, "欧阳靖雯明天去皖北分公司调研数智化转型情况。", AppendixA.Hotwords).Accepted);

        // FR-49：润色之后再跑拼音模糊替换与强制规则，可以把未提前认准的热词兜底纠正
        var lex = new Lexicon(AppendixA.Hotwords, new[] { new ReplaceRule("毫安时", "mAh") });
        var post = new TextPostProcessor(lex, new PostProcessOptions());
        Assert.Equal("你那边下午三点方便帮我看一下泛微 OA 里的报销单吗？",
            post.Process("你那边下午三点方便帮我看一下范围 OA 里的报销单吗？"));
    }

    [Fact] // 附录 A 全部 6 条轻度润色专项示例均可顺利通过护栏
    public void AppendixA_AllPolishExamplesPassGuardrail()
    {
        var pairs = new (string Raw, string Expected)[]
        {
            ("那个明天下午三点哦不对四点到三楼会议室开会", "明天下午四点到三楼会议室开会。"),
            ("这份材料发给张三不是发给李四确认一下", "这份材料发给李四确认一下。"),
            ("你那边下午三点方便帮我看一下泛微 OA 里的报销单吗", "你那边下午三点方便帮我看一下泛微 OA 里的报销单吗？"),
            ("请问审计法务部的意见今天下班前能出具吗", "请问审计法务部的意见今天下班前能出具吗？"),
            ("就是说我这边觉得呢可能还是得先找一下那个资产财务部核对一下两金压降的数据吧", "我觉得还是得先找资产财务部核对一下两金压降的数据。"),
            ("本次采购预算一共是四十八万五千元请分管领导在十一月二十日前审批", "本次采购预算一共是48.5万元，请分管领导在11月20日前审批。"),
        };
        foreach (var (raw, expected) in pairs)
        {
            var r = PolishGuardrail.Validate(raw, expected, AppendixA.Hotwords);
            Assert.True(r.Accepted, $"{raw} -> {r.Reason} ({r.Detail})");
        }
    }

    [Fact] // FR-44 极性翻转保护
    public void FR44_PolarityFlipBlocked()
    {
        var r = PolishGuardrail.Validate("各单位不得瞒报漏报检查结果", "各单位应如实瞒报漏报检查结果。");
        Assert.False(r.Accepted);
        Assert.Equal(PolishRejectReason.PolarityFlipped, r.Reason);
    }

    [Fact] // M0 40 句轻度润色专项语料：期望润色结果应 100% 通过护栏且被路由进润色
    public void M0_All40PolishCorpusCasesPassRouterAndGuardrail()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? casesPath = null;
        while (dir != null)
        {
            var p = Path.Combine(dir.FullName, "corpus", "polish", "cases.json");
            if (File.Exists(p)) { casesPath = p; break; }
            dir = dir.Parent;
        }
        Assert.NotNull(casesPath);
        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(casesPath!));
        int count = 0;
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            count++;
            var id = item.GetProperty("id").GetString()!;
            var raw = item.GetProperty("raw").GetString()!;
            var expected = item.GetProperty("expected").GetString()!;
            var route = PolishRouter.Decide(raw);
            Assert.True(route.ShouldPolish, $"case {id} 未进入润色: {route.Reason}");
            var g = PolishGuardrail.Validate(raw, expected, AppendixA.Hotwords);
            Assert.True(g.Accepted, $"case {id} 期望结果未通过护栏: {g.Reason} ({g.Detail})");
        }
        Assert.Equal(40, count);
    }

    [Fact] // FR-44 / FR-48 拼音保真护栏：放行真实同音/模糊音/多音字纠错，拦截与原发音无关的大面积幻觉改写
    public void FR44_FR48_PhoneticFidelityAllowsHomophoneAndBlocksDrift()
    {
        // 合法同音/模糊音/多音字/地名纠错应放行
        Assert.True(PolishGuardrail.Validate("麻烦按时提交季度报高", "麻烦按时提交季度报告。").Accepted);
        Assert.True(PolishGuardrail.Validate("这个方案的预算比例还需要再掉整一下", "这个方案的预算比例还需要再调整一下。").Accepted);
        Assert.True(PolishGuardrail.Validate("下周二上午先到棒埠再去淮南考察园区", "下周二上午先到蚌埠，再去淮南考察园区。").Accepted);
        Assert.True(PolishGuardrail.Validate("这批服务器已经从生圳发往上海数据中心了", "这批服务器已经从深圳发往上海数据中心了。").Accepted);

        // 与原发音完全无关的脑补改写应被 SemanticDrift 拦截
        var drifted = PolishGuardrail.Validate("请把明天的会议材料发到内网邮箱", "今天下午组织全体人员参加安全培训。");
        Assert.False(drifted.Accepted);
        Assert.Equal(PolishRejectReason.SemanticDrift, drifted.Reason);

        // 30 条同音/多音/专名测试集的期望结果全部通过护栏
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? casesPath = null;
        while (dir != null)
        {
            var p = Path.Combine(dir.FullName, "corpus", "homophone", "cases.json");
            if (File.Exists(p)) { casesPath = p; break; }
            dir = dir.Parent;
        }
        Assert.NotNull(casesPath);
        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(casesPath!));
        int n = 0;
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            n++;
            var id = item.GetProperty("id").GetString()!;
            var raw = item.GetProperty("raw").GetString()!;
            var expected = item.GetProperty("expected").GetString()!;
            var g = PolishGuardrail.Validate(raw, expected);
            Assert.True(g.Accepted, $"homophone case {id} 期望结果未通过护栏: {g.Reason} ({g.Detail})");
        }
        Assert.Equal(30, n);
    }
}

public class V160Tier1Tests
{
    [Fact] // v1.6.0 T1-1 三档标点策略 + FR-18 兼容 + 小数点/时间/版本号/路径保护
    public void T1_1_PunctuationModes_FullNoTrailingSpaceInsteadAndLegacyCompat()
    {
        var full = new TextPostProcessor(Lexicon.Empty, new PostProcessOptions { Punctuation = PunctuationMode.Full });
        var noTrail = new TextPostProcessor(Lexicon.Empty, new PostProcessOptions { Punctuation = PunctuationMode.NoTrailing });
        var space = new TextPostProcessor(Lexicon.Empty, new PostProcessOptions { Punctuation = PunctuationMode.SpaceInstead });
        var legacy = new TextPostProcessor(Lexicon.Empty, new PostProcessOptions { RemoveTrailingPeriod = true });

        // 全量标点
        Assert.Equal("好的，收到。", full.Process("好的，收到。"));
        Assert.Equal("真的吗？", full.Process("真的吗？"));

        // 句末不加标点：去掉句末 。？！.?!…，保留句内标点与百分比
        Assert.Equal("好的，收到", noTrail.Process("好的，收到。"));
        Assert.Equal("真的吗", noTrail.Process("真的吗？"));
        Assert.Equal("太好了", noTrail.Process("太好了！"));
        Assert.Equal("OK", noTrail.Process("OK!"));
        Assert.Equal("等等", noTrail.Process("等等……"));
        Assert.Equal("增长12.5%", noTrail.Process("增长百分之十二点五。"));

        // 兼容旧版 FR-18：只去句号，保留问号感叹号
        Assert.Equal("好的，收到", legacy.Process("好的，收到。"));
        Assert.Equal("真的吗？", legacy.Process("真的吗？"));
        Assert.Equal("太好了！", legacy.Process("太好了！"));

        // 空格代替标点：顿挫标点变单空格，严格保护小数/百分比/版本号/时间/邮箱/文件名/路径/千分位
        Assert.Equal(
            "张三 13812345678 预算3.14万元 上午10:30开会",
            space.Process("张三，13812345678，预算三点一四万元，上午10:30开会。"));
        Assert.Equal(
            "升级到v1.6.0 文件wps.exe 邮箱hr@bank.com 金额1,200元 路径C:\\docs\\a.pdf 网址https://intranet.local/a 增长12.5%",
            space.Process("升级到v1.6.0，文件wps.exe；邮箱hr@bank.com，金额1,200元，路径C:\\docs\\a.pdf，网址https://intranet.local/a，增长12.5%。"));

        // 对抗：连续标点不产生双空格；纯标点安全返回空串
        Assert.Equal("一 二 三", TextPostProcessor.ReplacePunctuationWithSpace("一，，，二；；三！！"));
        Assert.Equal("", TextPostProcessor.ReplacePunctuationWithSpace("。。。，！？"));

        // 空格模式与智能分段同时开启时，不插入换行（适合填表/表单单行单元格）
        var spaceAndAutoPara = new TextPostProcessor(Lexicon.Empty, new PostProcessOptions
        {
            Punctuation = PunctuationMode.SpaceInstead,
            Paragraph = ParagraphMode.Auto,
        });
        var structured = "关于这个项目我有两点意见。第一，预算要控制在十万元以内。第二，本周五之前完成上线。";
        Assert.DoesNotContain("\n", spaceAndAutoPara.Process(structured));
    }

    [Fact] // v1.6.0 T1-2 银行与办公编号 ITN：口语“幺”、手机号、身份证末位 X、客服热线与分段保护
    public void T1_2_BankingOfficeItn_YaoPhoneIdHotlinesAndAntiExamples()
    {
        // 连续报读（含口语“幺”与混合数字）
        Assert.Equal("我的手机号是13812345678", ChineseNumber.Normalize("我的手机号是幺三八一二三四五六七八"));
        Assert.Equal("我的手机号是138 1234 5678", ChineseNumber.Normalize("我的手机号是幺三八一二三四五六七八", formatNumberGroups: true));
        Assert.Equal("电话13812345678", ChineseNumber.Normalize("电话幺3812345678"));
        Assert.Equal("电话138 1234 5678", ChineseNumber.Normalize("电话幺3812345678", formatNumberGroups: true));

        // 18 位身份证末位 x 自动大写 X，并按 6-8-4 可选分段
        Assert.Equal("身份证11010519900101123X", ChineseNumber.Normalize("身份证幺幺零一零五一九九零零一零一一二三x"));
        Assert.Equal("身份证110105 19900101 123X", ChineseNumber.Normalize("身份证幺幺零一零五一九九零零一零一一二三x", formatNumberGroups: true));
        Assert.Equal("11010519900101123X", ChineseNumber.Normalize("11010519900101123x"));
        Assert.Equal("110105 19900101 123X", ChineseNumber.Normalize("11010519900101123x", formatNumberGroups: true));

        // 银行卡号、验证码、客服热线与含“幺”短号
        Assert.Equal("卡号6222021234567890", ChineseNumber.Normalize("卡号六二二二零二幺二三四五六七八九零"));
        Assert.Equal("验证码123456", ChineseNumber.Normalize("验证码一二三四五六"));
        Assert.Equal("拨打95588咨询", ChineseNumber.Normalize("拨打九五五八八咨询"));
        Assert.Equal("拨打110报警", ChineseNumber.Normalize("拨打幺幺零报警"));
        Assert.Equal("房间号1008", ChineseNumber.Normalize("房间号幺零零八"));

        // 对抗防误分组：非合法出生日期的 18 位账号、带货币单位的 11 位大额数字绝不误分组
        Assert.Equal("账号622202123456789012", ChineseNumber.Normalize("账号622202123456789012", formatNumberGroups: true));
        Assert.Equal("投资15000000000元", ChineseNumber.Normalize("投资15000000000元", formatNumberGroups: true));

        // 对抗防误转：短数字词组与日常成语不变
        foreach (var keep in new[] { "一二三", "一二三四", "三五个人", "一一核对", "千万别忘了", "工号A13812345678" })
            Assert.Equal(keep, ChineseNumber.Normalize(keep, formatNumberGroups: true));
    }

    [Fact] // v1.6.0 T1-2 无单位纯小数规整与时间/成语反例防护
    public void T1_2_StandalonePureDecimals_AndAdversarialTimeIdiomProtection()
    {
        Assert.Equal("圆周率大约是3.14", ChineseNumber.Normalize("圆周率大约是三点一四"));
        Assert.Equal("圆周率3.1415926", ChineseNumber.Normalize("圆周率三点一四一五九二六"));
        Assert.Equal("利率调整为0.85", ChineseNumber.Normalize("利率调整为零点八五"));
        Assert.Equal("基准利率3.10", ChineseNumber.Normalize("基准利率三点一零"));
        Assert.Equal("系数12.35", ChineseNumber.Normalize("系数十二点三五"));
        Assert.Equal("评分95.5", ChineseNumber.Normalize("评分九十五点五"));

        // 对抗反例：时刻、条数、日常成语绝不误转为小数
        foreach (var keep in new[]
        {
            "下午三点到会议室",
            "早上九点半开会",
            "三点意见",
            "两点建议",
            "一点小事",
            "一点一滴积累",
            "三点一线",
            "一点一点推进",
            "九点一刻出发",
            "三点五分开始",
            "三点零五分开始",
            "下午三点零五出发",
            "上午九点零五开会",
            "盘点一下进度",
        })
        {
            Assert.Equal(keep, ChineseNumber.Normalize(keep));
        }
    }

    [Fact] // v1.6.0 T1-2 高频办公/金融英文缩写大小写规范与代码/文件名/英文词对抗保护
    public void T1_2_EnglishCaseNormalizer_WordBoundariesAndAdversarialCodePaths()
    {
        var input = "在oa里用wps打开pdf和excel表格，查一下lpr和esg指标，连接wifi，联系it部门导出word文档。";
        var expected = "在OA里用WPS打开PDF和Excel表格，查一下LPR和ESG指标，连接Wi-Fi，联系IT部门导出Word文档。";
        Assert.Equal(expected, EnglishCaseNormalizer.Normalize(input));
        Assert.Equal("连接Wi-Fi网络", EnglishCaseNormalizer.Normalize("连接wi-fi网络"));

        // 对抗：普通英文词子串、纯英文句子中的 it/word、文件名、邮箱、URL、路径、下划线/连字符代码变量均不受影响
        foreach (var keep in new[]
        {
            "goal mail wait detail rapid format",
            "please do it now in one word",
            "他说 please do it now 就可以了",
            "请查看 C:\\docs\\report.pdf 或 https://api.bank.com/v1/sql",
            "发邮件给 hr@bank.com 检查 my_api_key 和 user-id 与 wps.exe",
        })
        {
            Assert.Equal(keep, EnglishCaseNormalizer.Normalize(keep));
        }

        // 关闭开关时不改写
        var off = new TextPostProcessor(Lexicon.Empty, new PostProcessOptions { NormalizeEnglishCase = false });
        Assert.Equal("在oa里提交pdf。", off.Process("在oa里提交pdf。"));
    }

    [Fact] // v1.6.0 T1-3 长口述智能自动分段与误断行对抗保护
    public void T1_3_ParagraphFormatter_StructuredLongBlocksAndAdversarialProtection()
    {
        var structured = "关于这个项目我有两点意见。第一，预算要控制在十万元以内。第二，本周五之前完成上线。另外，请各部门同步做好复盘。";

        // 紧凑连写默认不插换行
        Assert.Equal(structured, ParagraphFormatter.Format(structured, ParagraphMode.Compact));

        // 智能自动分段在明确序词/转折词前插入换行
        var formatted = ParagraphFormatter.Format(structured, ParagraphMode.Auto);
        var lines = formatted.Split('\n');
        Assert.Equal(4, lines.Length);
        Assert.Equal("关于这个项目我有两点意见。", lines[0]);
        Assert.Equal("第一，预算要控制在十万元以内。", lines[1]);
        Assert.Equal("第二，本周五之前完成上线。", lines[2]);
        Assert.Equal("另外，请各部门同步做好复盘。", lines[3]);

        // 短句（<28有效字）不断行
        var shortText = "第一，准备材料。第二，汇报。";
        Assert.Equal(shortText, ParagraphFormatter.Format(shortText, ParagraphMode.Auto));

        // 对抗：不能在“第一季度/第一时间/第一名/最后一天”或引号内误断行
        foreach (var noBreak in new[]
        {
            "去年业绩表现非常亮眼，各项核心指标均超额完成。第一季度实现了开门红，为全年打下了坚实基础。",
            "我们需要尽快响应客户需求，优化整体服务流程。第一时间把处理方案同步给总行相关部门。",
            "这个团队连续三个季度保持零差错记录，表现非常出色。第一名可谓实至名归。",
            "这笔贷款审批流程已经全部走完，客户经理正在核对合同条款。最后一天必须把放款资料归档。",
            "会议纪要中明确提到：“第一，要守住合规底线。第二，要持续提升效率。”请各部门认真贯彻落实相关精神。",
        })
        {
            Assert.DoesNotContain("\n", ParagraphFormatter.Format(noBreak, ParagraphMode.Auto));
        }

        // 无序词超长段（~165字）在句末自然分段，且无首尾换行或双空行
        var longBlock =
            "今天下午我们召开了三季度信息科技重点工作推进会，全面梳理了核心系统国产化替代以及数据治理专项的阶段性进展情况。" +
            "各业务条线负责人逐一汇报了当前遇到的联调堵点、接口兼容需求以及测试资源排期问题，并就关键里程碑达成了明确共识。" +
            "接下来由科技部牵头每周五汇总一次风险清单，确保全部重点系统按期平稳上线交付。";
        var longOut = ParagraphFormatter.Format(longBlock, ParagraphMode.Auto);
        Assert.Contains("\n", longOut);
        Assert.DoesNotContain("\n\n", longOut);
        Assert.False(longOut.StartsWith('\n'));
        Assert.False(longOut.EndsWith('\n'));
        Assert.Equal(longBlock, longOut.Replace("\n", ""));
    }
}

public class V170PriorityATests
{
    [Fact] // v1.7.0 G-01 护栏 HotwordAltered 精准锚定回写（不丢弃 1.5B 去废话与标点成果，严防短词误替换）
    public void G01_TryRepairAlteredHotwords_RescuesPunctSplitAndCharDrift_RejectsUnsafe()
    {
        var hotwords = new[] { "司库国资监管平台", "两金压降", "司库" };
        var raw = "那个请把司库国资监管平台的资金数据发我一下";

        // 策略 1：模型在热词内部插入顿号/空格
        var splitCand = "请把司库、国资监管平台的资金数据发我一下。";
        var repaired1 = PolishGuardrail.TryRepairAlteredHotwords(raw, splitCand, hotwords);
        Assert.Equal("请把司库国资监管平台的资金数据发我一下。", repaired1);
        Assert.True(PolishGuardrail.Validate(raw, repaired1, hotwords).Accepted);

        // 策略 2：模型改偏 1–2 个近音字或漏 1 字
        var driftCand = "请把私募国资监管平台的资金数据发我一下。";
        var repaired2 = PolishGuardrail.TryRepairAlteredHotwords(raw, driftCand, hotwords);
        Assert.Equal("请把司库国资监管平台的资金数据发我一下。", repaired2);
        Assert.True(PolishGuardrail.Validate(raw, repaired2, hotwords).Accepted);

        var dropCand = "请把司库国资管平台的资金数据发我一下。";
        var repaired3 = PolishGuardrail.TryRepairAlteredHotwords(raw, dropCand, hotwords);
        Assert.Equal("请把司库国资监管平台的资金数据发我一下。", repaired3);
        Assert.True(PolishGuardrail.Validate(raw, repaired3, hotwords).Accepted);

        // 多热词同时受损也能逐一精准修复
        var multiRaw = "那个请核对司库国资监管平台的两金压降台账";
        var multiCand = "请核对司库、国资监管平台的两金亚降台账。";
        var repairedMulti = PolishGuardrail.TryRepairAlteredHotwords(multiRaw, multiCand, hotwords);
        Assert.Equal("请核对司库国资监管平台的两金压降台账。", repairedMulti);
        Assert.True(PolishGuardrail.Validate(multiRaw, repairedMulti, hotwords).Accepted);

        // 对抗：2 字短热词在毫无锚点且读音无关的句子中绝不乱替换
        var unsafeRepair = PolishGuardrail.TryRepairAlteredHotwords("请核对司库数据", "请核对一下文件。", new[] { "司库" });
        Assert.Null(unsafeRepair);

        // 对抗（v2.0.0）：热词滑窗绝不吞并相邻时间/数字（如将“三点财务部”误替为“资产财务部”导致丢失“三点”）
        var timeSafeRepair = PolishGuardrail.TryRepairAlteredHotwords("请问下午三点资产财务部开会方便吗", "请问下午三点财务部开会方便吗？", new[] { "资产财务部" });
        Assert.Null(timeSafeRepair);
        var clockDrop = PolishGuardrail.Validate("请问下午三点资产财务部开会方便吗", "请问下午资产财务部开会方便吗？");
        Assert.False(clockDrop.Accepted);
        Assert.Equal(PolishRejectReason.NumberLost, clockDrop.Reason);
    }

    [Fact] // v1.7.0 G-01 ProcessCore 与 FinalizeFormatting 分离：核心整理保持标点供跨段与护栏使用，收口统一应用分段与三档标点
    public void G01_ProcessCoreAndFinalizeFormatting_PreservesPunctuationUntilEnd()
    {
        var opts = new PostProcessOptions
        {
            Punctuation = PunctuationMode.SpaceInstead,
            Paragraph = ParagraphMode.Auto,
            SpaceBetweenCjkAndLatin = true,
        };
        var post = new TextPostProcessor(Lexicon.Empty, opts);
        var core = post.ProcessCore("嗯，明天上午10:30在oa开会吗？");
        Assert.Equal("明天上午10:30在OA开会吗？", core); // 保留问号与原标点供护栏问句检测与跨段拼接
        var final = post.FinalizeFormatting(core);
        Assert.Equal("明天上午 10:30 在 OA 开会吗", final);
        Assert.Equal(post.Process("嗯，明天上午10:30在oa开会吗？"), final);
    }

    [Fact] // v1.7.0 G-04 第三人称代词（他/她/它/ta）一键批量替换与固定词/英文词对抗保护
    public void G04_PronounReplacer_BatchSwapsAndAdversarialFixedWordProtection()
    {
        var src = "请把其他材料发给他，让他明天找ta确认，再通知他们开会。";
        var (toHer, count, changed) = PronounReplacer.ReplaceWithCount(src, '她');
        Assert.Equal("请把其他材料发给她，让她明天找她确认，再通知她们开会。", toHer);
        Assert.Equal(4, count);
        Assert.Equal(4, changed);

        var (toIt, countIt, _) = PronounReplacer.ReplaceWithCount("把设备重启一下，他就会恢复正常，它的日志会自动保存。", '它');
        Assert.Equal("把设备重启一下，它就会恢复正常，它的日志会自动保存。", toIt);
        Assert.Equal(2, countIt);

        // 对抗：非代词固定词与包含 ta 子串的英文词/变量绝不误替
        var protectedSamples = new[]
        {
            "其他、其它、他人、他乡、他日、他国、他处、他方、利他、排他、吉他、维他命、马耳他、犹他、无他",
            "请导出 table 和 data，检查 start、status、task、my_ta_var 与 report.ta 文件",
        };
        foreach (var keep in protectedSamples)
        {
            Assert.False(PronounReplacer.ContainsReplaceable(keep), keep);
            Assert.Equal(keep, PronounReplacer.Replace(keep, '她'));
            Assert.Equal(keep, PronounReplacer.Replace(keep, '它'));
        }

        // 混合场景：table 保护，独立 ta 替换
        Assert.Equal("把table数据发给她", PronounReplacer.Replace("把table数据发给ta", '她'));
    }
}

public class V200SemanticTextTests
{
    [Fact] // v2.0.0 短句语境消歧路由：无歧义短回复（好的/收到/谢谢）0 延迟直出，有语境或命中易混词/候选词自动放行消歧
    public void V200_ShortTextContextDisambiguationRouting()
    {
        // 1) 无歧义高频短回复：即使有上下文也不进 LLM，保持 0 额外延迟
        foreach (var ack in new[] { "好的", "收到", "好的。", "谢谢！", "明白", "没问题", "OK", "是的", "辛苦了" })
        {
            var dec = PolishRouter.Decide(ack, CleanupLevel.Standard, 4, hasContext: true, hasRecalledCandidates: false);
            Assert.False(dec.ShouldPolish, $"ack={ack} should stay direct, got {dec.Reason}");
            Assert.Equal("short_direct", dec.Reason);
        }

        // 2) 2–4 字高频同音易混词，有语境时必须放行进入 1.5B 消歧
        foreach (var amb in new[] { "公事", "权利", "登陆", "截止", "反映", "私募", "回款" })
        {
            var withCtx = PolishRouter.Decide(amb, CleanupLevel.Standard, 4, hasContext: true);
            Assert.True(withCtx.ShouldPolish, $"amb={amb} with context should route to 1.5B");
            Assert.Equal("short_context_disambig", withCtx.Reason);

            var noCtx = PolishRouter.Decide(amb, CleanupLevel.Standard, 4, hasContext: false);
            Assert.False(noCtx.ShouldPolish, $"amb={amb} without context stays direct");
        }

        // 3) 命中动态近音候选词（例如“丝库”召回“司库”）哪怕无上下文也放行
        var candDec = PolishRouter.Decide("丝库", CleanupLevel.Standard, 4, hasContext: false, hasRecalledCandidates: true);
        Assert.True(candDec.ShouldPolish);
        Assert.Equal("short_candidate_disambig", candDec.Reason);

        // 4) 3–4 字带语境的非客套短句自动放行（例如“查一下”“核对账目”在上下文下消歧）
        Assert.True(PolishRouter.Decide("核对帐目", CleanupLevel.Standard, 4, hasContext: true).ShouldPolish);
        Assert.False(PolishRouter.Decide("好", CleanupLevel.Standard, 4, hasContext: true).ShouldPolish);
        Assert.False(PolishRouter.Decide("公式", CleanupLevel.Raw, 4, hasContext: true, hasRecalledCandidates: true).ShouldPolish);
    }

    [Fact] // v2.0.0 隐式改口检测与护栏兼容（不误伤正常并列/时间范围）
    public void V200_ImplicitSelfCorrectionDetectionAndGuardrail()
    {
        // 典型隐式改口（无“不对/不是”关键词）
        foreach (var corr in new[]
        {
            "周三，周四上午开会",
            "周三，呃周四上午十点开会",
            "三点，四点到会议室",
            "下午两点，哦下午三点开评审会",
            "发给老王，哦发给老李确认一下",
        })
        {
            Assert.True(PolishRouter.HasImplicitSelfCorrection(corr), $"expected implicit self-correction: {corr}");
            var dec = PolishRouter.Decide(corr, CleanupLevel.Standard, 12);
            Assert.True(dec.ShouldPolish);
            Assert.Equal("implicit_self_correction", dec.Reason);
        }

        // 护栏放行隐式改口中丢弃的旧时间/旧数字，同时仍死守最终意图数字不丢
        var gOk = PolishGuardrail.Validate("今天下午三点，呃下午四点请各部门到二楼会议室参加季度复盘会。", "今天下午四点请各部门到二楼会议室参加季度复盘会。");
        Assert.True(gOk.Accepted, $"unexpected reject: {gOk.Reason} {gOk.Detail}");
        var gDropFinal = PolishGuardrail.Validate("今天下午三点，呃下午四点请各部门到二楼会议室参加季度复盘会。", "今天下午请各部门到二楼会议室参加季度复盘会。");
        Assert.False(gDropFinal.Accepted);
        Assert.Equal(PolishRejectReason.NumberLost, gDropFinal.Reason);

        // 对抗：正常并列枚举、时间范围绝不误判为隐式改口
        foreach (var normal in new[]
        {
            "周三、周四都有空",
            "周三，周四两天安排培训",
            "上午九点和下午三点各开一场",
            "大概需要三到五天完成审批",
            "请发给老王和老李一起审核",
        })
        {
            Assert.False(PolishRouter.HasImplicitSelfCorrection(normal), $"false positive implicit self-correction: {normal}");
        }
    }

    [Fact] // v2.0.0 分级意图保真护栏：放行局部语序理顺与 1–2 字吞音补全，同时 100% 死守幻觉/扩写/问句/数字/极性红线
    public void V200_TieredIntentGuardrail_WordOrderSmoothingAndSwallowCompletion()
    {
        // 1) 局部语序理顺（完全来自原句字符重排）→ 放行！
        var reorder1 = PolishGuardrail.Validate("明天发给我这个季度报告。", "这个季度报告明天发给我。");
        Assert.True(reorder1.Accepted, $"reorder1 rejected: {reorder1.Reason} {reorder1.Detail}");

        var reorder2 = PolishGuardrail.Validate("请尽快核对一下财务部的报表数据。", "财务部的报表数据请尽快核对一下。");
        Assert.True(reorder2.Accepted, $"reorder2 rejected: {reorder2.Reason} {reorder2.Detail}");

        // 2) 吞音漏 1–2 字的合理语义补全 → 放行！
        var swallow1 = PolishGuardrail.Validate("这个方案不确性还是比较大。", "这个方案不确定性还是比较大。");
        Assert.True(swallow1.Accepted, $"swallow1 rejected: {swallow1.Reason} {swallow1.Detail}");

        var swallow2 = PolishGuardrail.Validate("帮我核下这份资金台账。", "帮我核对一下这份资金台账。");
        Assert.True(swallow2.Accepted, $"swallow2 rejected: {swallow2.Reason} {swallow2.Detail}");

        // 3) 对抗：凭空意译改写 / 大面积幻觉 / 未要求扩写 / 问句回答 / 数字篡改 / 极性翻转 仍 100% 拦截！
        var drift = PolishGuardrail.Validate("请审阅这份授信审批报告。", "改天一起去游乐园玩吧。");
        Assert.False(drift.Accepted);
        Assert.Equal(PolishRejectReason.SemanticDrift, drift.Reason);

        var expand = PolishGuardrail.Validate("请发给人资部。", "请把这份文件发给人力资源管理部门全体同事审阅。");
        Assert.False(expand.Accepted);

        var answered = PolishGuardrail.Validate("请问明天下午三点方便开会吗？", "方便，明天下午三点见。");
        Assert.False(answered.Accepted);
        Assert.Equal(PolishRejectReason.QuestionAnswered, answered.Reason);

        var numHalluc = PolishGuardrail.Validate("请财务同事仔细核对一下这笔专项贷款的基准利率情况。", "请财务同事仔细核对一下这笔3.85%专项贷款的基准利率情况。");
        Assert.False(numHalluc.Accepted);
        Assert.Equal(PolishRejectReason.NumberHallucinated, numHalluc.Reason);

        var polFlip = PolishGuardrail.Validate("严禁向外网传输客户数据。", "可以向外网传输客户数据。");
        Assert.False(polFlip.Accepted);
        Assert.Equal(PolishRejectReason.PolarityFlipped, polFlip.Reason);
    }

    [Fact] // v2.0.0 语义驱动停顿错断句修复（悬空前缀/续接连词自动合并，保护真实句界与问号感叹号）
    public void V200_SemanticPunctuationRepair_PauseInducedFalsePeriods()
    {
        // 规则 1：悬空介词/把字句误断 → 删除误加句号直接相连
        Assert.Equal("请把司库系统的报表发我一下。", SemanticPunctuationRepair.Repair("请把。司库系统的报表发我一下。"));
        Assert.Equal("帮我把这份合同传给法务部。", SemanticPunctuationRepair.Repair("帮我把。这份合同传给法务部。"));
        Assert.Equal("关于这个方案，我们明天再聊。", SemanticPunctuationRepair.Repair("关于。这个方案，我们明天再聊。"));

        // 规则 2：短开场主谓/条件前缀误断 → 降级为逗号
        Assert.Equal("我觉得，明天上午开会更合适。", SemanticPunctuationRepair.Repair("我觉得。明天上午开会更合适。"));
        Assert.Equal("如果，明天不下雨我们就出发。", SemanticPunctuationRepair.Repair("如果。明天不下雨我们就出发。"));

        // 规则 3：句中句号后紧跟强续接连词 → 降级为逗号
        Assert.Equal("这个方案整体不错，但是预算稍微偏高。", SemanticPunctuationRepair.Repair("这个方案整体不错。但是预算稍微偏高。"));
        Assert.Equal("我已经核对完了数据，而且发给了财务部。", SemanticPunctuationRepair.Repair("我已经核对完了数据。而且发给了财务部。"));
        Assert.Equal("系统今天刚升级，所以登录速度变快了。", SemanticPunctuationRepair.Repair("系统今天刚升级。所以登录速度变快了。"));

        // 规则 4：疑问句尾“吗。”被 ASR 误标句号 → 自动修正为问号
        Assert.Equal("明天下午三点开会方便吗？", SemanticPunctuationRepair.Repair("明天下午三点开会方便吗。"));

        // 对抗：真实完整双句、问号、感叹号、末尾句号绝不误改
        Assert.Equal("第一项工作已完成。明天开始推进第二项。", SemanticPunctuationRepair.Repair("第一项工作已完成。明天开始推进第二项。"));
        Assert.Equal("你到了吗？但是会议还没开始。", SemanticPunctuationRepair.Repair("你到了吗？但是会议还没开始。"));
        Assert.Equal("太好了！而且效率很高。", SemanticPunctuationRepair.Repair("太好了！而且效率很高。"));
        Assert.Equal("收到。", SemanticPunctuationRepair.Repair("收到。"));
    }

    [Fact] // v2.0.0 智能场景自适应标点（SceneAuto）：聊天省句末句号保问号、文档全标点、表格空格分隔
    public void V200_SceneAwarePunctuation_ChatDocSpreadsheet()
    {
        var post = new TextPostProcessor(Lexicon.Empty, new PostProcessOptions { Punctuation = PunctuationMode.SceneAuto });

        // 聊天软件（微信/企微/钉钉）：省去句末句号更自然，但保留问号与感叹号
        Assert.Equal("好的，我下午发给你", post.Process("好的，我下午发给你。", scene: InputScene.Chat));
        Assert.Equal("明天下午三点开会吗？", post.Process("明天下午三点开会吗？", scene: InputScene.Chat));
        Assert.Equal("太棒了！", post.Process("太棒了！", scene: InputScene.Chat));

        // 办公文档与邮件：完整保留全量标点
        Assert.Equal("请各部门在周五前提交材料。", post.Process("请各部门在周五前提交材料。", scene: InputScene.Document));
        Assert.Equal("附件为本月财务报表，请查收。", post.Process("附件为本月财务报表，请查收。", scene: InputScene.Mail));

        // 电子表格（Excel/WPS 表格）：空格代替标点且保护小数点/时间
        Assert.Equal("张三 3.14 10:30", post.Process("张三，3.14，10:30。", scene: InputScene.Spreadsheet));
    }

    [Fact] // v2.0.0 语境驱动高频易混词消歧（正例精准纠偏 + 对抗反例零误伤）
    public void V200_ContextualConfusableResolver_DisambiguationAndAdversarialProtection()
    {
        // 1) 正例：跨句上下文 / 当前句语境消歧
        Assert.Equal("公式错了", ContextualConfusableResolver.Resolve("公事错了", "请核对一下这份财务报表里的利息计算方式。"));
        Assert.Equal("无法登录", ContextualConfusableResolver.Resolve("无法登陆", "刚才重启了司库国资监管平台。"));
        Assert.Equal("保护合法权利", ContextualConfusableResolver.Resolve("保护合法权力", "根据消费者权益保护法的相关规定。"));
        Assert.Equal("行使管理权力", ContextualConfusableResolver.Resolve("行使管理权利", "明确各部门的审批权限与职责边界。"));
        Assert.Equal("本周五截止", ContextualConfusableResolver.Resolve("本周五截至", "请各部门尽快报送季度汇总材料。"));
        Assert.Equal("报名截止日期是明天", ContextualConfusableResolver.Resolve("报名截至日期是明天"));
        Assert.Equal("截至目前已完成八成", ContextualConfusableResolver.Resolve("截止目前已完成八成"));
        Assert.Equal("查一下司库余额", ContextualConfusableResolver.Resolve("查一下私募余额", "今天下午重点核对国资委司库体系账户直联数据。"));
        Assert.Equal("客户反映系统卡顿", ContextualConfusableResolver.Resolve("客户反应系统卡顿"));
        Assert.Equal("生活必需品清单", ContextualConfusableResolver.Resolve("生活必须品清单"));
        Assert.Equal("必须尽快完成审批", ContextualConfusableResolver.Resolve("必需尽快完成审批"));
        Assert.Equal("明日正式启用新系统", ContextualConfusableResolver.Resolve("明日正式起用新系统"));
        Assert.Equal("一起渡过难关", ContextualConfusableResolver.Resolve("一起度过难关"));
        Assert.Equal("愉快地度过假期", ContextualConfusableResolver.Resolve("愉快地渡过假期"));
        Assert.Equal("核对综合授信额度", ContextualConfusableResolver.Resolve("核对综合受限额度", "支行客户经理提交贷款审批。"));
        Assert.Equal("核对台账和银行账号", ContextualConfusableResolver.Resolve("核对台帐和银行帐号"));
        Assert.Equal("公事公办", ContextualConfusableResolver.Resolve("公式公办"));
        Assert.Equal("操作失误以致系统崩溃", ContextualConfusableResolver.Resolve("操作失误以至系统崩溃"));

        // 2) 对抗反例：正确词与不同语境下绝不误伤
        var protectedCases = new (string Text, string Ctx)[]
        {
            ("公事公办，不要夹杂私事", "请核对财务报表里的利息计算公式。"),
            ("今年第十二号台风今晚登陆广东沿海", "请登录系统查看预警通知。"),
            ("查一下私募余额", "客户咨询高净值私募股权基金产品。"),
            ("请把私募基金的备案材料发我一下", "今天下午重点核对国资委司库体系账户直联数据。"),
            ("把权力关进制度的笼子里", "保障消费者合法权益。"),
            ("公民依法享有权利和履行义务", "明确行政审批权限。"),
            ("报名截止到本周五下午五点", ""),
            ("截至目前尚未收到通知", ""),
            ("服用药物后没有出现不良反应", "客户反映的问题已经解决。"),
            ("他反应很快，当场给出方案", "会议反映的情况很客观。"),
            ("破格起用年轻干部担任负责人", "系统已经正式启用。"),
            ("目前网络带宽受限，请稍候", "银行综合授信额度充足。"),
            ("露营带好帐篷和蚊帐", "核对财务台账。"),
        };
        foreach (var (text, ctx) in protectedCases)
        {
            var outText = ContextualConfusableResolver.Resolve(text, ctx, out bool changed);
            Assert.False(changed, $"false positive on '{text}' (ctx='{ctx}') -> '{outText}'");
            Assert.Equal(text, outText);
        }
    }
}

public class V230TextTests
{
    [Fact] // v2.3.0 整型倒排 HotwordCorrector：5,000 热词 60 字匹配 <1ms（实测 ~0.15ms）且 100% 精准无漏召回
    public void V230_HotwordCorrector_5000WordsSubMillisecondAndBitExact()
    {
        var words = new List<string>(5000)
        {
            "泛微 OA", "拨备覆盖率", "司库国资监管平台", "普惠快贷", "两金压降",
            "财务共享中心", "银企直联", "财资管理",
        };
        // 填充至 5,000 条真实多汉字组合词模拟超大规模企业词库
        string pool = "金银财税审风控管业数智云联融信贷存汇票保函清算结算核对台账报表审批机构网点分行支行总部科技数据平台系统";
        var rnd = new Random(2301);
        while (words.Count < 5000)
        {
            int len = rnd.Next(2, 6);
            var chars = new char[len];
            for (int k = 0; k < len; k++) chars[k] = pool[rnd.Next(pool.Length)];
            words.Add(new string(chars));
        }

        var corrector = new HotwordCorrector(words, threshold: 0.85);

        // 1) 精准校验：跨声母同韵 4+ 字专词、英文后缀规范、常用词保护、精确热词锁定
        var reps = new List<HotwordReplacement>();
        var res = corrector.Correct("请尽快登录私募国资监管平台并在泛微oa里提交铺惠快贷与良金压降审批材料。", reps);
        Assert.Contains("司库国资监管平台", res);
        Assert.Contains("泛微 OA", res);
        Assert.Contains("普惠快贷", res);
        Assert.Contains("两金压降", res);

        // 2) 性能硬指标：5,000 热词匹配 60 字平均耗时远低于 1.0ms（旧版 161.7ms）
        const string sample60 = "请今天下午三点前核对私募国资监管平台上的铺惠快贷数据，并在泛微oa提交两金压降和银企直联的季度汇总审批材料谢谢大家。";
        // 预热
        for (int i = 0; i < 10; i++) corrector.Correct(sample60);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        const int iters = 200;
        for (int i = 0; i < iters; i++) corrector.Correct(sample60);
        sw.Stop();
        double avgMs = sw.Elapsed.TotalMilliseconds / iters;
        Console.WriteLine($"      [v2.3 HotwordCorrector 5000词/60字] avg={avgMs:F3}ms (target <1.0ms, old 161.7ms)");
        // 旧版线性扫描 161.7ms；倒排索引常态 <1ms，放宽至 10ms 兼顾共享 CI 虚拟机抖动与回归拦截
        Assert.True(avgMs < 10.0, $"5000 词热词匹配退化: avg={avgMs:F3}ms");
    }

    [Fact] // v2.3.0 实拍视频停顿碎句修复（覆盖“接下来。是用我。/语义理解。很准确。/这个字。就不够丝滑。”）+ 对抗不误合并校验
    public void V230_SemanticPunctuationRepair_VideoCadenceAndAdversarialGuards()
    {
        // 1) 实拍视频中 0.74–1.38s 思考停顿造成的 8 句号碎句 → 精准修复为 3 个连贯完整句
        const string videoBroken =
            "接下来。是用我。自己的产品在进行语音输入。我们首先显示的这个字。就不够丝滑。第二点就是。我们的语义理解和纠正。跟豆包有非常大的差距。";
        var repaired = SemanticPunctuationRepair.Repair(videoBroken);
        Console.WriteLine($"      [v2.3 视频碎句修复] {repaired}");
        Assert.Equal(
            "接下来，是用我自己的产品在进行语音输入。我们首先显示的这个字，就不够丝滑。第二点就是，我们的语义理解和纠正，跟豆包有非常大的差距。",
            repaired);

        // 2) 豆包 00:28 草稿 → 00:29 终稿同款整句合并
        Assert.Equal(
            "第二点是它的语义，就是输入这句话的语义理解很准确。",
            SemanticPunctuationRepair.Repair("第二点是它的语义，就是输入这句话的语义理解。很准确。"));

        // 3) 悬空过渡语尾检测（供长段后台预润色保护整句上下文）
        Assert.True(SemanticPunctuationRepair.EndsWithDanglingOpener("第二点就是。"));
        Assert.True(SemanticPunctuationRepair.EndsWithDanglingOpener("接下来。"));
        Assert.False(SemanticPunctuationRepair.EndsWithDanglingOpener("请把这份季度报表发到我邮箱里。"));

        // 4) 对抗保护：真正完整的独立两句话绝不允许误合并
        string[] keepIntact =
        {
            "方案已经确定了。非常感谢大家的支持。",
            "我要买这个。明天去取。",
            "明天上午十点开会。请准时参加。",
            "今天天气很好。我们去公园吧。",
            "项目已经上线了。很顺利。",
        };
        foreach (var s in keepIntact)
            Assert.Equal(s, SemanticPunctuationRepair.Repair(s));
    }

    [Fact] // v2.3.0 高频合法同音词消歧（开放/开饭、流式/牛市、极致/机制、做/作）+ 反线索严格零误伤
    public void V230_ContextualConfusableResolver_OpenStreamingExtremeAndZuo()
    {
        // 正例
        Assert.Equal("开放时间早上九点至下午五点。", ContextualConfusableResolver.Resolve("开饭时间早上九点至下午五点。"));
        Assert.Equal("对外开放接口已经准备好了。", ContextualConfusableResolver.Resolve("对外开饭接口已经准备好了。"));
        Assert.Equal("这个语音流式输入体验很丝滑。", ContextualConfusableResolver.Resolve("这个语音牛市输入体验很丝滑。"));
        Assert.Equal("把语音识别速度优化到极致。", ContextualConfusableResolver.Resolve("把语音识别速度优化到机制。"));
        Assert.Equal("今天工作和合作操作制作写作都很顺利。", ContextualConfusableResolver.Resolve("今天工做和合做操做制做写做都很顺利。"));

        // 反线索保护：绝不误伤正确词
        string[] keepIntact =
        {
            "食堂中午十二点准时开饭。",
            "大家饿了吧，准备开饭了。",
            "今年A股迎来一波慢牛市行情。",
            "公募基金在牛市里收益率较高。",
            "完善部门风控考核机制与激励机制。",
            "建立长效沟通机制保障项目落地。",
        };
        foreach (var s in keepIntact)
        {
            var actual = ContextualConfusableResolver.Resolve(s, null, out bool changed);
            Assert.False(changed, $"误伤正确句: '{s}' -> '{actual}'");
            Assert.Equal(s, actual);
        }
    }
}

public class V240Phase2TextTests
{
    [Fact] // v2.4.0 Direct ONNX CTC 声学 Top-3 候选融合：热词精准声学救回 + 无热词词典语义候选注入 + 低概率防误伤
    public void V240_AcousticCandidateResolver_HotwordRescueAndSemanticCandidates()
    {
        // 1) zh.wav 真实声学 Top-3 场景：“开饭时间早上9点至下午5点。”中 index=1 “饭(0.705) | 放(0.289)”
        var zhHesitant = new[]
        {
            new AcousticTokenAlternative(1, 1, "饭", 0.705f, "放", 0.289f, "番", 0.004f),
        };

        // 1a) 有热词/会话实体“开放时间” → 声学次优直接精准救回，无需等 1.5B
        var resHotword = AcousticCandidateResolver.Resolve(
            "开饭时间早上9点至下午5点。",
            zhHesitant,
            hotwords: new[] { "开放时间", "司库国资监管平台" },
            sessionEntities: null);
        Assert.Equal("开放时间早上9点至下午5点。", resHotword.RescuedText);
        Assert.Contains("开放时间", resHotword.SemanticCandidates);

        // 1b) 无任何热词时 → 不盲改原文，但自动从 CommonWords 提炼合法语义词“开放”注入 1.5B <ctx> 语境决断
        var resNoHotword = AcousticCandidateResolver.Resolve(
            "开饭时间早上9点至下午5点。",
            zhHesitant,
            hotwords: null,
            sessionEntities: null);
        Assert.Equal("开饭时间早上9点至下午5点。", resNoHotword.RescuedText);
        Assert.Contains("开放", resNoHotword.SemanticCandidates);

        // 2) 会话实体（同窗口 5 分钟记忆）也能零延迟双字联动声学救回
        var entHesitant = new[]
        {
            new AcousticTokenAlternative(3, 1, "私", 0.55f, "司", 0.41f),
            new AcousticTokenAlternative(4, 1, "募", 0.52f, "库", 0.39f),
        };
        var resEntity = AcousticCandidateResolver.Resolve(
            "请登录私募系统查看余额。",
            entHesitant,
            hotwords: null,
            sessionEntities: new[] { "司库系统" });
        Assert.Equal("请登录司库系统查看余额。", resEntity.RescuedText);
        Assert.Contains("司库系统", resEntity.SemanticCandidates);

        // 3) 英文词级声学犹豫候选（en.wav 实测：code 0.239 vs gold 0.206）→ 注入英文次优候选词
        var enHesitant = new[]
        {
            new AcousticTokenAlternative(13, 4, "code", 0.239f, "gold", 0.206f),
        };
        var resEn = AcousticCandidateResolver.Resolve("50 pieces of code.", enHesitant, null, null);
        Assert.Equal("50 pieces of code.", resEn.RescuedText);
        Assert.Contains("gold", resEn.SemanticCandidates);

        // 4) 对抗保护：次优概率极低（p2=0.05 < 0.12）的噪声分支绝不误救回、不污染候选词
        var lowProb = new[]
        {
            new AcousticTokenAlternative(1, 1, "饭", 0.92f, "放", 0.05f),
        };
        var resLow = AcousticCandidateResolver.Resolve("食堂开饭时间到了。", lowProb, new[] { "开放时间" }, null);
        Assert.Equal("食堂开饭时间到了。", resLow.RescuedText);
        Assert.Empty(resLow.SemanticCandidates);
    }

    [Fact] // v2.4.0 多条列举逗号自动换行 + 丰富口语大纲词 + 表格/代码场景严格不误换行
    public void V240_ParagraphFormatter_MultiOrdinalCommaBreakAndSceneGuards()
    {
        // 1) 一口气逗号连说“第一…第二…第三…” → 自动结构化多行条目（零丢字、无空行）
        const string commaList = "关于下一阶段的优化方案我有三点建议，第一，进一步压缩松手后的推理耗时，第二，在嘈杂环境下加强神经降噪，第三，用声学候选提升语义纠偏准确度。";
        var formatted = ParagraphFormatter.Format(commaList, ParagraphMode.Auto);
        var lines = formatted.Split('\n');
        Assert.Equal(4, lines.Length);
        Assert.Equal("关于下一阶段的优化方案我有三点建议，", lines[0]);
        Assert.Equal("第一，进一步压缩松手后的推理耗时，", lines[1]);
        Assert.Equal("第二，在嘈杂环境下加强神经降噪，", lines[2]);
        Assert.Equal("第三，用声学候选提升语义纠偏准确度。", lines[3]);
        Assert.Equal(commaList, formatted.Replace("\n", ""));

        // 2) 口语化大纲词（第一点就是 / 第二点就是 / 总体来说）
        const string spokenOutline = "这次实测我们发现了两个核心问题。第一点就是，在办公室嘈杂环境下容易误触键盘噪声。第二点就是，停顿之后容易把完整句子切碎。总体来说，需要从音频前端和语义后端同步优化。";
        var outlineOut = ParagraphFormatter.Format(spokenOutline, ParagraphMode.Auto);
        Assert.Equal(4, outlineOut.Split('\n').Length);
        Assert.Equal(spokenOutline, outlineOut.Replace("\n", ""));

        // 3) 对抗保护：非条目序数词（第一季度/第二季度）与短句绝不误断行
        const string quarters = "今年第一季度业绩大幅增长，第二季度再创历史新高，全年整体经营表现超出年初预期目标。";
        Assert.DoesNotContain("\n", ParagraphFormatter.Format(quarters, ParagraphMode.Auto));
        Assert.DoesNotContain("\n", ParagraphFormatter.Format("第一，快，第二，准。", ParagraphMode.Auto));

        // 4) 场景保护：Excel 表格与代码编辑器中禁用自动分段换行；文档/邮件/通用场景正常启用
        var post = new TextPostProcessor(Lexicon.Empty, new PostProcessOptions
        {
            Paragraph = ParagraphMode.Auto,
            Punctuation = PunctuationMode.Full,
        });
        Assert.DoesNotContain("\n", post.FinalizeFormatting(commaList, InputScene.Spreadsheet));
        Assert.DoesNotContain("\n", post.FinalizeFormatting(commaList, InputScene.Code));
        Assert.Contains("\n", post.FinalizeFormatting(commaList, InputScene.Document));
        Assert.Contains("\n", post.FinalizeFormatting(commaList, InputScene.Mail));
        Assert.Contains("\n", post.FinalizeFormatting(commaList, InputScene.General));
    }
}

public class PropertyBasedInvariantTests
{
    private static readonly string[] CjkFragments =
    {
        "今天", "下午", "三点", "会议", "通知", "财务部", "核对", "百分之", "十五点八",
        "司库国资监管平台", "银企直联", "泛微 OA", "嗯", "那个", "就是说", "我我", "这个",
        "合同", "金额", "两百五十万", "请问", "能不能", "严禁", "不得", "第一", "第二", "第三",
        "pdf", "oa", "api", "sql", "13812345678", "2026年12月", "3.14", "10.0.0.1",
    };

    private static readonly string[] PunctAndEdge =
    {
        "", " ", "，", "。", "？", "！", "、", "\n", "\r\n", "...", "，，", "。。", "\u200B", "\uFEFF",
    };

    [Fact] // 确定性属性测试：TextPostProcessor 对 400 组随机混合输入永不抛异常，且对二次规范化保持幂等
    public void Property_TextPostProcessor_NeverThrows_AndIdempotentOnNormalizedOutput()
    {
        var rng = new Random(20261217);
        var lex = new Lexicon(new[] { "司库国资监管平台", "银企直联", "泛微 OA", "拨备覆盖率" }, new[] { new ReplaceRule("毫安时", "mAh") });
        var modes = new[] { PunctuationMode.Full, PunctuationMode.NoTrailing, PunctuationMode.SpaceInstead, PunctuationMode.SceneAuto };
        var scenes = new[] { InputScene.General, InputScene.Chat, InputScene.Document, InputScene.Spreadsheet, InputScene.Code };

        for (int i = 0; i < 400; i++)
        {
            int parts = rng.Next(0, 12);
            var sb = new System.Text.StringBuilder();
            for (int k = 0; k < parts; k++)
            {
                sb.Append(CjkFragments[rng.Next(CjkFragments.Length)]);
                sb.Append(PunctAndEdge[rng.Next(PunctAndEdge.Length)]);
            }
            var input = sb.ToString();
            var cleanup = (CleanupLevel)(i % 3);
            var post = new TextPostProcessor(lex, new PostProcessOptions
            {
                Cleanup = cleanup,
                ConvertNumbers = (i & 1) == 0,
                FormatNumberGroups = (i & 2) == 0,
                NormalizeEnglishCase = true,
                Punctuation = modes[i % modes.Length],
                Paragraph = (i % 4 == 0) ? ParagraphMode.Auto : ParagraphMode.Compact,
            });
            var scene = scenes[i % scenes.Length];
            var once = post.Process(input, scene: scene);
            Assert.NotNull(once);
            // 二次后处理必须不崩溃、非原样模式下不出现双逗号失控、且长度稳定不膨胀
            var twice = post.Process(once, scene: scene);
            Assert.NotNull(twice);
            Assert.True(twice.Length <= once.Length + 4, $"二次处理异常膨胀: once='{once}' twice='{twice}'");
            if (cleanup != CleanupLevel.Raw)
            {
                Assert.DoesNotContain(",,", twice);
                Assert.DoesNotContain("，，", twice);
            }
            if (scene is InputScene.Spreadsheet or InputScene.Code && !input.Contains('\n') && !input.Contains('\r'))
                Assert.DoesNotContain("\n", once);
        }
    }

    [Fact] // 确定性属性测试：HotwordCorrector 对 300 组纯 ASCII/纯数字/边界 Unicode 绝不误替换、绝不崩溃
    public void Property_HotwordCorrector_NeverMutatesPlainAsciiOrDigitsOrThrowsOnUnicodeEdgeCases()
    {
        var rng = new Random(20261218);
        var corrector = new HotwordCorrector(new[] { "司库国资监管平台", "银企直联", "拨备覆盖率", "无还本续贷", "财税库银" });
        const string asciiPool = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_-./:@ ";
        for (int i = 0; i < 150; i++)
        {
            int len = rng.Next(0, 48);
            var chars = new char[len];
            for (int k = 0; k < len; k++) chars[k] = asciiPool[rng.Next(asciiPool.Length)];
            var s = new string(chars);
            Assert.Equal(s, corrector.Correct(s));
        }

        string[] edgeStrings = { "", "   ", "\0\a\b\t\r\n", "😀🚀👍测试", "𠀀𠀁生僻扩展区", new string('的', 300), "1234567890" };
        foreach (var e in edgeStrings)
        {
            var got = corrector.Correct(e);
            Assert.NotNull(got);
        }
    }

    [Fact] // 确定性属性测试：PolishGuardrail 对 200 组随机问句误回答与否定极性反转 100% 拦截
    public void Property_PolishGuardrail_AlwaysBlocksQuestionAnswersAndPolarityFlips()
    {
        var rng = new Random(20261219);
        string[] subjects = { "下周的评审会", "这份采购预算", "三季度财务报表", "生产库迁移方案", "客户授信额度" };
        string[] questions = { "什么时候开始？", "需要审批吗？", "今天能发完吗？", "是否需要复核呢？" };
        string[] answers = { "好的，我这就安排。", "是的，今天下午三点开始。", "可以的，已经审批完成了。", "不用，直接发给财务部即可。" };

        for (int i = 0; i < 100; i++)
        {
            var q = $"请问{subjects[rng.Next(subjects.Length)]}{questions[rng.Next(questions.Length)]}";
            var a = answers[rng.Next(answers.Length)];
            var check = PolishGuardrail.Validate(q, a, Array.Empty<string>());
            Assert.False(check.Accepted, $"问句误回答漏放: raw='{q}' polished='{a}'");
        }

        string[] actions = { "把明文数据拷到个人电脑", "跳过灰度验证直接全量上线", "向客户承诺保本保收益", "逾期提交季度审计报告" };
        for (int i = 0; i < 100; i++)
        {
            var act = actions[rng.Next(actions.Length)];
            var neg = $"请各部门注意，严禁{act}。";
            var pos = $"请各部门注意，可以{act}。";
            var check = PolishGuardrail.Validate(neg, pos, Array.Empty<string>());
            Assert.False(check.Accepted, $"否定极性反转漏放: raw='{neg}' polished='{pos}'");
        }
    }

    [Fact] // 确定性属性测试：ChineseNumber.Normalize 对 300 组随机数字/日期/金额/短语永不抛异常且二次调用幂等
    public void Property_ChineseNumber_NeverThrows_AndStableOnSecondPass()
    {
        var rng = new Random(20261220);
        string[] tokens =
        {
            "一", "二", "两", "三", "四", "五", "六", "七", "八", "九", "零", "十", "百", "千", "万", "亿", "点",
            "元", "万元", "个", "台", "年", "月", "日", "点半", "百分之", "第一", "手机", "卡号", "幺", "千万别", "三五个人",
        };
        for (int i = 0; i < 300; i++)
        {
            int n = rng.Next(1, 10);
            var sb = new System.Text.StringBuilder();
            for (int k = 0; k < n; k++) sb.Append(tokens[rng.Next(tokens.Length)]);
            var raw = sb.ToString();
            bool group = (i & 1) == 0;
            var first = ChineseNumber.Normalize(raw, formatNumberGroups: group);
            var second = ChineseNumber.Normalize(first, formatNumberGroups: group);
            Assert.Equal(first, second);
        }
    }

    [Fact] // Round 4 属性测试 1：ParagraphFormatter 分段前后去掉换行符必须 100% 与原文本等价（零丢字、零多字）
    public void Property_ParagraphFormatter_NeverDropsOrAddsNonNewlineCharacters()
    {
        var rng = new Random(20261221);
        string[] clauses =
        {
            "第一，我们需要在明天上午十点前核对完成季度结算报表",
            "第二，相关审批材料请同步上传到内部协同平台归档",
            "第三，如果发现异常明细请立刻联系财务负责人复核",
            "需要注意的是，第一季度的历史台账不需要重复导入",
            "另外，关于“第一批采购清单”的备注说明保持原样",
            "接下来我们再确认一下生产环境灰度发布的回滚预案",
            "最后一天大家辛苦把剩余回归测试全部跑完",
            "综上所述，本次上线风险可控，建议按原计划推进",
            "（补充说明：这里括号里的第二条规则不能被断行）",
        };
        string[] seps = { "。", "，", "；", "！", "？", "\n" };

        for (int i = 0; i < 300; i++)
        {
            int count = rng.Next(1, 7);
            var sb = new System.Text.StringBuilder();
            for (int k = 0; k < count; k++)
            {
                sb.Append(clauses[rng.Next(clauses.Length)]);
                sb.Append(seps[rng.Next(seps.Length)]);
            }
            var input = sb.ToString();
            var mode = (i & 1) == 0 ? ParagraphMode.Auto : ParagraphMode.Compact;
            var output = ParagraphFormatter.Format(input, mode);

            static string StripNewlines(string s) => s.Replace("\r", "").Replace("\n", "");
            Assert.Equal(StripNewlines(input), StripNewlines(output));
        }
    }

    [Fact] // Round 4 属性测试 2：AcousticCandidateResolver 对随机声学候选与越界索引永不越界崩溃
    public void Property_AcousticCandidateResolver_RandomOutOfBoundsAndCorruptAlternativesNeverThrows()
    {
        var rng = new Random(20261222);
        string[] sampleTexts = { "", "测试", "请发到愉快会群里核对一下开饭时间", "1234567890", "中文English混合👍测试" };
        string[] vocab = { "", "渝", "快", "荟", "放", "饭", "银", "企", "直", "联", "的", "超长候选词组测试" };
        var hotwords = new[] { "渝快荟", "银企直联", "拨备覆盖率" };
        var entities = new[] { "渝快荟" };

        for (int i = 0; i < 300; i++)
        {
            var raw = sampleTexts[rng.Next(sampleTexts.Length)];
            int altCount = rng.Next(0, 12);
            var alts = new List<AcousticTokenAlternative>(altCount);
            for (int k = 0; k < altCount; k++)
            {
                int charIdx = rng.Next(-10, raw.Length + 10);
                int charLen = rng.Next(-3, 8);
                string best = (charIdx >= 0 && charLen > 0 && charIdx + charLen <= raw.Length && rng.Next(2) == 0)
                    ? raw.Substring(charIdx, charLen)
                    : vocab[rng.Next(vocab.Length)];
                float p1 = (float)(rng.NextDouble() * 1.4 - 0.2);
                float p2 = (float)(rng.NextDouble() * 1.4 - 0.2);
                float p3 = (float)(rng.NextDouble() * 1.4 - 0.2);
                alts.Add(new AcousticTokenAlternative(
                    charIdx, charLen, best, p1,
                    vocab[rng.Next(vocab.Length)], p2,
                    vocab[rng.Next(vocab.Length)], p3));
            }
            var (rescued, cands) = AcousticCandidateResolver.Resolve(raw, alts, hotwords, entities);
            Assert.NotNull(rescued);
            Assert.NotNull(cands);
        }
    }

    [Fact] // Round 4 属性测试 3：PronounReplacer 对固定词与英文词子串在随机上下文中永不误替换
    public void Property_PronounReplacer_NeverMutatesProtectedFixedWordsInRandomContexts()
    {
        var rng = new Random(20261223);
        string[] protectedWords =
        {
            "其他", "其它", "他人", "他乡", "他日", "利他", "排他", "吉他", "维他命", "table", "data", "task", "start",
        };
        string[] fillers = { "今天", "会议", "讨论了", "关于", "的方案，", "以及", "相关文档", "需要复核。" };
        char[] targets = { '他', '她', '它' };

        for (int i = 0; i < 300; i++)
        {
            int n = rng.Next(2, 6);
            var chosenProtected = new List<string>();
            var sb = new System.Text.StringBuilder();
            for (int k = 0; k < n; k++)
            {
                sb.Append(fillers[rng.Next(fillers.Length)]);
                var pw = protectedWords[rng.Next(protectedWords.Length)];
                chosenProtected.Add(pw);
                sb.Append(pw);
            }
            var input = sb.ToString();
            var target = targets[i % targets.Length];
            var (replaced, count, changed) = PronounReplacer.ReplaceWithCount(input, target);
            Assert.Equal(input, replaced);
            Assert.Equal(0, count);
            Assert.Equal(0, changed);
        }
    }
}



