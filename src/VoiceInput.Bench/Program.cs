using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using VoiceInput.Core;
using VoiceInput.Text;

namespace VoiceInput.Bench;

/// <summary>
/// M0 基准测试工具。
///   hwinfo                                 输出 CPU 型号、物理核心数、内存、系统版本
///   record --corpus DIR [--category C]     逐句显示语料文本，按空格开始/结束录音，存成 corpus/&lt;类别&gt;/&lt;编号&gt;.wav（Windows）
///   run --corpus DIR --models DIR [--out DIR] [--model a,b] [--threads 2,4,all] [--hotwords on,off] [--category c1,c2] [--limit N]
///   stress --models DIR --model ID [--n 500] [--threads 4] [--out DIR]   连续识别稳定性测试，记录内存曲线
/// </summary>
public static class Program
{
    public static int Main(string[] args)
    {
        NativeLibraryLoader.EnsureInitialized();
        try { Console.OutputEncoding = Encoding.UTF8; } catch { /* 某些控制台（如 Wine）不支持 */ }
        if (args.Length == 0) { Usage(); return 1; }
        var opts = ParseOpts(args.Skip(1).ToArray());
        try
        {
            return args[0] switch
            {
                "hwinfo" => HwInfo(),
                "record" => Recorder.Run(Req(opts, "corpus"), opts.GetValueOrDefault("category")),
                "run" => Runner.Run(opts),
                "run-one" => Runner.RunOne(opts),
                "stress" => Stress.Run(opts),
                "incremental" => IncrementalBench.Run(opts),
                "context" => ContextBench.Run(opts),
                "polish-bench" => PolishBench.Run(opts),
                "polish-bench-one" => PolishBench.RunOne(opts),
                "polish-mem-one" => PolishBench.RunCombinedMemOne(opts),
                "homophone-bench" => PolishBench.RunHomophoneBench(opts),
                _ => Usage(),
            };
        }
        catch (Exception e)
        {
            Console.Error.WriteLine("错误: " + e.Message);
            Console.Error.WriteLine(e.StackTrace);
            return 2;
        }
    }

    private static int Usage()
    {
        Console.WriteLine("用法: VoiceInput.Bench hwinfo | record --corpus DIR | run --corpus DIR --models DIR [--out DIR] | polish-bench --corpus DIR --models DIR [--out DIR] | stress --models DIR --model ID");
        return 1;
    }

    public static Dictionary<string, string> ParseOpts(string[] a)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < a.Length; i++)
        {
            if (!a[i].StartsWith("--")) continue;
            var k = a[i][2..];
            d[k] = i + 1 < a.Length && !a[i + 1].StartsWith("--") ? a[++i] : "true";
        }
        return d;
    }

    public static string Req(Dictionary<string, string> o, string k) =>
        o.TryGetValue(k, out var v) ? v : throw new ArgumentException("缺少参数 --" + k);

    public static string MachineInfo() =>
        $"CPU: {Hardware.CpuName()}\n物理核心: {Hardware.PhysicalCores}\n逻辑处理器: {Environment.ProcessorCount}\n内存: {Hardware.TotalMemoryGb():F1} GB\n系统: {Hardware.OsDescription()}\n.NET: {Environment.Version}";

    private static int HwInfo()
    {
        Console.WriteLine(MachineInfo());
        return 0;
    }
}

/// <summary>语料条目。</summary>
public sealed record CorpusItem(string Category, string Id, string Text, string Wav, bool Synthetic);

public static class Corpus
{
    public static readonly string[] Categories = { "gongwen", "oa", "chat", "wps", "numbers", "mixed", "hotword", "distractor" };

    public static List<CorpusItem> Load(string dir, IEnumerable<string>? cats = null)
    {
        var list = new List<CorpusItem>();
        foreach (var c in cats ?? Categories)
        {
            var d = Path.Combine(dir, c);
            if (!Directory.Exists(d)) continue;
            foreach (var txt in Directory.GetFiles(d, "*.txt").OrderBy(x => x, StringComparer.Ordinal))
            {
                var id = Path.GetFileNameWithoutExtension(txt);
                var wav = Path.ChangeExtension(txt, ".wav");
                bool synthetic = File.Exists(Path.ChangeExtension(txt, ".tts"));
                list.Add(new CorpusItem(c, id, File.ReadAllText(txt).Trim(), wav, synthetic));
            }
        }
        return list;
    }

