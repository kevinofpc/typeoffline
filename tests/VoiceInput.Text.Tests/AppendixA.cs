namespace VoiceInput.Text.Tests;

/// <summary>PRD 附录 A：测试热词、热词句与干扰句。</summary>
public static class AppendixA
{
    public static readonly string[] Hotwords =
    {
        "覃海鸥", "仝欣怡", "晏子琪", "郗振东", "尉迟峰", "欧阳靖雯", "钟灏然", "祁婧", "缪建国", "甄瑜",
        "安环部", "人资部", "战投部", "皖北分公司", "工会办公室", "纪检监察室", "审计法务部", "资产财务部", "信息化管理中心", "采购供应链中心",
        "泛微 OA", "致远 OA", "蓝凌 KMS", "金蝶云星空", "用友 NC", "浪潮 GS", "天枢项目", "青鸾工程", "数智化", "两金压降",
    };

    /// <summary>附录 A “可能被认成”列（热词 → 误识写法）。</summary>
    public static readonly (string Hotword, string[] Wrong)[] Confusions =
    {
        ("覃海鸥", new[] { "秦海鸥" }), ("仝欣怡", new[] { "童欣怡", "佟欣怡" }), ("晏子琪", new[] { "燕子琪", "严子琪" }),
        ("郗振东", new[] { "西振东", "希振东" }), ("尉迟峰", new[] { "于迟峰", "玉池峰" }), ("欧阳靖雯", new[] { "欧阳静文" }),
        ("钟灏然", new[] { "钟浩然" }), ("祁婧", new[] { "齐静" }), ("缪建国", new[] { "苗建国" }), ("甄瑜", new[] { "珍玉", "甄宇" }),
        ("安环部", new[] { "安还部", "按环部" }), ("人资部", new[] { "人字部", "认知部" }), ("战投部", new[] { "站头部", "战斗部" }),
        ("皖北分公司", new[] { "晚北分公司" }), ("工会办公室", new[] { "公会办公室" }),
        ("泛微 OA", new[] { "范围 OA" }), ("致远 OA", new[] { "志远 OA" }), ("蓝凌 KMS", new[] { "蓝领 KMS" }),
        ("金蝶云星空", new[] { "金碟云星空" }), ("用友 NC", new[] { "拥有 NC" }), ("天枢项目", new[] { "天书项目" }),
        ("青鸾工程", new[] { "青峦工程", "青栾工程" }), ("数智化", new[] { "数字化" }), ("两金压降", new[] { "两斤压降" }),
    };

    /// <summary>
    /// 拼音模糊替换在规则上无法纠正的写法（写入 TEST_REPORT 的已知限制）：
    /// “战斗部”与“战投部”拼音不同（dou/tou）；“数字化”是常用词且拼音与“数智化”不同（zi/zhi），
    /// 而干扰句 5 要求“数字化”不被替换（PRD FR-23 的常用词规则）。这两处依靠模型热词（Qwen3-ASR hotwords）。
    /// </summary>
    public static readonly HashSet<string> KnownUnfixable = new() { "战斗部", "数字化" };

    public static readonly string[] HotwordSentences =
    {
        "请覃海鸥同志牵头，会同资产财务部做好两金压降工作。",
        "仝欣怡已经在泛微 OA 里提交了出差申请，麻烦审批一下。",
        "晏子琪，下午三点到纪检监察室开会。",
        "郗振东负责的天枢项目本周进入联调阶段。",
        "尉迟峰把安环部的检查报告上传到蓝凌 KMS 了。",
        "欧阳靖雯明天去皖北分公司调研数智化转型情况。",
        "钟灏然那边的报销单在用友 NC 里卡住了，你帮忙看看。",
        "祁婧，人资部要的花名册今天能发吗？",
        "缪建国同志任战投部副总经理，试用期一年。",
        "甄瑜把青鸾工程的预算表发到工会办公室。",
        "同意，请审计法务部出具意见后报分管领导审批。",
        "信息化管理中心负责金蝶云星空的版本升级。",
        "采购供应链中心本月完成了浪潮 GS 的上线。",
        "合同已在致远 OA 发起会签，请各部门三日内完成。",
    };

    public static readonly string[] Distractors =
    {
        "这次检查的范围包括所有分公司。",
        "我们要拥有自己的核心技术。",
        "蓝领工人的技能培训下周开始。",
        "这份说明写得像天书一样。",
        "数字化和智能化要一起推进。",
        "食堂的苹果两斤一袋，先到先得。",
    };

    /// <summary>
    /// 把热词句中的每个热词换成第一个“可能被认成”的写法，构造模拟识别错误。
    /// 返回 (模拟识别文本, 参考文本)。
    /// </summary>
    public static IEnumerable<(string Wrong, string Reference, string[] Hotwords)> MisrecognizedSentences(bool skipKnownUnfixable)
    {
        foreach (var s in HotwordSentences)
        {
            var wrong = s;
            var used = new List<string>();
            foreach (var (hw, wrongs) in Confusions)
            {
                if (!wrong.Contains(hw)) continue;
                var w = wrongs.FirstOrDefault(x => !(skipKnownUnfixable && KnownUnfixable.Contains(x)));
                if (w == null) continue;
                wrong = wrong.Replace(hw, w);
                used.Add(hw);
            }
            yield return (wrong, s, used.ToArray());
        }
    }
}
