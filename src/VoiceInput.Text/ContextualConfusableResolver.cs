using System.Text;
using System.Text.RegularExpressions;

namespace VoiceInput.Text;

/// <summary>
/// v2.0.0 语境驱动的高频同音/多音易混词消歧器（纯函数，&lt; 0.2ms，零外部依赖）：
/// 结合跨句会话记忆/光标前文（<paramref name="context"/>）与当前句语境，精准消歧中文高频同音异义词
/// （公式/公事、登录/登陆、权利/权力、截止/截至、反映/反应、必须/必需、启用/起用、度过/渡过、授信/受限、司库/私募、账/帐）。
/// <para>
/// 核心红线：所有规则均采用「强正线索 + 显式反线索保护」双门控，宁可保守保留原词也绝不误伤正确词（如“台风登陆”“私募基金”“蚊帐”“公民权利”“公事公办”）。
/// 同时弥补轻量化 1.5B SFT 模型在 2–4 字极短句下易复述 &lt;ctx&gt; 及对部分通用易混词欠拟合的短板。
/// </para>
/// </summary>
public static class ContextualConfusableResolver
{
    private sealed record ConfusableRule(
        string From,
        string To,
        string[] PositiveCues,
        string[] AntiCues,
        bool RequireContextOnly = false);

    private static readonly ConfusableRule[] DomainRules =
    {
        // 1. 公式 / 公事
        new("公事", "公式",
            PositiveCues: new[]
            {
                "计算", "报表", "利息", "利率", "利差", "excel", "表格", "单元格", "算法", "推导", "验算",
                "函数", "系数", "参数", "数学", "物理", "化学", "定理", "代入", "套用", "核算", "加权",
                "折算", "收益率", "年化", "净值", "分母", "分子", "平均值", "求和", "统计", "公式",
            },
            AntiCues: new[] { "公事公办", "公私", "私事", "因公", "办公事", "处理公事", "谈公事", "聊公事" }),

        // 2. 登录 / 登陆
        new("登陆", "登录",
            PositiveCues: new[]
            {
                "系统", "平台", "账号", "账户", "密码", "后台", "客户端", "网页", "网站", "app", "oa",
                "司库", "邮箱", "微信", "钉钉", "企微", "服务器", "重启", "注册", "退出", "验证码",
                "扫码", "软件", "界面", "链接", "权限", "升级", "浏览器", "手机", "电脑", "账号密码",
                "单点", "门户", "网银", "登录",
            },
            AntiCues: new[] { "台风", "风暴", "飓风", "月球", "火星", "诺曼底", "海滩", "抢滩", "海岸", "岛屿", "上岸", "陆地", "沿海", "登陆舰", "登陆艇" }),

        // 3. 权利 / 权力（双向保护，局部语境优先）
        new("权力", "权利",
            PositiveCues: new[]
            {
                "合法", "权益", "维权", "消费者", "公民", "享有", "义务", "保障", "保护", "主张",
                "诉讼", "知情", "隐私", "著作", "专利", "人权", "继承", "股东", "申诉", "撤销权",
                "消费者权益", "基本权利",
            },
            AntiCues: new[]
            {
                "公权力", "行政权力", "国家权力", "权力机关", "权力清单", "权力寻租", "权力集中",
                "权力下放", "权力制约", "审批权力", "管理权力", "决策权力", "执法权力", "权力运行",
                "行使管理", "行使审批", "行使行政", "行使执法", "制度的笼子",
            }),

        new("权利", "权力",
            PositiveCues: new[]
            {
                "公权", "行政权", "审批权限", "管理权", "监管权", "决策权", "任免权", "执法权",
                "机关", "集中", "下放", "制约", "寻租", "职责边界", "清单", "笼子", "滥用",
                "行使管理", "行使审批", "行使行政", "行使执法", "授权范围", "权力运行",
            },
            AntiCues: new[]
            {
                "合法", "权益", "维权", "消费者", "公民", "义务", "保障", "保护", "知情",
                "隐私", "著作", "专利", "人权", "继承", "股东", "申诉", "享有",
            }),

        // 4. 反映 / 反应
        new("反应", "反映",
            PositiveCues: new[]
            {
                "问题", "情况", "意见", "诉求", "投诉", "向上级", "向领导", "向总部", "向部门",
                "客观", "如实", "据实", "真实", "客户反应", "群众反应", "员工反应", "报表反应",
                "数据反应", "台账反应", "突出问题",
            },
            AntiCues: new[]
            {
                "化学", "物理", "过敏", "不良反应", "强烈", "剧烈", "迅速", "迟钝", "太慢", "很快",
                "连锁", "链式", "应激", "生理", "心理", "反应过来", "没反应", "反应不过来", "反应堆",
            }),

        // 5. 启用 / 起用
        new("起用", "启用",
            PositiveCues: new[]
            {
                "系统", "平台", "版本", "账号", "账户", "印章", "公章", "接口", "服务", "功能",
                "预案", "模板", "设备", "机房", "域名", "证书", "流程", "规则", "模块", "开关",
            },
            AntiCues: new[] { "干部", "人才", "新人", "年轻", "老将", "重用", "提拔", "任命", "贤才" }),

        // 6. 度过 / 渡过
        new("渡过", "度过",
            PositiveCues: new[] { "假期", "周末", "春节", "新年", "国庆", "夜晚", "时光", "岁月", "童年", "青春", "一年", "夏天", "冬天" },
            AntiCues: new[] { "难关", "危机", "险滩", "江", "河", "海", "湖", "彼岸", "渡口" }),

        // 7. 授信 / 受限
        new("受限", "授信",
            PositiveCues: new[]
            {
                "额度", "审批", "银行", "商行", "贷款", "支行", "风控", "评级", "用信",
                "综合受限", "敞口", "放款", "尽调", "贷审", "客户经理", "授信",
            },
            AntiCues: new[]
            {
                "条件受限", "空间受限", "带宽受限", "权限受限", "网络受限", "流量受限",
                "场地受限", "人数受限", "时间受限", "出行受限", "访问受限", "行动受限", "功能受限",
            }),

        // 8. 司库 / 私募（强语境门控：绝不误伤私募基金/股权投资）
        new("私募", "司库",
            PositiveCues: new[]
            {
                "司库", "国资委", "国资监管", "资金池", "账户直联", "财资", "两金压降",
                "现金管理", "资金归集", "资金台账", "银企直联", "资金集中",
            },
            AntiCues: new[]
            {
                "基金", "股权", "投资", "募资", "备案", "高净值", "合格投资者", "证券",
                "定增", "阳光私募", "公募", "lp", "gp", "创投", "vc", "pe",
            }),

        // 9. 回款 / 汇款
        new("汇款", "回款",
            PositiveCues: new[] { "应收", "账款", "催收", "销售", "回笼", "逾期", "尾款", "进度", "回款率", "回款周期" },
            AntiCues: new[] { "跨境", "转账", "电汇", "收款人", "汇款单", "银行卡", "汇给", "打款", "国际汇款" }),

        // 10. 开放 / 开饭（实测 SenseVoice 高频合法词误识，如“开放时间”→“开饭时间”）
        new("开饭", "开放",
            PositiveCues: new[]
            {
                "时间", "平台", "接口", "api", "对外", "权限", "申请", "注册", "预约", "参观",
                "博物馆", "景区", "展馆", "公园", "图书馆", "窗口", "营业", "服务", "系统", "开源", "生态", "开放",
            },
            AntiCues: new[] { "食堂", "吃饭", "午饭", "晚饭", "早饭", "做饭", "厨房", "饿了", "餐厅", "饭点", "开饭了", "准备开饭", "几点吃" }),

        // 11. 流式 / 牛市（语音/软件领域高频同音合法词误识，严格保护股市金融语境）
        new("牛市", "流式",
            PositiveCues: new[]
            {
                "输入", "输出", "上屏", "识别", "语音", "音频", "处理", "传输", "计算", "推理",
                "解码", "降噪", "响应", "延迟", "卡顿", "模型", "字幕", "双轨", "流式",
            },
            AntiCues: new[] { "股市", "股票", "大盘", "熊市", "行情", "a股", "美股", "港股", "券商", "涨停", "指数", "抄底", "牛熊", "慢牛", "疯牛", "基金" }),

        // 12. 极致 / 机制（严格保护风控/考核/治理机制）
        new("机制", "极致",
            PositiveCues: new[] { "做到机制", "机制体验", "性能机制", "追求机制", "优化到机制", "打磨到机制", "极致" },
            AntiCues: new[] { "考核", "风控", "激励", "长效", "治理", "体制", "运行", "保障", "工作机制", "管理机制", "沟通机制", "协同机制", "反馈机制", "审批机制", "应急机制", "淘汰机制" }),
    };

