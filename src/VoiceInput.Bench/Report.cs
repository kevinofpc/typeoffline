using System.Globalization;
using System.Text;

namespace VoiceInput.Bench;

/// <summary>报告：逐句明细 CSV 和 HTML 汇总（按模型、类别、线程数分组），开头写明本机配置。报告里的每个数字都能从 CSV 算出来。</summary>
public static class Report
{
    private static string Enc(string? s) => (s ?? "").Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");

    private static string F(double v, string fmt = "F3") => v.ToString(fmt, CultureInfo.InvariantCulture);

    private static string Csv(string s) => "\"" + (s ?? "").Replace("\"", "\"\"") + "\"";

    public static void Write(string dir, List<Row> rows, List<ConfigSummary> summaries)
    {
        var csv = new StringBuilder("model,threads,hotwords,category,id,synthetic,audio_sec,proc_sec,rtf,ref_len,err_raw,err_final,hotword_total,hotword_correct,replacements,false_replacements,reference,raw,final\n");
        foreach (var r in rows)
            csv.Append(string.Join(",", r.Model, r.Threads, r.Hotwords ? "on" : "off", r.Category, r.Id, r.Synthetic ? 1 : 0, F(r.AudioSec), F(r.ProcSec), F(r.Rtf),
                r.RefLen, r.ErrRaw, r.ErrFinal, r.HotwordTotal, r.HotwordCorrect, r.Replacements, r.FalseReplacements, Csv(r.Reference), Csv(r.Raw), Csv(r.Final))).Append('\n');
        File.WriteAllText(Path.Combine(dir, "details.csv"), csv.ToString(), new UTF8Encoding(true));

        var sum = new StringBuilder("model,threads,load_sec,peak_private_mb,latency10_median_sec,latency10_p90_sec,error\n");
        foreach (var s in summaries)
            sum.Append(string.Join(",", s.Model, s.Threads, F(s.LoadSec), F(s.PeakMemMb, "F0"), F(Pct(s.Latency10s, 50)), F(Pct(s.Latency10s, 90)), Csv(s.Error ?? ""))).Append('\n');
        File.WriteAllText(Path.Combine(dir, "summary.csv"), sum.ToString(), new UTF8Encoding(true));

        File.WriteAllText(Path.Combine(dir, "report.html"), Html(rows, summaries), new UTF8Encoding(false));
    }

    public static double Pct(List<double> v, double p)
    {
        if (v.Count == 0) return double.NaN;
        var s = v.OrderBy(x => x).ToList();
        double rank = p / 100.0 * (s.Count - 1);
        int lo = (int)Math.Floor(rank), hi = (int)Math.Ceiling(rank);
        return s[lo] + (s[hi] - s[lo]) * (rank - lo);
    }

    private static readonly Dictionary<string, string> CatNames = new()
    {
        ["gongwen"] = "公文", ["oa"] = "OA 审批", ["chat"] = "企业微信聊天", ["wps"] = "WPS 长段口述", ["numbers"] = "数字日期金额",
        ["mixed"] = "中英混合", ["hotword"] = "热词句", ["distractor"] = "干扰句",
    };