    public static List<string> Hotwords(string dir)
    {
        var f = Path.Combine(dir, "hotwords.txt");
        return File.Exists(f) ? Lexicon.ParseHotwords(File.ReadAllText(f)) : new List<string>();
    }
}

/// <summary>record 子命令（Windows）。</summary>
public static class Recorder
{
    public static int Run(string corpus, string? category)
    {
        if (!OperatingSystem.IsWindows()) { Console.WriteLine("record 只能在 Windows 上运行"); return 1; }
        var items = Corpus.Load(corpus, category == null ? null : new[] { category });
        Console.WriteLine($"共 {items.Count} 条。操作：空格 开始/结束录音，R 重录上一条，S 跳过，Q 退出。已有真人录音的条目会跳过。");
        using var mic = new Platform.MicrophoneCapture();
        mic.Configure("default", false);
        int i = 0;
        while (i < items.Count)
        {
            var it = items[i];
            bool exists = File.Exists(it.Wav) && !it.Synthetic;
            if (exists) { i++; continue; }
            Console.WriteLine();
            Console.WriteLine($"[{i + 1}/{items.Count}] {it.Category}/{it.Id}");
            Console.WriteLine("  " + it.Text);
            Console.Write("  按空格开始录音… ");
            var k = Console.ReadKey(true).Key;
            if (k == ConsoleKey.Q) break;
            if (k == ConsoleKey.S) { i++; Console.WriteLine("跳过"); continue; }
            if (k == ConsoleKey.R && i > 0) { i--; DeleteRecording(items[i]); continue; }
            if (k != ConsoleKey.Spacebar) continue;
            var st = mic.Start();
            if (st != Platform.MicStatus.Ok) { Console.WriteLine("麦克风不可用: " + st); return 2; }
            Console.Write("录音中，再按空格结束… ");
            while (Console.ReadKey(true).Key != ConsoleKey.Spacebar) { }
            var audio = mic.Stop();
            WavFile.Write(it.Wav, audio);
            var marker = Path.ChangeExtension(it.Wav, ".tts");
            if (File.Exists(marker)) File.Delete(marker);
            Console.WriteLine($"已保存 {audio.Length / 16000.0:F1} 秒");
            i++;
        }
        return 0;
    }

    private static void DeleteRecording(CorpusItem it)
    {
        if (File.Exists(it.Wav)) File.Delete(it.Wav);
    }
}

/// <summary>单条结果（CSV 一行）。</summary>
public sealed class Row
{
    public string Model { get; set; } = "";
    public int Threads { get; set; }
    public bool Hotwords { get; set; }
    public string Category { get; set; } = "";
    public string Id { get; set; } = "";
    public bool Synthetic { get; set; }
    public double AudioSec { get; set; }
    public double ProcSec { get; set; }
    public double Rtf { get; set; }
    public int RefLen { get; set; }
    public int ErrRaw { get; set; }
    public int ErrFinal { get; set; }
    public int HotwordTotal { get; set; }
    public int HotwordCorrect { get; set; }
    public int Replacements { get; set; }
    public int FalseReplacements { get; set; }
    public string Reference { get; set; } = "";
    public string Raw { get; set; } = "";
    public string Final { get; set; } = "";
}

/// <summary>每个（模型, 线程）配置的汇总信息（加载时间、内存、10 秒音频耗时）。</summary>
public sealed class ConfigSummary
{
    public string Model { get; set; } = "";
    public int Threads { get; set; }
    public double LoadSec { get; set; }
    public double PeakMemMb { get; set; }
    public List<double> Latency10s { get; set; } = new();
    public string? Error { get; set; }
}