    // 无歧义高频“做/作”错别字复合词表
    private static readonly (string From, string To)[] CommonZuoCompounds =
    {
        ("工做", "工作"), ("合做", "合作"), ("操做", "操作"), ("制做", "制作"), ("写做", "写作"),
    };

    // 精确财务/账户复合词「帐→账」规范表（100% 保护蚊帐/帐篷/营帐/军帐/帷帐）
    private static readonly (string From, string To)[] AccountZhangCompounds =
    {
        ("台帐", "台账"), ("对帐", "对账"), ("记帐", "记账"), ("结帐", "结账"), ("报帐", "报账"),
        ("坏帐", "坏账"), ("呆帐", "呆账"), ("欠帐", "欠账"), ("转帐", "转账"), ("算帐", "算账"),
        ("入帐", "入账"), ("出帐", "出账"), ("挂帐", "挂账"), ("销帐", "销账"), ("查帐", "查账"),
        ("清帐", "清账"), ("平帐", "平账"), ("做帐", "做账"), ("建帐", "建账"), ("总帐", "总账"),
        ("明细帐", "明细账"), ("流水帐", "流水账"), ("现金帐", "现金账"), ("银行帐", "银行账"),
        ("帐号", "账号"), ("帐户", "账户"), ("帐单", "账单"), ("帐本", "账本"), ("帐目", "账目"),
        ("帐套", "账套"), ("帐期", "账期"), ("帐龄", "账龄"), ("帐面", "账面"), ("帐务", "账务"), ("帐款", "账款"),
    };

