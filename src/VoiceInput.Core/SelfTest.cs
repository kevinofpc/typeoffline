using System.Diagnostics;
using System.Text.Json;

namespace VoiceInput.Core;

/// <summary>FR-50 轻度润色性能自检结果。</summary>
public sealed class PolishTestRecord
{
    public string ModelId { get; set; } = "";
    public string FinalModelId { get; set; } = "";
    public double LoadSeconds { get; set; }
    public double Median40CharSeconds { get; set; }
    public double CombinedPeakMemoryMb { get; set; }
    public double CombinedWithPreviewPeakMemoryMb { get; set; }
    public bool Ok { get; set; }
    public string? Error { get; set; }
}

/// <summary>预览模型自检结果（FR-37）。</summary>
public sealed class PreviewTestRecord
{
    public string ModelId { get; set; } = "";
    public string FinalModelId { get; set; } = "";
    public double Rtf { get; set; }
    public double MaxUpdateMs { get; set; }
    public double CombinedPeakMemoryMb { get; set; }
    public bool Ok { get; set; }
    public string? Error { get; set; }
}

/// <summary>
/// 性能自检（FR-14、FR-37）：用内置的 10 秒测试音频，测每个已安装模型的耗时和内存。
/// 每个模型在独立子进程里测（程序自身带 --selftest-model 参数启动），这样内存数字互不干扰，测完立即释放。
/// </summary>
public static class SelfTest
{
    public const double MaxSeconds = 1.5;
    public const double MaxMemoryMb = 1536;
    public const double MaxPreviewRtf = 0.3;
    /// <summary>FR-50 40 字口述润色中位数上限（秒）。</summary>
    public const double MaxPolishSeconds = 2.0;
    /// <summary>FR-50 开启轻度润色时默认总常驻内存上限（2.0 GB）。</summary>
    public const double MaxCombinedPolishMemoryMb = 2048;
    /// <summary>FR-50 搭配快速档 ASR（SenseVoice）时的总常驻内存上限（1.5 GB）。</summary>
    public const double MaxFastAsrPolishMemoryMb = 1536;
    public const string PolishSample40Char =
        "就是说我这边觉得呢可能还是得先找一下那个资产财务部核对一下今年两金压降的数据吧";