public static class Runner
{
    /// <summary>run：对每个模型 × 线程数在独立子进程中测试（内存数字互不干扰），然后汇总出 CSV 和 HTML。</summary>
    public static int Run(Dictionary<string, string> o)
    {
        var corpus = Program.Req(o, "corpus");
        var models = Program.Req(o, "models");
        var outDir = o.GetValueOrDefault("out") ?? Path.Combine(Environment.CurrentDirectory, "bench-" + DateTime.Now.ToString("yyyyMMdd-HHmm"));
        Directory.CreateDirectory(outDir);
        var modelIds = (o.GetValueOrDefault("model") ?? string.Join(",", ModelCatalog.Offline.Where(m => m.IsInstalled(models)).Select(m => m.Id))).Split(',', StringSplitOptions.RemoveEmptyEntries);
        var threadSpec = (o.GetValueOrDefault("threads") ?? "2,4,all").Split(',');
        var threads = threadSpec.Select(t => t == "all" ? Environment.ProcessorCount : int.Parse(t)).Where(t => t <= Environment.ProcessorCount).Distinct().OrderBy(t => t).ToList();
        if (threads.Count == 0) threads.Add(Environment.ProcessorCount);
        var exe = Environment.ProcessPath!;
        bool isDll = Path.GetFileName(exe).StartsWith("dotnet", StringComparison.OrdinalIgnoreCase);
        var self = typeof(Program).Assembly.Location;
        var summaries = new List<ConfigSummary>();
        var rows = new List<Row>();
        foreach (var id in modelIds)
        {
            var m = ModelCatalog.Find(id);
            if (m == null || !m.IsInstalled(models)) { Console.WriteLine($"跳过未安装的模型 {id}"); continue; }
            foreach (var t in threads)
            {
                Console.WriteLine($"== {id} × {t} 线程");
                var part = Path.Combine(outDir, $"part-{id}-{t}.json");
                var psi = new ProcessStartInfo(exe) { UseShellExecute = false };
                if (isDll) psi.ArgumentList.Add(self);
                foreach (var a in new[] { "run-one", "--corpus", corpus, "--models", models, "--model", id, "--threads", t.ToString(), "--part", part,
                             "--hotwords", o.GetValueOrDefault("hotwords") ?? "on,off" })
                    psi.ArgumentList.Add(a);
                if (o.TryGetValue("category", out var cat)) { psi.ArgumentList.Add("--category"); psi.ArgumentList.Add(cat); }
                if (o.TryGetValue("limit", out var lim)) { psi.ArgumentList.Add("--limit"); psi.ArgumentList.Add(lim); }
                using var p = Process.Start(psi)!;
                p.WaitForExit();
                if (!File.Exists(part)) { summaries.Add(new ConfigSummary { Model = id, Threads = t, Error = "子进程失败，退出码 " + p.ExitCode }); continue; }
                var res = JsonSerializer.Deserialize<PartResult>(File.ReadAllText(part))!;
                summaries.Add(res.Summary);
                rows.AddRange(res.Rows);
            }
        }
        Report.Write(outDir, rows, summaries);
        Console.WriteLine("报告: " + Path.Combine(outDir, "report.html"));
        return 0;
    }

    public sealed class PartResult
    {
        public ConfigSummary Summary { get; set; } = new();
        public List<Row> Rows { get; set; } = new();
    }

