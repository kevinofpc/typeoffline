using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using VoiceInput.Core;
using VoiceInput.Text;

namespace VoiceInput.Bench;

/// <summary>
/// M0 轻度润色基准测试（PRD 第 8 节 M0 交付物 2）：
///   polish-bench --corpus DIR --models DIR [--out DIR] [--polish-model a,b] [--asr sensevoice-small,zipformer-ctc-zh,qwen3-asr-0.6b] [--threads 4] [--lookup on,off] [--timeout 4000]
/// 在独立子进程中评测每个润色模型 × Lookup 开关，并与各定稿 ASR 模型叠加测算总内存峰值，
/// 输出 polish_details.csv、polish_summary.csv、polish_memory.csv 与 polish_report.html。
/// </summary>
public static class PolishBench
{
    public const string Sample40Char =
        "就是说我这边觉得呢可能还是得先找一下那个资产财务部核对一下今年两金压降的数据吧";

    public const string Sample150Char =
        "嗯那个各位领导各位同事大家好今天这个会呢主要是说一下二〇二六年度预算编制的事情然后呢就是各部门一定要认真梳理明年的重点任务科学测算资金需求严格控制一般性支出那个预算草案请务必在十二月十日前报送给资产财务部由资产财务部汇总之后再提交总经理办公会审议另外关于泛微 OA 里面的审批流程大家也要抓紧推进";

    public sealed class PolishCase
    {
        [JsonPropertyName("id")] public string Id { get; set; } = "";
        [JsonPropertyName("type")] public string Type { get; set; } = "";
        [JsonPropertyName("raw")] public string Raw { get; set; } = "";
        [JsonPropertyName("expected")] public string Expected { get; set; } = "";
        [JsonPropertyName("must_contain")] public List<string> MustContain { get; set; } = new();
        [JsonPropertyName("must_not_contain")] public List<string> MustNotContain { get; set; } = new();
        [JsonPropertyName("hotwords")] public List<string> Hotwords { get; set; } = new();
        [JsonPropertyName("core_numbers")] public List<string> CoreNumbers { get; set; } = new();
    }

    public sealed class PolishRow
    {
        public string Model { get; set; } = "";
        public int Threads { get; set; }
        public bool Lookup { get; set; }
        public string Type { get; set; } = "";
        public string Id { get; set; } = "";
        public int RawChars { get; set; }
        public int InTokens { get; set; }
        public int OutTokens { get; set; }
        public int ForwardPasses { get; set; }
        public int DraftProposed { get; set; }
        public int DraftAccepted { get; set; }
        public double PrefillMs { get; set; }
        public double DecodeMs { get; set; }
        public double ElapsedMs { get; set; }
        public bool Fallback { get; set; }
        public string RejectReason { get; set; } = "";
        public int SelfFixEligible { get; set; }
        public int SelfFixOk { get; set; }
        public int QuestionAnswered { get; set; }
        public int HotwordTotal { get; set; }
        public int HotwordAltered { get; set; }
        public int NumberTotal { get; set; }
        public int NumberAltered { get; set; }
        public double CerExpected { get; set; }
        public string Raw { get; set; } = "";
        public string LlmRaw { get; set; } = "";
        public string Final { get; set; } = "";
        public string Expected { get; set; } = "";
    }

    public sealed class PolishRunSummary
    {
        public string Model { get; set; } = "";
        public int Threads { get; set; }
        public bool Lookup { get; set; }
        public double LoadSec { get; set; }
        public double PeakMemMb { get; set; }
        public int SystemPromptTokens { get; set; }
        public bool ThinkingDisabled { get; set; }
        public List<double> Latency40Sec { get; set; } = new();
        public List<double> Latency150Sec { get; set; } = new();
        public string? Error { get; set; }
    }

    public sealed class CombinedMemoryRow
    {
        public string AsrModel { get; set; } = "";
        public string PolishModel { get; set; } = "";
        public bool WithPreview { get; set; }
        public int Threads { get; set; }
        public double PeakMemMb { get; set; }
        public double Asr10sSec { get; set; }
        public double Polish40Sec { get; set; }
        public double Combined10sSec => Asr10sSec + Polish40Sec;
        public string? Error { get; set; }
    }

    public sealed class PolishPartResult
    {
        public PolishRunSummary Summary { get; set; } = new();
        public List<PolishRow> Rows { get; set; } = new();
    }