    /// <summary>FR-50 按定稿 ASR 与润色模型档位返回叠加内存上限（快速档搭 0.5B 限 1.5GB；高精度 1.5B 或重型 ASR 限 2.0GB）。</summary>
    public static double PolishMemoryLimitMb(string? finalModelId, string? polishModelId = null)
    {
        bool isLargePolish = !string.IsNullOrEmpty(polishModelId) &&
            (PolishModelCatalog.Find(polishModelId)?.IsLargeModel == true ||
             polishModelId.Contains("1.5b", StringComparison.OrdinalIgnoreCase));
        if (isLargePolish) return MaxCombinedPolishMemoryMb;
        return string.Equals(finalModelId, ModelCatalog.SenseVoice.Id, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(finalModelId, ModelCatalog.SenseVoice2025.Id, StringComparison.OrdinalIgnoreCase)
            ? MaxFastAsrPolishMemoryMb
            : MaxCombinedPolishMemoryMb;
    }

    /// <summary>在当前进程里测一个定稿模型（子进程入口调用）。</summary>
    public static SelfTestRecord MeasureInProcess(ModelInfo model, string modelsDir, int threads, float[] testAudio)
    {
        var rec = new SelfTestRecord { ModelId = model.Id };
        try
        {
            using var sampler = new PeakMemorySampler(20);
            var sw = Stopwatch.StartNew();
            using var recognizer = RecognizerFactory.Create(model, modelsDir, threads);
            var vad = new VadSegmenter(ModelCatalog.VadPath(modelsDir));
            rec.LoadSeconds = sw.Elapsed.TotalSeconds;
            // 预热一次（首次推理有额外初始化开销，常驻程序里只发生一次）
            recognizer.Recognize(testAudio[..Math.Min(testAudio.Length, 16000 * 2)], Array.Empty<string>());
            var post = new Text.TextPostProcessor(Text.Lexicon.Empty, new Text.PostProcessOptions());
            var pipeline = new RecognitionPipeline(recognizer, vad, post);
            var times = new List<double>();
            for (int i = 0; i < 2; i++)
            {
                sw.Restart();
                var r = pipeline.Process(testAudio);
                times.Add(sw.Elapsed.TotalSeconds);
                if (r.Status == RecognitionStatus.Failed) throw new InvalidOperationException(r.Error);
            }
            rec.Seconds = times.Min();
            rec.PeakMemoryMb = sampler.PeakBytes / 1024.0 / 1024;
            rec.Ok = true;
        }
        catch (Exception e)
        {
            rec.Ok = false;
            rec.Error = e.GetType().Name + ": " + e.Message;
        }
        return rec;
    }

    /// <summary>在当前进程里测预览模型：2 线程实时率、更新间隔，以及与定稿模型同时加载后的总内存。</summary>
    public static PreviewTestRecord MeasurePreviewInProcess(ModelInfo preview, ModelInfo final, string modelsDir, int finalThreads, float[] testAudio)
    {
        var rec = new PreviewTestRecord { ModelId = preview.Id, FinalModelId = final.Id };
        try
        {
            using var sampler = new PeakMemorySampler(20);
            using var finalRec = RecognizerFactory.Create(final, modelsDir, finalThreads);
            using var p = new StreamingPreview(preview, modelsDir, 2);
            finalRec.Recognize(testAudio[..Math.Min(testAudio.Length, 32000)], Array.Empty<string>());
            p.Begin();
            var sw = Stopwatch.StartNew();
            int step = 16000 / 5; // 200ms 一块，模拟实时录音
            double maxUpdate = 0;
            for (int i = 0; i < testAudio.Length; i += step)
            {
                var t0 = sw.Elapsed.TotalMilliseconds;
                p.Accept(testAudio[i..Math.Min(testAudio.Length, i + step)]);
                maxUpdate = Math.Max(maxUpdate, sw.Elapsed.TotalMilliseconds - t0);
            }
            double elapsed = sw.Elapsed.TotalSeconds;
            p.End();
            finalRec.Recognize(testAudio, Array.Empty<string>());
            rec.Rtf = elapsed / (testAudio.Length / 16000.0);
            rec.MaxUpdateMs = maxUpdate;
            rec.CombinedPeakMemoryMb = sampler.PeakBytes / 1024.0 / 1024;
            rec.Ok = true;
        }
        catch (Exception e)
        {
            rec.Ok = false;
            rec.Error = e.GetType().Name + ": " + e.Message;
        }
        return rec;
    }

    /// <summary>
    /// FR-14 选择规则：按 modelPriority 顺序，选第一个满足“10 秒音频 ≤ 1.5 秒、内存 ≤ 1.5GB”的模型；都不满足就选最快的。
    /// </summary>
    public static string? Choose(IReadOnlyList<SelfTestRecord> results, IReadOnlyList<string> priority)
    {
        var ok = results.Where(r => r.Ok).ToList();
        if (ok.Count == 0) return null;
        foreach (var id in priority)
        {
            var r = ok.FirstOrDefault(x => string.Equals(x.ModelId, id, StringComparison.OrdinalIgnoreCase));
            if (r != null && r.Seconds <= MaxSeconds && r.PeakMemoryMb <= MaxMemoryMb) return r.ModelId;
        }
        return ok.OrderBy(r => r.Seconds).First().ModelId;
    }

    /// <summary>FR-37：实时率 &lt; 0.3 且总内存 ≤ 1.5GB 的预览模型中取最快的；都不满足返回 null（关闭预览）。</summary>
    public static string? ChoosePreview(IReadOnlyList<PreviewTestRecord> results) =>
        results.Where(r => r.Ok && r.Rtf < MaxPreviewRtf && r.CombinedPeakMemoryMb <= MaxMemoryMb)
               .OrderBy(r => r.Rtf).FirstOrDefault()?.ModelId;

    /// <summary>
    /// FR-50 在当前进程里测轻度润色模型：与定稿 ASR（以及可选实时预览模型）同时加载后的总内存峰值，以及 40 字口述润色耗时中位数。
    /// </summary>
    public static PolishTestRecord MeasurePolishInProcess(
        PolishModelInfo polish, ModelInfo final, ModelInfo? preview,
        string modelsDir, int threads, float[] testAudio, bool lookupDecoding = true)
    {
        var rec = new PolishTestRecord { ModelId = polish.Id, FinalModelId = final.Id };
        try
        {
            using var sampler = new PeakMemorySampler(20);
            using var finalRec = RecognizerFactory.Create(final, modelsDir, threads);
            var sw = Stopwatch.StartNew();
            using var polisher = new LlamaTextPolisher(polish, modelsDir, threads);
            rec.LoadSeconds = sw.Elapsed.TotalSeconds;

            // 用完整 10 秒测试音频触发定稿 ASR 真实峰值内存（避免仅 2 秒预热低估 Qwen3-ASR 真实内存）
            if (testAudio.Length > 0)
                finalRec.Recognize(testAudio, Array.Empty<string>());

            var opts = new PolishOptions { LookupDecoding = lookupDecoding, TimeoutMs = 8000 };
            // 预热一次
            var warm = polisher.Polish(PolishSample40Char, opts);
            if (!warm.Ok) throw new InvalidOperationException(warm.Error ?? "润色预热超时");

            var times = new List<double>(3);
            for (int i = 0; i < 3; i++)
            {
                var r = polisher.Polish(PolishSample40Char, opts);
                if (!r.Ok) throw new InvalidOperationException(r.Error ?? "润色超时");
                times.Add(r.ElapsedMs / 1000.0);
            }
            times.Sort();
            rec.Median40CharSeconds = times[times.Count / 2];
            rec.CombinedPeakMemoryMb = sampler.PeakBytes / 1024.0 / 1024.0;

            if (preview != null)
            {
                using var p = new StreamingPreview(preview, modelsDir, 2);
                p.Begin();
                if (testAudio.Length > 0)
                    p.Accept(testAudio[..Math.Min(testAudio.Length, 16000)]);
                p.End();
                polisher.Polish(PolishSample40Char, opts);
                rec.CombinedWithPreviewPeakMemoryMb = sampler.PeakBytes / 1024.0 / 1024.0;
            }
            else
            {
                rec.CombinedWithPreviewPeakMemoryMb = rec.CombinedPeakMemoryMb;
            }
            rec.Ok = true;
        }
        catch (Exception e)
        {
            rec.Ok = false;
            rec.Error = e.GetType().Name + ": " + e.Message;
        }
        return rec;
    }

    /// <summary>FR-50 自动降级决策结果。</summary>
    public readonly record struct PolishAutoDecision(string? FinalPreviewModelId, string? ChosenPolishModelId, bool PreviewDowngraded);

    /// <summary>
    /// FR-50 自动选型与降级规则：
    /// 1) 按默认偏好（首选 Qwen2.5-0.5B-Instruct）筛选 40 字中位数 ≤ 2.0s 的候选；
    /// 2) 若“ASR + 预览 + 润色”总内存达标，三者同开；
    /// 3) 否则若“ASR + 润色”达标，优先关闭实时预览模型以释放内存，保留轻度润色；
    /// 4) 若仍超限，自动关闭轻度润色，回退纯规则整理（保留原预览决策）。
    /// </summary>
    public static PolishAutoDecision DecidePolishAndPreview(
        string finalModelId,
        string? chosenPreview,
        IReadOnlyList<PolishTestRecord> polishResults,
        IReadOnlyList<string>? preferredOrder = null)
    {
        var order = preferredOrder ?? PolishModelCatalog.Known.Select(m => m.Id).ToList();
        int Rank(string id)
        {
            for (int i = 0; i < order.Count; i++)
                if (string.Equals(order[i], id, StringComparison.OrdinalIgnoreCase)) return i;
            return int.MaxValue;
        }

        var speedOk = polishResults
            .Where(r => r.Ok && r.Median40CharSeconds <= MaxPolishSeconds)
            .OrderBy(r => Rank(r.ModelId))
            .ThenBy(r => r.Median40CharSeconds)
            .ToList();

        if (speedOk.Count == 0)
            return new(chosenPreview, null, false);

        if (chosenPreview != null)
        {
            var withPrev = speedOk.FirstOrDefault(r =>
            {
                double limitMb = PolishMemoryLimitMb(finalModelId, r.ModelId);
                double mem = r.CombinedWithPreviewPeakMemoryMb > 0 ? r.CombinedWithPreviewPeakMemoryMb : r.CombinedPeakMemoryMb;
                return mem <= limitMb;
            });
            if (withPrev != null)
                return new(chosenPreview, withPrev.ModelId, false);
        }

        var withoutPrev = speedOk.FirstOrDefault(r => r.CombinedPeakMemoryMb <= PolishMemoryLimitMb(finalModelId, r.ModelId));
        if (withoutPrev != null)
            return new(null, withoutPrev.ModelId, chosenPreview != null);

        return new(chosenPreview, null, false);
    }

    /// <summary>启动子进程测一个模型。exe 为程序自身（或 Bench），参数约定见 SelfTestChild。</summary>
    public static T? RunChild<T>(string exe, IEnumerable<string> args, TimeSpan timeout) where T : class
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        _ = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit((int)timeout.TotalMilliseconds))
        {
            try { p.Kill(true); }
            catch (Exception ex) { Log.Debug($"SelfTest child kill cleanup: {ex.GetType().Name}"); }
            return null;
        }
        var line = stdout.Result.Split('\n').LastOrDefault(l => l.TrimStart().StartsWith("{"));
        return line == null ? null : JsonSerializer.Deserialize<T>(line, ConfigService.JsonOptions);
    }
}