    public static int RunOne(Dictionary<string, string> o)
    {
        var corpus = Program.Req(o, "corpus");
        var models = Program.Req(o, "models");
        var model = ModelCatalog.Find(Program.Req(o, "model"))!;
        int threads = int.Parse(Program.Req(o, "threads"));
        var cats = o.TryGetValue("category", out var c) ? c.Split(',') : null;
        var items = Corpus.Load(corpus, cats).Where(i => File.Exists(i.Wav)).ToList();
        if (o.TryGetValue("limit", out var lim)) items = items.GroupBy(i => i.Category).SelectMany(g => g.Take(int.Parse(lim))).ToList();
        var hotwords = Corpus.Hotwords(corpus);
        var modes = (o.GetValueOrDefault("hotwords") ?? "on,off").Split(',').Select(x => x == "on").ToList();

        var summary = new ConfigSummary { Model = model.Id, Threads = threads };
        var rows = new List<Row>();
        using var sampler = new PeakMemorySampler(20);
        var sw = Stopwatch.StartNew();
        using var rec = RecognizerFactory.Create(model, models, threads);
        var vad = new VadSegmenter(ModelCatalog.VadPath(models));
        summary.LoadSec = sw.Elapsed.TotalSeconds;
        var selftest = new AppPaths().SelfTestWavPath;
        var warm = File.Exists(selftest) ? WavFile.Read16k(selftest) : (items.Count > 0 ? WavFile.Read16k(items[0].Wav) : new float[16000]);
        rec.Recognize(warm[..Math.Min(warm.Length, 32000)], Array.Empty<string>());

        foreach (var hw in modes)
        {
            var lex = hw ? new Lexicon(hotwords, Array.Empty<ReplaceRule>()) : Lexicon.Empty;
            var pipeline = new RecognitionPipeline(rec, vad, new TextPostProcessor(lex, new PostProcessOptions()));
            // 10 秒测试音频：松开到出字的处理耗时（10 次）
            if (hw && File.Exists(selftest))
                for (int i = 0; i < 10; i++)
                {
                    var t0 = Stopwatch.StartNew();
                    pipeline.Process(warm);
                    summary.Latency10s.Add(t0.Elapsed.TotalSeconds);
                }
            int n = 0;
            foreach (var it in items)
            {
                var audio = WavFile.Read16k(it.Wav);
                var t0 = Stopwatch.StartNew();
                var r = pipeline.Process(audio);
                double proc = t0.Elapsed.TotalSeconds;
                var row = new Row
                {
                    Model = model.Id, Threads = threads, Hotwords = hw, Category = it.Category, Id = it.Id, Synthetic = it.Synthetic,
                    AudioSec = audio.Length / 16000.0, ProcSec = proc, Rtf = proc / Math.Max(0.01, audio.Length / 16000.0),
                    Reference = it.Text, Raw = r.RawText, Final = r.FinalText,
                };
                var er = ErrorRate.Compute(it.Text, r.RawText);
                var ef = ErrorRate.Compute(it.Text, r.FinalText);
                row.RefLen = er.ReferenceLength; row.ErrRaw = er.Errors; row.ErrFinal = ef.Errors;
                if (hw) HotwordStats(row, hotwords, r.Replacements);
                else HotwordStats(row, hotwords, Array.Empty<HotwordReplacement>());
                rows.Add(row);
                if (++n % 20 == 0) Console.WriteLine($"   {(hw ? "热词开" : "热词关")} {n}/{items.Count}");
            }
        }
        summary.PeakMemMb = sampler.PeakBytes / 1048576.0;
        File.WriteAllText(Program.Req(o, "part"), JsonSerializer.Serialize(new PartResult { Summary = summary, Rows = rows }));
        return 0;
    }

    /// <summary>热词正确率与误替换（PRD 第 1 节标准 3）。</summary>
    public static void HotwordStats(Row row, List<string> hotwords, IReadOnlyList<HotwordReplacement> reps)
    {
        static string N(string s) => s.Replace(" ", "").ToUpperInvariant();
        var refN = N(row.Reference);
        var finN = N(row.Final);
        foreach (var h in hotwords)
        {
            var hn = N(h);
            int cnt = Count(refN, hn);
            if (cnt == 0) continue;
            row.HotwordTotal += cnt;
            row.HotwordCorrect += Math.Min(cnt, Count(finN, hn));
        }
        row.Replacements = reps.Count;
        // 误替换：被替换成的热词不在参考文本里（干扰句和普通语料中的任何替换都算）
        row.FalseReplacements = reps.Count(r => !refN.Contains(N(r.Hotword)));
    }

    private static int Count(string s, string sub)
    {
        if (sub.Length == 0) return 0;
        int n = 0, i = 0;
        while ((i = s.IndexOf(sub, i, StringComparison.Ordinal)) >= 0) { n++; i += sub.Length; }
        return n;
    }
}