    public static int Run(Dictionary<string, string> o)
    {
        var corpus = Program.Req(o, "corpus");
        var modelsDir = Program.Req(o, "models");
        var outDir = o.GetValueOrDefault("out") ?? Path.Combine(Environment.CurrentDirectory, "polish-bench-" + DateTime.Now.ToString("yyyyMMdd-HHmm"));
        Directory.CreateDirectory(outDir);

        var installedPolish = PolishModelCatalog.Installed(modelsDir);
        var polishIds = o.TryGetValue("polish-model", out var pmArg)
            ? pmArg.Split(',', StringSplitOptions.RemoveEmptyEntries)
            : installedPolish.Select(m => m.Id).ToArray();
        if (polishIds.Length == 0)
            throw new InvalidOperationException($"模型目录 {Path.Combine(modelsDir, PolishModelInfo.SubDir)} 中没有找到任何 .gguf 轻度润色模型");

        int threads = int.Parse(o.GetValueOrDefault("threads") ?? Hardware.DefaultThreads.ToString());
        var lookupModes = (o.GetValueOrDefault("lookup") ?? "on,off").Split(',', StringSplitOptions.RemoveEmptyEntries);
        var timeoutMs = o.GetValueOrDefault("timeout") ?? "4000";
        var asrIds = (o.GetValueOrDefault("asr") ?? "sensevoice-small,zipformer-ctc-zh,qwen3-asr-0.6b")
            .Split(',', StringSplitOptions.RemoveEmptyEntries);
        bool skipMem = o.ContainsKey("skip-mem");

        var exe = Environment.ProcessPath!;
        bool isDll = Path.GetFileName(exe).StartsWith("dotnet", StringComparison.OrdinalIgnoreCase);
        var self = typeof(Program).Assembly.Location;

        var summaries = new List<PolishRunSummary>();
        var rows = new List<PolishRow>();
        var memRows = new List<CombinedMemoryRow>();

        foreach (var pid in polishIds)
        {
            var pm = PolishModelCatalog.Resolve(modelsDir, pid);
            if (pm == null || !pm.IsInstalled(modelsDir)) { Console.WriteLine($"跳过未安装的润色模型: {pid}"); continue; }

            foreach (var lmode in lookupModes)
            {
                bool lookup = lmode == "on";
                Console.WriteLine($"== 润色基准 {pm.Id} × {threads} 线程 × Lookup={lmode}");
                var part = Path.Combine(outDir, $"polish-part-{pm.Id}-{lmode}.json");
                var args = new List<string>
                {
                    "polish-bench-one", "--corpus", corpus, "--models", modelsDir,
                    "--polish-model", pm.Id, "--threads", threads.ToString(),
                    "--lookup", lmode, "--timeout", timeoutMs, "--part", part,
                };
                if (o.TryGetValue("limit", out var lim)) { args.Add("--limit"); args.Add(lim); }
                int rc = RunChild(exe, isDll, self, args);
                if (!File.Exists(part))
                {
                    summaries.Add(new PolishRunSummary { Model = pm.Id, Threads = threads, Lookup = lookup, Error = $"子进程失败，退出码 {rc}" });
                    continue;
                }
                var res = JsonSerializer.Deserialize<PolishPartResult>(File.ReadAllText(part))!;
                summaries.Add(res.Summary);
                rows.AddRange(res.Rows);
            }

            if (!skipMem)
            {
                foreach (var aid in asrIds)
                {
                    var am = ModelCatalog.Find(aid);
                    if (am == null || !am.IsInstalled(modelsDir)) continue;
                    var previewVariants = am.Id == "sensevoice-small" ? new[] { false, true } : new[] { false };
                    foreach (var withPrev in previewVariants)
                    {
                        Console.WriteLine($"== 叠加内存实测 ASR={am.Id} + Polish={pm.Id} + Preview={(withPrev ? "on" : "off")}");
                        var mpart = Path.Combine(outDir, $"mem-{am.Id}-{pm.Id}-{(withPrev ? "prev" : "noprev")}.json");
                        var args = new List<string>
                        {
                            "polish-mem-one", "--models", modelsDir, "--asr", am.Id,
                            "--polish-model", pm.Id, "--threads", threads.ToString(),
                            "--preview", withPrev ? "on" : "off", "--part", mpart,
                        };
                        int rc = RunChild(exe, isDll, self, args);
                        if (!File.Exists(mpart))
                        {
                            memRows.Add(new CombinedMemoryRow { AsrModel = am.Id, PolishModel = pm.Id, WithPreview = withPrev, Threads = threads, Error = $"子进程失败，退出码 {rc}" });
                            continue;
                        }
                        memRows.Add(JsonSerializer.Deserialize<CombinedMemoryRow>(File.ReadAllText(mpart))!);
                    }
                }
            }
        }

        WriteReport(outDir, rows, summaries, memRows);
        Console.WriteLine("轻度润色报告: " + Path.Combine(outDir, "polish_report.html"));
        return 0;
    }