    // 标准现代汉语「截至/截止」语法规则：
    // 1) 截至后不可空悬或直接修饰“日期/时间/期限/日/前/为止/了”（例：“本周五截至”“截至时间”→“截止”）
    private static readonly Regex JiezhiPredicateRegex = new(
        @"截至(?=$|[。，、！？；：.,!?;:\s]|日期|时间|期限|日|前|为止|了|点|时)",
        RegexOptions.Compiled);

    // 2) 截止不直接充当介词接时间点（注意“截止到/截止至/截止于”合乎规范，不在替换之列）
    private static readonly Regex JiezhiPrepositionRegex = new(
        @"截止(?=(?:目前|现在|当前|今天|今日|昨日|昨天|本月底|月底|年底|年末|本季度|季度末|上半年|下半年|去年|今年|本周|上周|上月底|前天|[0-9一二两三四五六七八九十]+[年月日号]))",
        RegexOptions.Compiled);

    // 3) 必须/必需 语法搭配
    private static readonly Regex BixuNounRegex = new(
        @"必须(?=品|物资|设备|材料|要素|元素|氨基酸)",
        RegexOptions.Compiled);

    private static readonly Regex BixuVerbRegex = new(
        @"必需(?=要|得|先|尽快|严格|按时|立即|马上|完成|提交|核对|遵守|落实|执行|做到|确保|保证|坚持|经过|通过|把|将|对|向|给|让)",
        RegexOptions.Compiled);