    private static string Html(List<Row> rows, List<ConfigSummary> summaries)
    {
        var h = new StringBuilder();
        bool anySynthetic = rows.Any(r => r.Synthetic);
        bool allSynthetic = rows.Count > 0 && rows.All(r => r.Synthetic);
        h.Append("<!DOCTYPE html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\"><title>基准测试报告</title><style>");
        h.Append("body{font-family:'Microsoft YaHei UI',system-ui,sans-serif;margin:24px;color:#1f2937;max-width:1200px}table{border-collapse:collapse;margin:8px 0 20px;font-size:13px}");
        h.Append("th,td{border:1px solid #d1d5db;padding:4px 8px;text-align:right}th{background:#f3f4f6}td.l{text-align:left}.bad{color:#b91c1c;font-weight:600}.ok{color:#15803d;font-weight:600}");
        h.Append(".warn{background:#fef3c7;border:1px solid #f59e0b;padding:8px 12px;border-radius:6px}pre{background:#f9fafb;padding:8px;border:1px solid #e5e7eb}</style></head><body>");
        h.Append("<h1>基准测试报告</h1><h2>本机配置</h2><pre>").Append(Enc(Program.MachineInfo())).Append("\n测试时间: ").Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm")).Append("</pre>");
        if (anySynthetic)
            h.Append("<p class=\"warn\">注意：").Append(allSynthetic ? "全部" : "部分").Append("音频为 <b>合成音频（TTS）</b>，不是真人录音。合成音频的数据只用于跑通流程，选型结论必须基于真人录音（PRD M0 关卡）。</p>");
        h.Append("<p>字错率 = (替换+删除+插入)/参考字数，计算前统一全半角、去标点、数字归一化；英文按词计。“原始”为模型输出（已转简体），“最终”为热词替换与文本整理之后上屏的文字。所有数字都可以从 details.csv / summary.csv 重新算出。</p>");

        // ---- 配置汇总 ----
        h.Append("<h2>模型 × 线程数：加载、内存、10 秒音频耗时</h2><table><tr><th>模型</th><th>线程</th><th>加载(s)</th><th>Private Bytes 峰值(MB)</th><th>10 秒音频耗时中位数(s)</th><th>90 分位(s)</th><th>是否达标（≤1.5s、≤1536MB）</th></tr>");
        foreach (var s in summaries.OrderBy(s => s.Model).ThenBy(s => s.Threads))
        {
            if (s.Error != null) { h.Append($"<tr><td class=l>{s.Model}</td><td>{s.Threads}</td><td colspan=5 class=l>{Enc(s.Error)}</td></tr>"); continue; }
            double med = Pct(s.Latency10s, 50), p90 = Pct(s.Latency10s, 90);
            bool ok = med <= 1.5 && s.PeakMemMb <= 1536;
            h.Append($"<tr><td class=l>{s.Model}</td><td>{s.Threads}</td><td>{F(s.LoadSec, "F1")}</td><td>{F(s.PeakMemMb, "F0")}</td><td>{F(med, "F2")}</td><td>{F(p90, "F2")}</td><td class=\"{(ok ? "ok" : "bad")}\">{(ok ? "达标" : "未达标")}</td></tr>");
        }
        h.Append("</table><p>10 秒音频耗时：内置 10 秒测试音频走完整管线（VAD + 识别 + 热词 + 整理）的时间，连续 10 次。实际“松开到上屏”还要加上松开后多录的 0.1 秒和粘贴（约 0.05 秒）。</p>");

        // ---- 按模型 × 类别 × 线程 × 热词 ----
        h.Append("<h2>字错率与速度（按模型、类别、线程数、热词分组）</h2><table><tr><th>模型</th><th>线程</th><th>热词</th><th>类别</th><th>条数</th><th>音频合计(s)</th><th>字错率 原始</th><th>字错率 最终</th><th>平均实时率</th><th>处理耗时中位数(s)</th></tr>");
        foreach (var g in rows.GroupBy(r => (r.Model, r.Threads, r.Hotwords, r.Category)).OrderBy(g => g.Key.Model).ThenBy(g => g.Key.Threads).ThenByDescending(g => g.Key.Hotwords).ThenBy(g => Array.IndexOf(Corpus.Categories, g.Key.Category)))
        {
            int refLen = g.Sum(r => r.RefLen);
            double cerRaw = refLen == 0 ? 0 : (double)g.Sum(r => r.ErrRaw) / refLen;
            double cerFin = refLen == 0 ? 0 : (double)g.Sum(r => r.ErrFinal) / refLen;
            double limit = g.Key.Category is "chat" ? 0.08 : g.Key.Category is "gongwen" or "oa" ? 0.05 : double.NaN;
            string cls = double.IsNaN(limit) ? "" : cerFin <= limit ? "ok" : "bad";
            h.Append($"<tr><td class=l>{g.Key.Model}</td><td>{g.Key.Threads}</td><td>{(g.Key.Hotwords ? "开" : "关")}</td><td class=l>{CatNames.GetValueOrDefault(g.Key.Category, g.Key.Category)}</td><td>{g.Count()}</td><td>{F(g.Sum(r => r.AudioSec), "F0")}</td><td>{F(cerRaw * 100, "F2")}%</td><td class=\"{cls}\">{F(cerFin * 100, "F2")}%</td><td>{F(g.Average(r => r.Rtf), "F3")}</td><td>{F(Pct(g.Select(r => r.ProcSec).ToList(), 50), "F2")}</td></tr>");
        }
        h.Append("</table><p>门槛（PRD 第 1 节）：公文、OA 字错率 ≤ 5%，聊天口语 ≤ 8%（按“最终”文字判断）。</p>");

        // ---- 热词 ----
        h.Append("<h2>热词</h2><table><tr><th>模型</th><th>线程</th><th>热词</th><th>热词正确率（热词句）</th><th>干扰句误替换</th><th>普通语料误替换</th><th>结论（≥90%、0、≤2）</th></tr>");
        foreach (var g in rows.GroupBy(r => (r.Model, r.Threads, r.Hotwords)).OrderBy(g => g.Key.Model).ThenBy(g => g.Key.Threads).ThenByDescending(g => g.Key.Hotwords))
        {
            var hwRows = g.Where(r => r.Category == "hotword").ToList();
            int tot = hwRows.Sum(r => r.HotwordTotal), cor = hwRows.Sum(r => r.HotwordCorrect);
            int dis = g.Where(r => r.Category == "distractor").Sum(r => r.FalseReplacements);
            int ord = g.Where(r => r.Category is not ("hotword" or "distractor")).Sum(r => r.FalseReplacements);
            double acc = tot == 0 ? double.NaN : (double)cor / tot;
            bool ok = acc >= 0.9 && dis == 0 && ord <= 2;
            h.Append($"<tr><td class=l>{g.Key.Model}</td><td>{g.Key.Threads}</td><td>{(g.Key.Hotwords ? "开" : "关")}</td><td>{cor}/{tot} = {F(acc * 100, "F1")}%</td><td>{dis}</td><td>{ord}</td><td class=\"{(ok ? "ok" : "bad")}\">{(ok ? "达标" : "未达标")}</td></tr>");
        }
        h.Append("</table>");

        // ---- 错误明细（热词句、干扰句，以及字错率最高的句子） ----
        h.Append("<h2>明细摘录（每个模型取 4 线程或最大线程、热词开）</h2>");
        foreach (var mg in rows.Where(r => r.Hotwords).GroupBy(r => r.Model))
        {
            int t = mg.Select(r => r.Threads).Contains(4) ? 4 : mg.Max(r => r.Threads);
            var sel = mg.Where(r => r.Threads == t).ToList();
            h.Append($"<h3>{mg.Key}（{t} 线程）</h3><table><tr><th>类别</th><th>编号</th><th>字错率</th><th class=l>参考</th><th class=l>最终</th></tr>");
            var pick = sel.Where(r => r.Category is "hotword" or "distractor").Concat(sel.Where(r => r.Category is not ("hotword" or "distractor")).OrderByDescending(r => r.RefLen == 0 ? 0 : (double)r.ErrFinal / r.RefLen).Take(15));
            foreach (var r in pick)
                h.Append($"<tr><td class=l>{CatNames.GetValueOrDefault(r.Category, r.Category)}</td><td>{r.Id}</td><td>{F(r.RefLen == 0 ? 0 : 100.0 * r.ErrFinal / r.RefLen, "F1")}%</td><td class=l>{Enc(r.Reference)}</td><td class=l>{Enc(r.Final)}</td></tr>");
            h.Append("</table>");
        }
        h.Append("</body></html>");
        return h.ToString();
    }
}