public static class Stress
{
    /// <summary>连续 500 次识别不崩溃；内存增长 &lt; 50MB（PRD 第 7 节）。</summary>
    public static int Run(Dictionary<string, string> o)
    {
        var models = Program.Req(o, "models");
        var model = ModelCatalog.Find(Program.Req(o, "model"))!;
        int n = int.Parse(o.GetValueOrDefault("n") ?? "500");
        int threads = int.Parse(o.GetValueOrDefault("threads") ?? Hardware.DefaultThreads.ToString());
        var outDir = o.GetValueOrDefault("out") ?? Environment.CurrentDirectory;
        Directory.CreateDirectory(outDir);
        var wavPath = o.GetValueOrDefault("wav") ?? new AppPaths().SelfTestWavPath;
        var audio = WavFile.Read16k(wavPath);
        using var rec = RecognizerFactory.Create(model, models, threads);
        var vad = new VadSegmenter(ModelCatalog.VadPath(models));
        var hot = o.TryGetValue("corpus", out var cdir) ? Corpus.Hotwords(cdir) : new List<string>();
        var pipeline = new RecognitionPipeline(rec, vad, new TextPostProcessor(new Lexicon(hot, Array.Empty<ReplaceRule>()), new PostProcessOptions()));
        var csv = new StringBuilder("iteration,private_mb,proc_sec,status\n");
        long? baseline = null;
        long peak = 0;
        var swAll = Stopwatch.StartNew();
        for (int i = 1; i <= n; i++)
        {
            var sw = Stopwatch.StartNew();
            var r = pipeline.Process(audio);
            double sec = sw.Elapsed.TotalSeconds;
            long mem = Hardware.PrivateBytes();
            if (i == 10) baseline = mem; // 前 10 次为预热（内存池、JIT），以第 10 次作基线
            peak = Math.Max(peak, mem);
            csv.Append(CultureInfo.InvariantCulture, $"{i},{mem / 1048576.0:F1},{sec:F3},{r.Status}\n");
            if (r.Status == RecognitionStatus.Failed) { Console.WriteLine($"第 {i} 次失败: {r.Error}"); }
            if (i % 50 == 0) Console.WriteLine($"  {i}/{n} 内存 {mem / 1048576}MB 本次 {sec:F2}s");
        }
        long end = Hardware.PrivateBytes();
        double growth = baseline == null ? 0 : (end - baseline.Value) / 1048576.0;
        File.WriteAllText(Path.Combine(outDir, $"stress-{model.Id}.csv"), csv.ToString());
        var summary = $"model={model.Id} threads={threads} n={n} 总用时={swAll.Elapsed.TotalMinutes:F1}min 基线(第10次)={baseline / 1048576.0:F1}MB 结束={end / 1048576.0:F1}MB 峰值={peak / 1048576.0:F1}MB 增长={growth:F1}MB 结论={(growth < 50 ? "通过" : "未通过")}";
        File.WriteAllText(Path.Combine(outDir, $"stress-{model.Id}.txt"), summary + "\n");
        Console.WriteLine(summary);
        return growth < 50 ? 0 : 3;
    }
}