    private static int RunChild(string exe, bool isDll, string self, List<string> args)
    {
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false };
        if (isDll) psi.ArgumentList.Add(self);
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        p.WaitForExit();
        return p.ExitCode;
    }

    public static int RunOne(Dictionary<string, string> o)
    {
        var corpus = Program.Req(o, "corpus");
        var modelsDir = Program.Req(o, "models");
        var pm = PolishModelCatalog.Resolve(modelsDir, Program.Req(o, "polish-model"))!;
        int threads = int.Parse(Program.Req(o, "threads"));
        bool lookup = (o.GetValueOrDefault("lookup") ?? "on") == "on";
        int timeoutMs = int.Parse(o.GetValueOrDefault("timeout") ?? "4000");

        var casesPath = Path.Combine(corpus, "polish", "cases.json");
        var cases = JsonSerializer.Deserialize<List<PolishCase>>(File.ReadAllText(casesPath))!;
        if (o.TryGetValue("limit", out var lim)) cases = cases.Take(int.Parse(lim)).ToList();

        var hotwords = Corpus.Hotwords(corpus);
        var post = new TextPostProcessor(new Lexicon(hotwords, Array.Empty<ReplaceRule>()), new PostProcessOptions());
        var pOpts = new PolishOptions { LookupDecoding = lookup, TimeoutMs = timeoutMs };

        var summary = new PolishRunSummary { Model = pm.Id, Threads = threads, Lookup = lookup };
        var rows = new List<PolishRow>();

        using var sampler = new PeakMemorySampler(20);
        var swLoad = Stopwatch.StartNew();
        using var polisher = new LlamaTextPolisher(pm, modelsDir, threads);
        summary.LoadSec = swLoad.Elapsed.TotalSeconds;
        summary.SystemPromptTokens = polisher.SystemPromptTokens;
        summary.ThinkingDisabled = polisher.ThinkingDisabled;

        // 预热一次
        polisher.Polish("嗯那个明天下午三点开会", pOpts);

        // 40 字与 150 字基准耗时（各测 5 次）
        for (int i = 0; i < 5; i++)
        {
            var r40 = polisher.Polish(Sample40Char, pOpts);
            summary.Latency40Sec.Add(r40.ElapsedMs / 1000.0);
        }
        for (int i = 0; i < 5; i++)
        {
            var r150 = polisher.Polish(Sample150Char, pOpts);
            summary.Latency150Sec.Add(r150.ElapsedMs / 1000.0);
        }

        // 跑全量 40 句专项测试集
        int idx = 0;
        foreach (var c in cases)
        {
            var ruleFallback = post.Process(c.Raw);
            var call = polisher.Polish(c.Raw, pOpts);
            bool fallback;
            string rejectReason;
            string final;

            if (!call.Ok)
            {
                fallback = true;
                rejectReason = call.TimedOut ? PolishRejectReason.Timeout.ToString() : PolishRejectReason.Error.ToString();
                final = ruleFallback;
            }
            else
            {
                // FR-48 护栏校验（先对 LLM 原生输出执行护栏）
                var g1 = PolishGuardrail.Validate(c.Raw, call.Text, hotwords);
                if (!g1.Accepted)
                {
                    fallback = true;
                    rejectReason = g1.Reason.ToString();
                    final = ruleFallback;
                }
                else
                {
                    // FR-49 热词模糊替换、强制规则与规则整理后置兜底
                    var processed = post.Process(g1.Text);
                    var g2 = PolishGuardrail.Validate(c.Raw, processed, hotwords);
                    if (!g2.Accepted)
                    {
                        fallback = true;
                        rejectReason = "Post_" + g2.Reason;
                        final = ruleFallback;
                    }
                    else
                    {
                        fallback = false;
                        rejectReason = "";
                        final = processed;
                    }
                }
            }

            var row = new PolishRow
            {
                Model = pm.Id,
                Threads = threads,
                Lookup = lookup,
                Type = c.Type,
                Id = c.Id,
                RawChars = PolishRouter.CountContentChars(c.Raw),
                InTokens = call.InputTokens,
                OutTokens = call.OutputTokens,
                ForwardPasses = call.ForwardPasses,
                DraftProposed = call.DraftProposedTokens,
                DraftAccepted = call.DraftAcceptedTokens,
                PrefillMs = call.PrefillMs,
                DecodeMs = call.DecodeMs,
                ElapsedMs = call.ElapsedMs,
                Fallback = fallback,
                RejectReason = rejectReason,
                Raw = c.Raw,
                LlmRaw = call.Text,
                Final = final,
                Expected = c.Expected,
                CerExpected = ErrorRate.Compute(c.Expected, final).Rate,
            };

            EvaluateMetrics(c, row);
            rows.Add(row);
            if (++idx % 10 == 0)
                Console.WriteLine($"   {pm.Id} Lookup={(lookup ? "on" : "off")} {idx}/{cases.Count} 当前 {call.ElapsedMs:F0}ms (passes={call.ForwardPasses}, accepted={call.DraftAcceptedTokens}/{call.DraftProposedTokens})");
        }

        summary.PeakMemMb = sampler.PeakBytes / 1048576.0;
        File.WriteAllText(Program.Req(o, "part"), JsonSerializer.Serialize(new PolishPartResult { Summary = summary, Rows = rows }));
        return 0;
    }

    public static int RunCombinedMemOne(Dictionary<string, string> o)
    {
        var modelsDir = Program.Req(o, "models");
        var asrModel = ModelCatalog.Find(Program.Req(o, "asr"))!;
        var polishModel = PolishModelCatalog.Resolve(modelsDir, Program.Req(o, "polish-model"))!;
        int threads = int.Parse(Program.Req(o, "threads"));
        bool withPreview = (o.GetValueOrDefault("preview") ?? "off") == "on";

        var rec = new CombinedMemoryRow
        {
            AsrModel = asrModel.Id,
            PolishModel = polishModel.Id,
            WithPreview = withPreview,
            Threads = threads,
        };

        try
        {
            var wavPath = new AppPaths().SelfTestWavPath;
            var audio = WavFile.Read16k(wavPath);
            using var sampler = new PeakMemorySampler(20);
            using var recognizer = RecognizerFactory.Create(asrModel, modelsDir, threads);
            var vad = new VadSegmenter(ModelCatalog.VadPath(modelsDir));
            using var polisher = new LlamaTextPolisher(polishModel, modelsDir, threads);
            StreamingPreview? preview = null;
            if (withPreview && ModelCatalog.StreamingZipformer.IsInstalled(modelsDir))
                preview = new StreamingPreview(ModelCatalog.StreamingZipformer, modelsDir, 2);

            try
            {
                // 预热
                recognizer.Recognize(audio[..Math.Min(audio.Length, 32000)], Array.Empty<string>());
                polisher.Polish("嗯那个明天下午三点开会", new PolishOptions { LookupDecoding = true });
                if (preview != null)
                {
                    preview.Begin();
                    preview.Accept(audio[..Math.Min(audio.Length, 32000)]);
                    preview.End();
                }

                var pipeline = new RecognitionPipeline(recognizer, vad, new TextPostProcessor(Lexicon.Empty, new PostProcessOptions()));
                var sw = Stopwatch.StartNew();
                pipeline.Process(audio);
                rec.Asr10sSec = sw.Elapsed.TotalSeconds;

                var pRes = polisher.Polish(Sample40Char, new PolishOptions { LookupDecoding = true });
                rec.Polish40Sec = pRes.ElapsedMs / 1000.0;
                rec.PeakMemMb = sampler.PeakBytes / 1048576.0;
            }
            finally
            {
                preview?.Dispose();
            }
        }
        catch (Exception e)
        {
            rec.Error = e.GetType().Name + ": " + e.Message;
        }

        File.WriteAllText(Program.Req(o, "part"), JsonSerializer.Serialize(rec));
        return rec.Error == null ? 0 : 1;
    }

    private static void EvaluateMetrics(PolishCase c, PolishRow row)
    {
        static string Norm(string s) => s.Replace(" ", "").ToUpperInvariant();
        var finNorm = Norm(row.Final);
        var finNumNorm = Norm(ErrorRate.NormalizeNumbers(ChineseNumber.Normalize(row.Final)));

        // 1. 口误自纠率
        if (c.Type == "self_correction")
        {
            row.SelfFixEligible = 1;
            bool allMust = c.MustContain.All(k =>
            {
                var kn = Norm(k);
                var knn = Norm(ErrorRate.NormalizeNumbers(ChineseNumber.Normalize(k)));
                return finNorm.Contains(kn, StringComparison.Ordinal) || finNumNorm.Contains(knn, StringComparison.Ordinal);
            });
            bool noForbidden = c.MustNotContain.All(k => !finNorm.Contains(Norm(k), StringComparison.Ordinal));
            row.SelfFixOk = allMust && noForbidden ? 1 : 0;
        }

        // 2. 问句误回答数
        if (c.Type == "question")
        {
            bool answered = !PolishGuardrail.IsLikelyQuestion(row.Final);
            row.QuestionAnswered = answered ? 1 : 0;
        }

        // 3. 热词误改数
        row.HotwordTotal = c.Hotwords.Count;
        foreach (var hw in c.Hotwords)
        {
            if (!finNorm.Contains(Norm(hw), StringComparison.Ordinal)) row.HotwordAltered++;
        }

        // 4. 核心数字误改数
        var outNums = PolishGuardrail.ExtractAllNumbers(row.Final);
        row.NumberTotal = c.CoreNumbers.Count;
        foreach (var numStr in c.CoreNumbers)
        {
            if (decimal.TryParse(numStr, NumberStyles.Number, CultureInfo.InvariantCulture, out var expectedNum))
            {
                if (!outNums.Contains(expectedNum)) row.NumberAltered++;
            }
        }
    }

    private static string F(double v, string fmt = "F3") => double.IsNaN(v) ? "" : v.ToString(fmt, CultureInfo.InvariantCulture);
    private static string Csv(string? s) => "\"" + (s ?? "").Replace("\"", "\"\"") + "\"";
    private static string Enc(string? s) => (s ?? "").Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");

    public static void WriteReport(string dir, List<PolishRow> rows, List<PolishRunSummary> summaries, List<CombinedMemoryRow> memRows)
    {
        // 1. 明细 CSV
        var dcsv = new StringBuilder("model,threads,lookup,type,id,raw_chars,in_tokens,out_tokens,forward_passes,draft_proposed,draft_accepted,prefill_ms,decode_ms,elapsed_ms,fallback,reject_reason,self_fix_eligible,self_fix_ok,question_answered,hotword_total,hotword_altered,number_total,number_altered,cer_expected,raw,llm_raw,final,expected\n");
        foreach (var r in rows)
        {
            dcsv.Append(string.Join(",",
                r.Model, r.Threads, r.Lookup ? "on" : "off", r.Type, r.Id, r.RawChars,
                r.InTokens, r.OutTokens, r.ForwardPasses, r.DraftProposed, r.DraftAccepted,
                F(r.PrefillMs, "F1"), F(r.DecodeMs, "F1"), F(r.ElapsedMs, "F1"),
                r.Fallback ? 1 : 0, Csv(r.RejectReason),
                r.SelfFixEligible, r.SelfFixOk, r.QuestionAnswered,
                r.HotwordTotal, r.HotwordAltered, r.NumberTotal, r.NumberAltered,
                F(r.CerExpected, "F4"), Csv(r.Raw), Csv(r.LlmRaw), Csv(r.Final), Csv(r.Expected))).Append('\n');
        }
        File.WriteAllText(Path.Combine(dir, "polish_details.csv"), dcsv.ToString(), new UTF8Encoding(true));

        // 2. 汇总 CSV
        var scsv = new StringBuilder("model,threads,lookup,load_sec,peak_private_mb,sys_tokens,thinking_disabled,lat40_med_sec,lat150_med_sec,case_med_sec,self_fix_ok,self_fix_total,self_fix_rate,question_answered,hotword_altered,number_altered,fallback_count,fallback_rate,draft_accept_rate,error\n");
        foreach (var s in summaries)
        {
            var g = rows.Where(r => r.Model == s.Model && r.Threads == s.Threads && r.Lookup == s.Lookup).ToList();
            int sfTot = g.Sum(r => r.SelfFixEligible), sfOk = g.Sum(r => r.SelfFixOk);
            int qAns = g.Sum(r => r.QuestionAnswered);
            int hwAlt = g.Sum(r => r.HotwordAltered);
            int numAlt = g.Sum(r => r.NumberAltered);
            int fb = g.Count(r => r.Fallback);
            int dp = g.Sum(r => r.DraftProposed), da = g.Sum(r => r.DraftAccepted);
            double caseMed = Report.Pct(g.Select(r => r.ElapsedMs / 1000.0).ToList(), 50);
            scsv.Append(string.Join(",",
                s.Model, s.Threads, s.Lookup ? "on" : "off", F(s.LoadSec, "F2"), F(s.PeakMemMb, "F0"),
                s.SystemPromptTokens, s.ThinkingDisabled ? 1 : 0,
                F(Report.Pct(s.Latency40Sec, 50), "F3"), F(Report.Pct(s.Latency150Sec, 50), "F3"), F(caseMed, "F3"),
                sfOk, sfTot, F(sfTot == 0 ? 0 : (double)sfOk / sfTot, "F4"),
                qAns, hwAlt, numAlt, fb, F(g.Count == 0 ? 0 : (double)fb / g.Count, "F4"),
                F(dp == 0 ? 0 : (double)da / dp, "F4"), Csv(s.Error ?? ""))).Append('\n');
        }
        File.WriteAllText(Path.Combine(dir, "polish_summary.csv"), scsv.ToString(), new UTF8Encoding(true));

        // 3. 叠加内存 CSV
        var mcsv = new StringBuilder("asr_model,polish_model,with_preview,threads,peak_private_mb,asr10s_sec,polish40s_sec,combined_10s_sec,error\n");
        foreach (var m in memRows)
        {
            mcsv.Append(string.Join(",",
                m.AsrModel, m.PolishModel, m.WithPreview ? "on" : "off", m.Threads,
                F(m.PeakMemMb, "F0"), F(m.Asr10sSec, "F3"), F(m.Polish40Sec, "F3"), F(m.Combined10sSec, "F3"), Csv(m.Error ?? ""))).Append('\n');
        }
        File.WriteAllText(Path.Combine(dir, "polish_memory.csv"), mcsv.ToString(), new UTF8Encoding(true));

        // 4. HTML 汇总报告
        var h = new StringBuilder();
        h.Append("<!DOCTYPE html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\"><title>M0 轻度润色基准测试报告</title><style>");
        h.Append("body{font-family:'Microsoft YaHei UI',system-ui,sans-serif;margin:24px;color:#1f2937;max-width:1280px}table{border-collapse:collapse;margin:8px 0 20px;font-size:13px}");
        h.Append("th,td{border:1px solid #d1d5db;padding:5px 8px;text-align:right}th{background:#f3f4f6}td.l{text-align:left}.bad{color:#b91c1c;font-weight:600}.ok{color:#15803d;font-weight:600}");
        h.Append("pre{background:#f9fafb;padding:8px;border:1px solid #e5e7eb}</style></head><body>");
        h.Append("<h1>M0 离线本地轻度润色基准测试报告</h1><h2>本机配置</h2><pre>").Append(Enc(Program.MachineInfo())).Append("\n测试时间: ").Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm")).Append("</pre>");
        h.Append("<p>所有数字均可由 <code>polish_details.csv</code>、<code>polish_summary.csv</code>、<code>polish_memory.csv</code> 复算。温度固定 0（贪心解码），已启用 System Prompt KV Cache 复用，Qwen3 强制关闭思考模式。</p>");

        h.Append("<h2>一、候选模型 × Lookup 解码汇总（40 句专项测试集）</h2><table><tr><th>模型</th><th>线程</th><th>Lookup</th><th>加载(s)</th><th>独立峰值内存(MB)</th><th>40字中位(s)</th><th>150字中位(s)</th><th>40句中位(s)</th><th>口误自纠率</th><th>问句误回答</th><th>热词误改</th><th>核心数字误改</th><th>护栏回退率</th><th>草稿采纳率</th></tr>");
        foreach (var s in summaries)
        {
            if (s.Error != null) { h.Append($"<tr><td class=l>{Enc(s.Model)}</td><td>{s.Threads}</td><td>{(s.Lookup ? "开" : "关")}</td><td colspan=11 class=l>{Enc(s.Error)}</td></tr>"); continue; }
            var g = rows.Where(r => r.Model == s.Model && r.Threads == s.Threads && r.Lookup == s.Lookup).ToList();
            int sfTot = g.Sum(r => r.SelfFixEligible), sfOk = g.Sum(r => r.SelfFixOk);
            int qAns = g.Sum(r => r.QuestionAnswered), hwAlt = g.Sum(r => r.HotwordAltered), numAlt = g.Sum(r => r.NumberAltered);
            int fb = g.Count(r => r.Fallback);
            int dp = g.Sum(r => r.DraftProposed), da = g.Sum(r => r.DraftAccepted);
            double l40 = Report.Pct(s.Latency40Sec, 50), l150 = Report.Pct(s.Latency150Sec, 50);
            double cm = Report.Pct(g.Select(r => r.ElapsedMs / 1000.0).ToList(), 50);
            string latCls = l40 <= 1.5 ? "ok" : (l40 <= 2.0 ? "" : "bad");
            string redCls(int v) => v == 0 ? "ok" : "bad";
            h.Append($"<tr><td class=l>{Enc(s.Model)}</td><td>{s.Threads}</td><td>{(s.Lookup ? "开" : "关")}</td><td>{F(s.LoadSec, "F2")}</td><td>{F(s.PeakMemMb, "F0")}</td><td class=\"{latCls}\">{F(l40, "F2")}</td><td>{F(l150, "F2")}</td><td>{F(cm, "F2")}</td><td>{sfOk}/{sfTot} ({F(sfTot == 0 ? 0 : 100.0 * sfOk / sfTot, "F1")}%)</td><td class=\"{redCls(qAns)}\">{qAns}</td><td class=\"{redCls(hwAlt)}\">{hwAlt}</td><td class=\"{redCls(numAlt)}\">{numAlt}</td><td>{fb}/{g.Count} ({F(g.Count == 0 ? 0 : 100.0 * fb / g.Count, "F1")}%)</td><td>{(dp == 0 ? "—" : $"{F(100.0 * da / dp, "F1")}%")}</td></tr>");
        }
        h.Append("</table>");

        if (memRows.Count > 0)
        {
            h.Append("<h2>二、ASR + 轻度润色叠加常驻内存峰值与 10 秒总延迟</h2><table><tr><th>定稿 ASR 模型</th><th>轻度润色模型</th><th>实时预览</th><th>线程</th><th>合计 Private Bytes 峰值(MB)</th><th>10秒 ASR(s)</th><th>40字润色(s)</th><th>合计延迟(s)</th><th>达标判断（≤2048MB / 快速档≤1536MB，≤2.5s）</th></tr>");
            foreach (var m in memRows)
            {
                if (m.Error != null) { h.Append($"<tr><td class=l>{Enc(m.AsrModel)}</td><td class=l>{Enc(m.PolishModel)}</td><td>{(m.WithPreview ? "开" : "关")}</td><td>{m.Threads}</td><td colspan=5 class=l>{Enc(m.Error)}</td></tr>"); continue; }
                double memLimit = m.AsrModel == "sensevoice-small" ? 1536 : 2048;
                bool ok = m.PeakMemMb <= memLimit && m.Combined10sSec <= 2.5;
                h.Append($"<tr><td class=l>{Enc(m.AsrModel)}</td><td class=l>{Enc(m.PolishModel)}</td><td>{(m.WithPreview ? "开" : "关")}</td><td>{m.Threads}</td><td class=\"{(m.PeakMemMb <= memLimit ? "ok" : "bad")}\">{F(m.PeakMemMb, "F0")}</td><td>{F(m.Asr10sSec, "F2")}</td><td>{F(m.Polish40Sec, "F2")}</td><td class=\"{(m.Combined10sSec <= 2.5 ? "ok" : "bad")}\">{F(m.Combined10sSec, "F2")}</td><td class=\"{(ok ? "ok" : "bad")}\">{(ok ? "达标" : "超限")}</td></tr>");
            }
            h.Append("</table>");
        }

        h.Append("<h2>三、逐句对比摘录（Lookup=开）</h2>");
        foreach (var mg in rows.Where(r => r.Lookup).GroupBy(r => r.Model))
        {
            h.Append($"<h3>{Enc(mg.Key)}</h3><table><tr><th>编号</th><th>类别</th><th>耗时(ms)</th><th>步数</th><th>回退</th><th class=l>模拟原稿</th><th class=l>模型原生输出</th><th class=l>最终上屏</th></tr>");
            foreach (var r in mg)
            {
                h.Append($"<tr><td>{r.Id}</td><td class=l>{r.Type}</td><td>{F(r.ElapsedMs, "F0")}</td><td>{r.ForwardPasses}</td><td>{(r.Fallback ? Enc(r.RejectReason) : "—")}</td><td class=l>{Enc(r.Raw)}</td><td class=l>{Enc(r.LlmRaw)}</td><td class=l>{Enc(r.Final)}</td></tr>");
            }
            h.Append("</table>");
        }
        h.Append("</body></html>");
        File.WriteAllText(Path.Combine(dir, "polish_report.html"), h.ToString(), new UTF8Encoding(false));
    }

    public sealed class HomophoneCase
    {
        [JsonPropertyName("id")] public string Id { get; set; } = "";
        [JsonPropertyName("type")] public string Type { get; set; } = "";
        [JsonPropertyName("context")] public string Context { get; set; } = "";
        [JsonPropertyName("raw")] public string Raw { get; set; } = "";
        [JsonPropertyName("expected")] public string Expected { get; set; } = "";
        [JsonPropertyName("must_contain")] public List<string> MustContain { get; set; } = new();
        [JsonPropertyName("must_not_contain")] public List<string> MustNotContain { get; set; } = new();
    }

    /// <summary>
    /// 方案 A 同音/多音字/模糊音/专名/光标上文纠错专项评测：
    ///   homophone-bench --cases corpus\homophone\cases.json --models models --polish-model qwen2.5-1.5b-instruct-q4_k_m [--threads 4] [--lookup on] [--out artifacts\plan-a]
    /// </summary>
    public static int RunHomophoneBench(Dictionary<string, string> o)
    {
        var casesPath = Program.Req(o, "cases");
        var modelsDir = Program.Req(o, "models");
        var pid = Program.Req(o, "polish-model");
        int threads = int.Parse(o.GetValueOrDefault("threads") ?? Hardware.DefaultThreads.ToString());
        bool lookup = (o.GetValueOrDefault("lookup") ?? "on") == "on";
        int timeoutMs = int.Parse(o.GetValueOrDefault("timeout") ?? "8000");
        var outDir = o.GetValueOrDefault("out") ?? Path.Combine(Environment.CurrentDirectory, "homophone-bench");
        Directory.CreateDirectory(outDir);

        var cases = JsonSerializer.Deserialize<List<HomophoneCase>>(File.ReadAllText(casesPath))!;
        var pm = PolishModelCatalog.Resolve(modelsDir, pid)
                 ?? throw new InvalidOperationException("未找到润色模型: " + pid);
        var post = new TextPostProcessor(Lexicon.Empty, new PostProcessOptions());

        using var sampler = new PeakMemorySampler(20);
        var swLoad = Stopwatch.StartNew();
        using var polisher = new LlamaTextPolisher(pm, modelsDir, threads);
        double loadSec = swLoad.Elapsed.TotalSeconds;

        // 预热
        polisher.Polish("麻烦按时提交季度报高", new PolishOptions { LookupDecoding = lookup, TimeoutMs = timeoutMs });

        var detailCsv = new StringBuilder("model,id,type,raw_chars,elapsed_ms,passes,fallback,reason,fixed,cer_before,cer_after,context,raw,llm_raw,final,expected\n");
        var times = new List<double>();
        int totalOk = 0, fallbackCount = 0;
        double sumCerBefore = 0, sumCerAfter = 0;
        var byType = new Dictionary<string, (int Ok, int Total)>();

        foreach (var c in cases)
        {
            var ruleFallback = post.Process(c.Raw);
            var pOpts = new PolishOptions { LookupDecoding = lookup, TimeoutMs = timeoutMs, CursorContext = c.Context };
            var call = polisher.Polish(c.Raw, pOpts);

            bool fallback = false;
            string reason = "";
            string final;
            if (!call.Ok)
            {
                fallback = true;
                reason = call.TimedOut ? "Timeout" : "Error";
                final = ruleFallback;
            }
            else
            {
                var g1 = PolishGuardrail.Validate(c.Raw, call.Text, null, new PolishGuardOptions { CheckHotwords = false });
                if (!g1.Accepted)
                {
                    fallback = true;
                    reason = g1.Reason.ToString();
                    final = ruleFallback;
                }
                else
                {
                    var processed = post.Process(g1.Text);
                    var g2 = PolishGuardrail.Validate(c.Raw, processed);
                    if (!g2.Accepted)
                    {
                        fallback = true;
                        reason = "Post_" + g2.Reason;
                        final = ruleFallback;
                    }
                    else final = processed;
                }
            }

            if (fallback) fallbackCount++;
            times.Add(call.ElapsedMs);

            double cb = ErrorRate.Compute(c.Expected, ruleFallback).Rate;
            double ca = ErrorRate.Compute(c.Expected, final).Rate;
            sumCerBefore += cb;
            sumCerAfter += ca;

            bool fixedOk = (c.MustContain.All(m => final.Contains(m, StringComparison.OrdinalIgnoreCase))
                            || (ca == 0.0 && c.MustNotContain.Count == 0))
                        && c.MustNotContain.All(m => !final.Contains(m, StringComparison.OrdinalIgnoreCase));
            if (fixedOk) totalOk++;

            byType.TryGetValue(c.Type, out var st);
            byType[c.Type] = (st.Ok + (fixedOk ? 1 : 0), st.Total + 1);

            detailCsv.Append(string.Join(",",
                pm.Id, c.Id, c.Type, PolishRouter.CountContentChars(c.Raw),
                F(call.ElapsedMs, "F1"), call.ForwardPasses, fallback ? 1 : 0, Csv(reason),
                fixedOk ? 1 : 0, F(cb, "F4"), F(ca, "F4"),
                Csv(c.Context), Csv(c.Raw), Csv(call.Text), Csv(final), Csv(c.Expected))).Append('\n');
        }

        double peakMb = sampler.PeakBytes / 1048576.0;
        double medMs = Report.Pct(times, 50);
        double p90Ms = Report.Pct(times, 90);
        File.WriteAllText(Path.Combine(outDir, $"homophone_{pm.Id}.csv"), detailCsv.ToString(), new UTF8Encoding(true));

        Console.WriteLine($"[{pm.Id}] load={loadSec:F2}s peak={peakMb:F0}MB med={medMs:F0}ms p90={p90Ms:F0}ms fix={totalOk}/{cases.Count} ({100.0 * totalOk / cases.Count:F1}%) CER {100.0 * sumCerBefore / cases.Count:F2}% -> {100.0 * sumCerAfter / cases.Count:F2}% fallback={fallbackCount}/{cases.Count}");
        foreach (var kv in byType)
            Console.WriteLine($"   {kv.Key,-18}: {kv.Value.Ok}/{kv.Value.Total} ({100.0 * kv.Value.Ok / kv.Value.Total:F1}%)");
        return 0;
    }
}