    // 4) 度过难关/危机 → 渡过
    private static readonly Regex DuguoHardshipRegex = new(
        @"度过(?=难关|危机|险滩|大江|黄河|长江|海峡)",
        RegexOptions.Compiled);

    // 5) 公式公办 → 公事公办
    private static readonly Regex GongshiGongbanRegex = new(@"公式公办", RegexOptions.Compiled);

    // 6) 以至 + 负面结果 → 以致（允许中间隔 0–6 个汉字主语，如“以至系统崩溃/项目延误”，不改动“以至于”）
    private static readonly Regex YizhiNegativeRegex = new(
        @"以至(?!于)(?=[\u4e00-\u9fa5]{0,6}(?:失败|亏损|延误|出错|崩溃|无法|受损|违约|超期|中断|停滞|流失))",
        RegexOptions.Compiled);

    /// <summary>结合当前句与跨句/光标上下文执行高频易混词语义消歧，并输出是否发生修正。</summary>
    public static string Resolve(string? text, string? context, out bool changed)
    {
        changed = false;
        if (string.IsNullOrWhiteSpace(text)) return text ?? "";

        string s = text;

        // 1. 语法确定性高频纠偏（不依赖外部领域词，现代汉语规范唯一）
        s = JiezhiPredicateRegex.Replace(s, "截止");
        s = JiezhiPrepositionRegex.Replace(s, "截至");
        s = BixuNounRegex.Replace(s, "必需");
        s = BixuVerbRegex.Replace(s, "必须");
        s = DuguoHardshipRegex.Replace(s, "渡过");
        s = GongshiGongbanRegex.Replace(s, "公事公办");
        s = YizhiNegativeRegex.Replace(s, "以致");

        // 2. 财务/账户复合词「帐→账」与无歧义「做→作」错词
        if (s.IndexOf('帐') >= 0)
        {
            foreach (var (from, to) in AccountZhangCompounds)
            {
                if (s.Contains(from, StringComparison.Ordinal))
                    s = s.Replace(from, to, StringComparison.Ordinal);
            }
        }
        if (s.IndexOf('做') >= 0)
        {
            foreach (var (from, to) in CommonZuoCompounds)
            {
                if (s.Contains(from, StringComparison.Ordinal))
                    s = s.Replace(from, to, StringComparison.Ordinal);
            }
        }

        // 3. 语境驱动的同音异义词消歧（当前句 + 跨句会话记忆/光标前文联合判定）
        string combined = string.IsNullOrWhiteSpace(context) ? s : context + "\n" + s;
        foreach (var rule in DomainRules)
        {
            if (!s.Contains(rule.From, StringComparison.Ordinal)) continue;

            // 先检查当前句是否有明确反线索（当前句反线索具有一票否决权）
            if (ContainsAny(s, rule.AntiCues)) continue;

            // 再检查整体（上下文 + 当前句）反线索（若当前句未提供强正线索则保守不改）
            bool localPos = ContainsAny(s, rule.PositiveCues);
            if (!localPos && ContainsAny(combined, rule.AntiCues)) continue;

            bool hasPos = localPos || (!rule.RequireContextOnly ? ContainsAny(combined, rule.PositiveCues) : ContainsAny(context ?? "", rule.PositiveCues));
            if (hasPos)
                s = s.Replace(rule.From, rule.To, StringComparison.Ordinal);
        }

        changed = !string.Equals(s, text, StringComparison.Ordinal);
        return s;
    }

    public static string Resolve(string? text, string? context = null) => Resolve(text, context, out _);

    private static bool ContainsAny(string haystack, string[] needles)
    {
        if (string.IsNullOrEmpty(haystack)) return false;
        foreach (var n in needles)
        {
            if (haystack.Contains(n, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