/// <summary>
/// 边说边识别对比：每条语料分别用整段识别和边说边识别（按真实时间逐步送入音频，模拟正在说话），
/// 比较松开到出字的时间和字错率。
/// 用法：incremental --corpus 目录 --models 目录 [--model qwen3-asr-0.6b] [--threads 2] [--category wps,gongwen] [--limit N] --out 结果.csv
/// </summary>
public static class IncrementalBench
{
    public static int Run(Dictionary<string, string> o)
    {
        var corpus = Program.Req(o, "corpus");
        var models = Program.Req(o, "models");
        var model = ModelCatalog.Find(o.GetValueOrDefault("model") ?? "qwen3-asr-0.6b")!;
        int threads = int.Parse(o.GetValueOrDefault("threads") ?? "2");
        var cats = o.TryGetValue("category", out var c) ? c.Split(',') : null;
        var items = Corpus.Load(corpus, cats).Where(i => File.Exists(i.Wav)).ToList();
        if (o.TryGetValue("limit", out var lim)) items = items.GroupBy(i => i.Category).SelectMany(g => g.Take(int.Parse(lim))).ToList();
        if (o.TryGetValue("ids", out var ids)) { var set = ids.Split(',').ToHashSet(); items = items.Where(i => set.Contains(i.Id)).ToList(); }
        var hotwords = Corpus.Hotwords(corpus);
        using var rec = RecognizerFactory.Create(model, models, threads);
        var vad = new VadSegmenter(ModelCatalog.VadPath(models));
        var pipeline = new RecognitionPipeline(rec, vad, new TextPostProcessor(new Lexicon(hotwords, Array.Empty<ReplaceRule>()), new PostProcessOptions()));
        pipeline.UseRunningContext = (o.GetValueOrDefault("running-context") ?? "off") == "on";
        rec.Recognize(new float[32000], Array.Empty<string>());

        var outPath = Program.Req(o, "out");
        using var w = new StreamWriter(outPath, false, new UTF8Encoding(true));
        w.WriteLine("category,id,audio_sec,batch_latency,inc_latency,segments_while_speaking,ref_len,err_batch,err_inc,reference,batch_text,inc_text");
        double sumB = 0, sumI = 0; int refTotal = 0, errB = 0, errI = 0, n = 0;
        foreach (var it in items)
        {
            var audio = WavFile.Read16k(it.Wav);
            // 整段识别：松开后才开始
            var t0 = Stopwatch.StartNew();
            var rb = pipeline.Process(audio);
            double latB = t0.Elapsed.TotalSeconds;

            // 边说边识别：按真实时间逐步“录到”音频
            var clock = Stopwatch.StartNew();
            bool released = false;
            float[]? Fetch(int from)
            {
                if (Volatile.Read(ref released)) return null;
                int avail = (int)Math.Min(audio.Length, clock.Elapsed.TotalSeconds * 16000);
                if (from >= avail) return Array.Empty<float>();
                return audio.AsSpan(from, avail - from).ToArray();
            }
            using var session = new IncrementalSession(pipeline, Fetch)
            {
                MinSegmentSeconds = D(o, "min-seg", 8.0),
                ShortPauseAfterSeconds = D(o, "short-after", 12.0),
                MinShortPauseSeconds = D(o, "min-pause", 0.15),
                ClausePauseSeconds = D(o, "clause-pause", 0.25),
                NaturalPauseSeconds = D(o, "natural-pause", 0.45),
            };
            session.Start();
            double speakMs = audio.Length / 16.0;
            while (clock.Elapsed.TotalMilliseconds < speakMs) Thread.Sleep(10);
            Thread.Sleep(MicrophoneTailMs);   // 与真实程序一致：松开后再录 100ms 尾音
            Volatile.Write(ref released, true);
            var t1 = Stopwatch.StartNew();
            var ri = session.Finish(audio);
            double latI = t1.Elapsed.TotalSeconds;

            var eb = ErrorRate.Compute(it.Text, rb.FinalText);
            var ei = ErrorRate.Compute(it.Text, ri.FinalText);
            refTotal += eb.ReferenceLength; errB += eb.Errors; errI += ei.Errors; sumB += latB; sumI += latI; n++;
            static string Q(string s) => "\"" + s.Replace("\"", "\"\"") + "\"";
            w.WriteLine(string.Join(",", it.Category, it.Id, (audio.Length / 16000.0).ToString("F1"), latB.ToString("F2"), latI.ToString("F2"),
                ri.ChunksWhileSpeaking, eb.ReferenceLength, eb.Errors, ei.Errors, Q(it.Text), Q(rb.FinalText), Q(ri.FinalText)));
            w.Flush();
            Console.WriteLine($"{it.Category}/{it.Id} {audio.Length / 16000.0:F1}s 整段 {latB:F2}s 边说边识别 {latI:F2}s（已识别 {ri.ChunksWhileSpeaking} 段） 错字 {eb.Errors}→{ei.Errors}");
        }
        Console.WriteLine($"合计 {n} 条：平均松开到出字 整段 {sumB / Math.Max(1, n):F2}s → 边说边识别 {sumI / Math.Max(1, n):F2}s；字错率 {errB / (double)Math.Max(1, refTotal):P2} → {errI / (double)Math.Max(1, refTotal):P2}");
        return 0;
    }