/// <summary>
/// 子进程入口。用法：
///   --selftest-model &lt;modelId&gt; &lt;threads&gt; &lt;modelsDir&gt; &lt;wav&gt;
///   --selftest-preview &lt;previewId&gt; &lt;finalId&gt; &lt;threads&gt; &lt;modelsDir&gt; &lt;wav&gt;
/// 结果以一行 JSON 输出到标准输出。
/// </summary>
public static class SelfTestChild
{
    private static readonly JsonSerializerOptions CompactJson = new(ConfigService.JsonOptions) { WriteIndented = false };

    public static bool TryRun(string[] args, out int exitCode)
    {
        exitCode = 0;
        if (args.Length >= 5 && args[0] == "--selftest-model")
        {
            var m = ModelCatalog.Find(args[1]);
            var rec = m == null ? new SelfTestRecord { ModelId = args[1], Error = "未知模型" }
                : SelfTest.MeasureInProcess(m, args[3], int.Parse(args[2]), WavFile.Read16k(args[4]));
            Console.WriteLine(JsonSerializer.Serialize(rec, CompactJson));
            exitCode = rec.Ok ? 0 : 1;
            return true;
        }
        if (args.Length >= 6 && args[0] == "--selftest-preview")
        {
            var pm = ModelCatalog.Find(args[1]);
            var fm = ModelCatalog.Find(args[2]);
            var rec = pm == null || fm == null ? new PreviewTestRecord { ModelId = args[1], Error = "未知模型" }
                : SelfTest.MeasurePreviewInProcess(pm, fm, args[4], int.Parse(args[3]), WavFile.Read16k(args[5]));
            Console.WriteLine(JsonSerializer.Serialize(rec, CompactJson));
            exitCode = rec.Ok ? 0 : 1;
            return true;
        }
        if (args.Length >= 7 && args[0] == "--selftest-polish")
        {
            var pm = PolishModelCatalog.Resolve(args[5], args[1]);
            var fm = ModelCatalog.Find(args[2]);
            var pvm = args[3] == "none" ? null : ModelCatalog.Find(args[3]);
            bool lookup = args.Length < 8 || !string.Equals(args[7], "off", StringComparison.OrdinalIgnoreCase);
            var rec = pm == null || fm == null ? new PolishTestRecord { ModelId = args[1], FinalModelId = args[2], Error = "未知模型" }
                : SelfTest.MeasurePolishInProcess(pm, fm, pvm, args[5], int.Parse(args[4]), WavFile.Read16k(args[6]), lookup);
            Console.WriteLine(JsonSerializer.Serialize(rec, CompactJson));
            exitCode = rec.Ok ? 0 : 1;
            return true;
        }
        return false;
    }
}