    private const int MicrophoneTailMs = 100;

    private static double D(Dictionary<string, string> o, string k, double def) =>
        o.TryGetValue(k, out var v) ? double.Parse(v, CultureInfo.InvariantCulture) : def;
}

/// <summary>
/// 上下文效果实验：每条语料分别不带上下文、带上下文识别，比较字错率和热词命中。
/// --mode running   ：本次已识别文字作为后续段的上下文（长段落）
/// --mode related   ：关掉热词，上文是一句提到本句热词的话（模拟文中已出现过这个名字）
/// --mode unrelated ：上文是另一条无关语料的原文（检查是否帮倒忙）
/// </summary>
public static class ContextBench
{
    public static int Run(Dictionary<string, string> o)
    {
        var corpus = Program.Req(o, "corpus");
        var models = Program.Req(o, "models");
        var mode = Program.Req(o, "mode");
        int threads = int.Parse(o.GetValueOrDefault("threads") ?? "2");
        var cats = o.TryGetValue("category", out var c) ? c.Split(',') : null;
        var items = Corpus.Load(corpus, cats).Where(i => File.Exists(i.Wav)).ToList();
        var allHotwords = Corpus.Hotwords(corpus);
        var hotwords = mode == "related" ? new List<string>() : allHotwords.ToList();
        using var rec = RecognizerFactory.Create(ModelCatalog.Qwen3, models, threads);
        var vad = new VadSegmenter(ModelCatalog.VadPath(models));
        var lex = new Lexicon(hotwords, Array.Empty<ReplaceRule>());
        var p = new RecognitionPipeline(rec, vad, new TextPostProcessor(lex, new PostProcessOptions()));
        using var w = new StreamWriter(Program.Req(o, "out"), false, new UTF8Encoding(true));
        w.WriteLine("category,id,ref_len,err_base,err_ctx,hot_total,hot_base,hot_ctx,context,reference,base_text,ctx_text");
        int n = 0, refT = 0, eB = 0, eC = 0, hT = 0, hB = 0, hC = 0;
        for (int k = 0; k < items.Count; k++)
        {
            var it = items[k];
            var audio = WavFile.Read16k(it.Wav);
            var hws = allHotwords.Where(h => it.Text.Contains(h)).ToList();
            string ctx = mode switch
            {
                "related" => hws.Count > 0 ? $"关于{string.Join("、", hws)}的有关情况说明如下。" : "",
                "unrelated" => items[(k + items.Count / 2) % items.Count].Text,
                _ => "",
            };
            p.UseRunningContext = false;
            var rb = p.Process(audio, default, "");
            p.UseRunningContext = mode == "running";
            var rc = p.Process(audio, default, ctx);
            var eb = ErrorRate.Compute(it.Text, rb.FinalText);
            var ec = ErrorRate.Compute(it.Text, rc.FinalText);
            int hb = hws.Count(h => rb.FinalText.Contains(h)), hc = hws.Count(h => rc.FinalText.Contains(h));
            n++; refT += eb.ReferenceLength; eB += eb.Errors; eC += ec.Errors; hT += hws.Count; hB += hb; hC += hc;
            static string Q(string s) => "\"" + s.Replace("\"", "\"\"") + "\"";
            w.WriteLine(string.Join(",", it.Category, it.Id, eb.ReferenceLength, eb.Errors, ec.Errors, hws.Count, hb, hc, Q(ctx), Q(it.Text), Q(rb.FinalText), Q(rc.FinalText)));
            w.Flush();
            Console.WriteLine($"{it.Category}/{it.Id} 错字 {eb.Errors}→{ec.Errors} 热词 {hb}/{hws.Count}→{hc}/{hws.Count}");
        }
        Console.WriteLine($"合计 {n} 条（{mode}）：字错率 {eB / (double)Math.Max(1, refT):P2} → {eC / (double)Math.Max(1, refT):P2}；热词命中 {hB}/{hT} → {hC}/{hT}");
        return 0;
    }
}

