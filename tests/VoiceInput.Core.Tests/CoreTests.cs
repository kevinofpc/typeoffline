using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using VoiceInput.Core;
using VoiceInput.Text;
using Xunit;

namespace VoiceInput.Core.Tests;

/// <summary>测试环境：模型目录取 OVI_MODELS_DIR，否则向上查找仓库的 models/。</summary>
public static class TestEnv
{
    public static string? ModelsDir { get; } = Find();

    private static string? Find()
    {
        var env = Environment.GetEnvironmentVariable("OVI_MODELS_DIR");
        if (!string.IsNullOrEmpty(env) && Directory.Exists(env)) return env;
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null)
        {
            var m = Path.Combine(d.FullName, "models");
            if (File.Exists(Path.Combine(m, ModelCatalog.VadFile))) return m;
            d = d.Parent;
        }
        return null;
    }

    public static bool Has(ModelInfo m) => ModelsDir != null && m.IsInstalled(ModelsDir);
    /// <summary>测试语料目录：环境变量 OVI_CORPUS_DIR，或从程序目录往上找 corpus 文件夹。</summary>
    public static string? CorpusDir { get; } = FindCorpus();

    private static string? FindCorpus()
    {
        var env = Environment.GetEnvironmentVariable("OVI_CORPUS_DIR");
        if (!string.IsNullOrEmpty(env) && Directory.Exists(env)) return env;
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
        {
            var c = Path.Combine(d.FullName, "corpus");
            if (File.Exists(Path.Combine(c, "hotwords.txt"))) return c;
        }
        return null;
    }

    public static bool HasVad => ModelsDir != null && File.Exists(ModelCatalog.VadPath(ModelsDir));

    public static string TempDir()
    {
        var d = Path.Combine(Path.GetTempPath(), "ovi-test-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(d);
        return d;
    }

    /// <summary>模型自带的测试音频与参考文本。</summary>
    public static IEnumerable<(string Wav, string Reference)> TestWavs()
    {
        if (ModelsDir == null) yield break;
        var z = Path.Combine(ModelsDir, ModelCatalog.ZipformerCtc.DirName, "test_wavs");
        var s = Path.Combine(ModelsDir, ModelCatalog.SenseVoice.DirName, "test_wavs");
        var q = Path.Combine(ModelsDir, ModelCatalog.Qwen3.DirName, "test_wavs");
        var list = new List<(string, string)>
        {
            (Path.Combine(z, "0.wav"), "对我做了介绍啊那么我想说的是呢大家如果对我的研究感兴趣呢"),
            (Path.Combine(z, "1.wav"), "重点呢想谈三个问题首先呢就是这一轮全球金融动荡的表现"),
            (Path.Combine(s, "zh.wav"), "开放时间早上九点至下午五点"),
        };
        foreach (var (w, r) in list) if (File.Exists(w)) yield return (w, r);
    }
}

/// <summary>计数用的假识别器。</summary>
public sealed class FakeRecognizer : IRecognizer
{
    public int Calls;
    public List<int> ChunkLengths = new();
    public Func<float[], string> Impl = a => "测试";
    public ModelInfo Model => ModelCatalog.Qwen3;
    public int NumThreads => 1;
    public bool SupportsHotwords => true;
    public IReadOnlyList<string>? LastHotwords;
    public bool SupportsContext { get; set; }
    public List<string> Contexts = new();
    public string Recognize(float[] samples16k, IReadOnlyList<string> hotwords, string context)
    {
        Contexts.Add(context);
        return Recognize(samples16k, hotwords);
    }
    public string Recognize(float[] samples16k, IReadOnlyList<string> hotwords)
    {
        Calls++;
        ChunkLengths.Add(samples16k.Length);
        LastHotwords = hotwords;
        return Impl(samples16k);
    }
    public void Dispose() { }
}

public class RecognizerSmokeTests
{
    // 9.1 识别冒烟：用模型自带的 test_wavs 跑每个已实现的识别器，输出非空且与参考文本字错率 < 15%
    [Trait("Category", "SlowModel")]
    [Theory]
    [InlineData("qwen3-asr-0.6b")]
    [InlineData("sensevoice-small")]
    [InlineData("zipformer-ctc-zh")]
    public void FR09_Smoke_TestWavs(string modelId)
    {
        var m = ModelCatalog.Find(modelId)!;
        if (!TestEnv.Has(m)) { Console.WriteLine($"      未执行：模型 {modelId} 未安装"); return; }
        using var r = RecognizerFactory.Create(m, TestEnv.ModelsDir!, 2);
        int n = 0;
        foreach (var (wav, reference) in TestEnv.TestWavs())
        {
            var text = r.Recognize(WavFile.Read16k(wav), Array.Empty<string>());
            Assert.True(text.Length > 0, "输出为空: " + wav);
            var cer = ErrorRate.Compute(reference, text).Rate;
            Assert.True(cer < 0.15, $"{modelId} {Path.GetFileName(wav)} CER={cer:P1} text={text}");
            n++;
        }
        Assert.True(n >= 2);
    }

    [Fact] // FR-22 Qwen3 热词格式：英文逗号分隔
    public void FR22_Qwen3HotwordsFormat()
    {
        Assert.Equal("覃海鸥,泛微 OA,两金压降", Qwen3AsrRecognizer.FormatHotwords(new[] { "覃海鸥", "泛微 OA", " 两金压降 " }));
        Assert.Equal("a b", Qwen3AsrRecognizer.FormatHotwords(new[] { "a,b" }));
        Assert.Equal("", Qwen3AsrRecognizer.FormatHotwords(Array.Empty<string>()));
        var many = Enumerable.Range(0, 1000).Select(i => "热词" + i).ToArray();
        Assert.True(Qwen3AsrRecognizer.FormatHotwords(many).Length <= Qwen3AsrRecognizer.MaxHotwordsChars);
    }

    [Trait("Category", "SlowModel")]
    [Fact] // FR-22 Qwen3 传入热词后能认对（模型热词 + 拼音替换）
    public void FR22_Qwen3_HotwordsAccepted()
    {
        if (!TestEnv.Has(ModelCatalog.Qwen3)) { Console.WriteLine("      未执行：Qwen3 未安装"); return; }
        using var r = RecognizerFactory.Create(ModelCatalog.Qwen3, TestEnv.ModelsDir!, 2);
        var wav = TestEnv.TestWavs().First().Wav;
        var a = WavFile.Read16k(wav);
        var text = r.Recognize(a, new[] { "覃海鸥", "泛微 OA" });
        Assert.True(text.Length > 0);
    }
}

public class PipelineTests
{
    private static TextPostProcessor Post() => new(Lexicon.Empty, new PostProcessOptions());

    [Trait("Category", "SlowModel")]
    [Fact] // FR-07 纯静音输入不触发识别
    public void FR07_SilenceDoesNotCallRecognizer()
    {
        if (!TestEnv.HasVad) { Console.WriteLine("      未执行：缺少 VAD 模型"); return; }
        var fake = new FakeRecognizer();
        var p = new RecognitionPipeline(fake, new VadSegmenter(ModelCatalog.VadPath(TestEnv.ModelsDir!)), Post());
        var rnd = new Random(1);
        var noise = Enumerable.Range(0, 16000 * 3).Select(_ => (float)(rnd.NextDouble() - 0.5) * 0.002f).ToArray();
        foreach (var audio in new[] { AudioUtil.Silence(3), noise, new float[100] })
        {
            var r = p.Process(audio);
            Assert.Equal(RecognitionStatus.NoSpeech, r.Status);
        }
        Assert.Equal(0, fake.Calls);
    }

    [Trait("Category", "SlowModel")]
    [Fact] // FR-10 长音频分段：每段 ≤ 20 秒，60 秒以上的连续口述不丢结尾
    public void FR10_LongAudio_ChunksAtMost20s()
    {
        if (!TestEnv.HasVad || !TestEnv.TestWavs().Any()) { Console.WriteLine("      未执行：缺少 VAD 模型或测试音频"); return; }
        var wavs = TestEnv.TestWavs().Select(t => WavFile.Read16k(t.Wav)).ToList();
        var parts = new List<float[]>();
        double total = 0;
        while (total < 65) { foreach (var w in wavs) { parts.Add(w); parts.Add(AudioUtil.Silence(0.4)); total += w.Length / 16000.0 + 0.4; } }
        var audio = AudioUtil.Concat(parts);
        var fake = new FakeRecognizer();
        int idx = 0;
        fake.Impl = a => "段" + (++idx);
        var p = new RecognitionPipeline(fake, new VadSegmenter(ModelCatalog.VadPath(TestEnv.ModelsDir!)), Post());
        var r = p.Process(audio);
        Assert.Equal(RecognitionStatus.Ok, r.Status);
        Assert.True(fake.Calls >= 4, "段数 " + fake.Calls);
        Assert.True(fake.ChunkLengths.All(l => l <= 20 * 16000), "存在超过 20 秒的段");
        // 覆盖了全部语音：最后一段的结束接近音频结尾
        Assert.True(r.SpeechSeconds > total * 0.8, $"语音覆盖 {r.SpeechSeconds:F1}s / {total:F1}s");
        Assert.Contains("段" + fake.Calls, r.FinalText);
    }

    [Trait("Category", "SlowModel")]
    [Fact] // FR-10 真实模型：60 秒连续口述不丢结尾
    public void FR10_LongAudio_RealModel_KeepsEnding()
    {
        var m = TestEnv.Has(ModelCatalog.Qwen3) ? ModelCatalog.Qwen3 : TestEnv.Has(ModelCatalog.SenseVoice) ? ModelCatalog.SenseVoice : null;
        if (m == null || !TestEnv.HasVad) { Console.WriteLine("      未执行：模型未安装"); return; }
        var list = TestEnv.TestWavs().ToList();
        var parts = new List<float[]>();
        double total = 0;
        while (total < 60) { foreach (var (w, _) in list.Take(2)) { var a = WavFile.Read16k(w); parts.Add(a); parts.Add(AudioUtil.Silence(0.15)); total += a.Length / 16000.0 + 0.15; } }
        // 结尾放一句特征明显的话
        var (lastWav, _) = list.Last();
        parts.Add(WavFile.Read16k(lastWav));
        var audio = AudioUtil.Concat(parts);
        using var rec = RecognizerFactory.Create(m, TestEnv.ModelsDir!, 2);
        var p = new RecognitionPipeline(rec, new VadSegmenter(ModelCatalog.VadPath(TestEnv.ModelsDir!)), Post());
        var r = p.Process(audio);
        Assert.Equal(RecognitionStatus.Ok, r.Status);
        Assert.True(r.AudioSeconds >= 60);
        var tail = r.RawText.Length > 30 ? r.RawText[^30..] : r.RawText;
        Assert.True(tail.Contains("下午") || tail.Contains("五点") || tail.Contains("5点"), "结尾丢失: …" + tail);
    }

    [Fact] // FR-09 识别器只建一次，每次识别新建 stream；多段按顺序拼接
    public void FR09_JoinSegments()
    {
        Assert.Equal("你好，世界", RecognitionPipeline.JoinSegments(new[] { "你好", "世界" }));
        Assert.Equal("你好。世界", RecognitionPipeline.JoinSegments(new[] { "你好。", "世界" }));
        Assert.Equal("OK Google", RecognitionPipeline.JoinSegments(new[] { "OK", "Google" }));
    }

    [Trait("Category", "SlowModel")]
    [Fact] // FR-22 支持热词的模型收到合并后的热词（企业在前）
    public void FR22_PipelinePassesHotwords()
    {
        if (!TestEnv.HasVad || !TestEnv.TestWavs().Any()) { Console.WriteLine("      未执行"); return; }
        var fake = new FakeRecognizer();
        var lex = Lexicon.Merge(new[] { "企业词" }, Array.Empty<ReplaceRule>(), new[] { "个人词" }, Array.Empty<ReplaceRule>());
        var p = new RecognitionPipeline(fake, new VadSegmenter(ModelCatalog.VadPath(TestEnv.ModelsDir!)), new TextPostProcessor(lex, new PostProcessOptions()));
        p.Process(WavFile.Read16k(TestEnv.TestWavs().First().Wav));
        Assert.Equal(new[] { "企业词", "个人词" }, fake.LastHotwords!.ToArray());
    }
}

public class ConfigTests
{
    [Fact] // 9.1 配置：策略 > 用户设置 > 默认值
    public void FR38_MergePriority()
    {
        var user = new AppConfig { Hotkey = "F9", Model = "sensevoice-small", HistoryEnabled = true, CleanupLevel = "concise" };
        var policy = new PolicyConfig
        {
            Locked = new() { "model", "hotkey" },
            Values = (System.Text.Json.Nodes.JsonObject)System.Text.Json.Nodes.JsonNode.Parse("{\"model\":\"qwen3-asr-0.6b\",\"hotkey\":\"RightCtrl\"}")!,
        };
        var eff = ConfigService.Merge(user, policy);
        Assert.Equal("qwen3-asr-0.6b", eff.Model);   // 策略
        Assert.Equal("RightCtrl", eff.Hotkey);       // 策略
        Assert.True(eff.HistoryEnabled);             // 用户
        Assert.Equal("concise", eff.CleanupLevel);   // 用户
        Assert.Equal("clipboard", eff.InsertMethod); // 默认
    }

    [Fact] // 9.1 配置文件损坏时回退默认值并写日志
    public void FR38_CorruptConfigFallsBack()
    {
        var dir = TestEnv.TempDir();
        Log.Init(Path.Combine(dir, "logs"));
        var paths = new AppPaths(dataRoot: dir);
        Directory.CreateDirectory(paths.RoamingDir);
        File.WriteAllText(paths.ConfigFile, "{ this is not json");
        var svc = new ConfigService(paths);
        svc.Load();
        Assert.Equal("F1", svc.Effective.Hotkey);
        Assert.Equal("RightCtrl", svc.Effective.ToggleHotkey);
        Assert.Contains("用户配置损坏", Log.ReadAllForTest());
    }

    [Fact] // 附录 B：缺字段或单个字段非法时只回退该字段
    public void FR38_PartialAndInvalidFields()
    {
        var dir = TestEnv.TempDir();
        Log.Init(Path.Combine(dir, "logs"));
        var paths = new AppPaths(dataRoot: dir);
        Directory.CreateDirectory(paths.RoamingDir);
        File.WriteAllText(paths.ConfigFile, "{\"hotkey\":\"F8\",\"numThreads\":\"abc\",\"cleanupLevel\":\"weird\",\"fuzzyThreshold\":0.9}");
        var svc = new ConfigService(paths);
        svc.Load();
        Assert.Equal("F8", svc.Effective.Hotkey);
        Assert.Equal(0, svc.Effective.NumThreads);
        Assert.Equal("standard", svc.Effective.CleanupLevel);
        Assert.Equal(0.9, svc.Effective.FuzzyThreshold, 6);
        Assert.Contains("numThreads", Log.ReadAllForTest());
    }

    [Fact] // 附录 B.3 示例文件可以被正确读取
    public void AppendixB3_SampleConfigParses()
    {
        var json = """
        {
          "hotkey": "RightCtrl", "microphone": "default", "model": "auto",
          "modelPriority": ["qwen3-asr-0.6b", "sensevoice-small", "zipformer-ctc-zh"],
          "numThreads": 4, "cleanupLevel": "standard", "convertNumbers": true,
          "spaceBetweenCjkAndLatin": false, "removeTrailingPeriod": false, "insertMethod": "clipboard",
          "insertMethodByProcess": { "example-oa-client.exe": "typing" },
          "fuzzyThreshold": 0.85, "keepMicOpen": false, "previewEnabled": "auto",
          "polishEnabled": "auto", "polishModel": "auto", "polishShortTextThreshold": 12,
          "polishTimeoutMs": 4000, "polishLookupDecoding": true,
          "historyEnabled": false, "startWithWindows": true
        }
        """;
        var c = ConfigService.FromJsonLenient((System.Text.Json.Nodes.JsonObject)System.Text.Json.Nodes.JsonNode.Parse(json)!);
        Assert.Equal(4, c.NumThreads);
        Assert.Equal("auto", c.PolishEnabled);
        Assert.Equal("auto", c.PolishModel);
        Assert.Equal(12, c.PolishShortTextThreshold);
        Assert.Equal(4000, c.PolishTimeoutMs);
        Assert.True(c.PolishLookupDecoding);
        Assert.Equal("typing", c.InsertMethodFor("EXAMPLE-OA-CLIENT.exe"));
        Assert.Equal("typing", c.InsertMethodFor("example-oa-client"));
        Assert.Equal("clipboard", c.InsertMethodFor("notepad.exe"));
    }

    [Fact] // 附录 B.4 策略文件；保存时被锁定字段不被用户值覆盖
    public void FR38_PolicyFileAndLockedSave()
    {
        var dir = TestEnv.TempDir();
        var paths = new AppPaths(dataRoot: dir);
        Directory.CreateDirectory(paths.MachineDir);
        File.WriteAllText(paths.PolicyFile, """
        {
          "locked": ["model", "hotkey", "historyEnabled"],
          "values": { "model": "qwen3-asr-0.6b", "hotkey": "RightCtrl", "historyEnabled": false },
          "enterpriseLexiconPath": "\\\\fileserver\\voice\\hotwords.txt",
          "enterpriseRulesPath": "\\\\fileserver\\voice\\rules.txt",
          "lexiconSyncMinutes": 10
        }
        """);
        var svc = new ConfigService(paths);
        svc.Load();
        Assert.True(svc.IsLocked("hotkey"));
        Assert.True(svc.IsLocked("HistoryEnabled"));
        Assert.False(svc.IsLocked("cleanupLevel"));
        Assert.Equal(@"\\fileserver\voice\hotwords.txt", svc.Policy.EnterpriseLexiconPath);
        svc.Update(c => { c.Hotkey = "F2"; c.CleanupLevel = "raw"; c.HistoryEnabled = true; });
        Assert.Equal("RightCtrl", svc.Effective.Hotkey);
        Assert.False(svc.Effective.HistoryEnabled);
        Assert.Equal("raw", svc.Effective.CleanupLevel);
        var saved = File.ReadAllText(paths.ConfigFile);
        Assert.DoesNotContain("F2", saved);
    }

    [Fact] // FR-12 默认线程数 = min(物理核心数, 4)
    public void FR12_DefaultThreads()
    {
        var c = new AppConfig();
        Assert.Equal(Math.Max(1, Math.Min(Hardware.PhysicalCores, 4)), c.EffectiveThreads);
        c.NumThreads = 2;
        Assert.Equal(Math.Min(2, Environment.ProcessorCount), c.EffectiveThreads);
    }
}

public class SelfTestTests
{
    private static SelfTestRecord R(string id, double s, double mb, bool ok = true) => new() { ModelId = id, Seconds = s, PeakMemoryMb = mb, Ok = ok };

    [Fact] // FR-14 按 modelPriority 选第一个满足条件的
    public void FR14_ChooseByPriority()
    {
        var pri = new[] { "qwen3-asr-0.6b", "sensevoice-small", "zipformer-ctc-zh" };
        Assert.Equal("qwen3-asr-0.6b", SelfTest.Choose(new[] { R("qwen3-asr-0.6b", 1.2, 1200), R("sensevoice-small", 0.3, 400) }, pri));
        Assert.Equal("sensevoice-small", SelfTest.Choose(new[] { R("qwen3-asr-0.6b", 2.2, 1200), R("sensevoice-small", 0.3, 400) }, pri));
        Assert.Equal("sensevoice-small", SelfTest.Choose(new[] { R("qwen3-asr-0.6b", 1.0, 1700), R("sensevoice-small", 0.3, 400) }, pri));
    }

    [Fact] // FR-14 都不满足就选最快的
    public void FR14_NoneQualified_PickFastest()
    {
        var pri = new[] { "qwen3-asr-0.6b", "zipformer-ctc-zh" };
        Assert.Equal("zipformer-ctc-zh", SelfTest.Choose(new[] { R("qwen3-asr-0.6b", 4.0, 1200), R("zipformer-ctc-zh", 1.8, 800) }, pri));
        Assert.Null(SelfTest.Choose(new[] { R("qwen3-asr-0.6b", 0, 0, ok: false) }, pri));
    }

    [Fact] // FR-37 预览：实时率 < 0.3 且总内存 ≤ 1.5GB，否则关闭
    public void FR37_ChoosePreview()
    {
        Assert.Equal("a", SelfTest.ChoosePreview(new[] { new PreviewTestRecord { ModelId = "a", Rtf = 0.2, CombinedPeakMemoryMb = 1400, Ok = true } }));
        Assert.Null(SelfTest.ChoosePreview(new[] { new PreviewTestRecord { ModelId = "a", Rtf = 0.35, CombinedPeakMemoryMb = 1000, Ok = true } }));
        Assert.Null(SelfTest.ChoosePreview(new[] { new PreviewTestRecord { ModelId = "a", Rtf = 0.1, CombinedPeakMemoryMb = 1600, Ok = true } }));
    }
}

public class LexiconServiceTests
{
    [Fact] // FR-25 词库文件变化后 5 秒内自动重新加载
    public void FR25_ReloadWithin5Seconds()
    {
        var dir = TestEnv.TempDir();
        var paths = new AppPaths(dataRoot: dir);
        using var svc = new LexiconService(paths, () => new PolicyConfig()) { PollIntervalMs = 1000 };
        svc.Start();
        using var changed = new ManualResetEventSlim();
        svc.Changed += lex => { if (lex.Hotwords.Contains("覃海鸥")) changed.Set(); };
        var sw = System.Diagnostics.Stopwatch.StartNew();
        File.AppendAllText(paths.PersonalHotwordsFile, "覃海鸥\n");
        Assert.True(changed.Wait(5000), "5 秒内没有重新加载");
        Console.WriteLine($"      重新加载用时 {sw.ElapsedMilliseconds} ms");
    }

    [Fact] // FR-39 企业词库同步：有变化就复制到本地缓存；路径不可达时继续用缓存
    public void FR39_EnterpriseSync()
    {
        var dir = TestEnv.TempDir();
        var share = Path.Combine(dir, "share");
        Directory.CreateDirectory(share);
        var src = Path.Combine(share, "hotwords.txt");
        File.WriteAllText(src, "企业热词甲\n");
        var policy = new PolicyConfig { EnterpriseLexiconPath = src };
        var paths = new AppPaths(dataRoot: dir);
        using var svc = new LexiconService(paths, () => policy);
        svc.Start();
        Assert.Contains("企业热词甲", svc.Current.Hotwords);
        Assert.Contains("企业热词甲", svc.EnterpriseHotwords);

        File.WriteAllText(src, "企业热词乙\n");
        File.SetLastWriteTimeUtc(src, DateTime.UtcNow.AddMinutes(1));
        Assert.True(svc.SyncEnterprise());
        svc.Reload();
        Assert.Contains("企业热词乙", svc.Current.Hotwords);

        // 共享路径不可达：继续用缓存，不抛异常
        policy.EnterpriseLexiconPath = Path.Combine(dir, "not-exist", "hotwords.txt");
        Assert.False(svc.SyncEnterprise());
        svc.Reload();
        Assert.Contains("企业热词乙", svc.Current.Hotwords);
    }

    [Fact] // FR-24 纠错加热词：写入个人词库并立即生效
    public void FR24_AddPersonalHotword()
    {
        var dir = TestEnv.TempDir();
        var paths = new AppPaths(dataRoot: dir);
        using var svc = new LexiconService(paths, () => new PolicyConfig());
        svc.Start();
        svc.AddPersonalHotword("覃海鸥");
        svc.AddPersonalHotword("覃海鸥");
        Assert.Contains("覃海鸥", svc.Current.Hotwords);
        Assert.Equal(1, Lexicon.ParseHotwords(File.ReadAllText(paths.PersonalHotwordsFile)).Count(w => w == "覃海鸥"));
    }

    [Fact] // v1.3.0 随包内置默认词库：优先级 企业 > 个人 > 内置默认，且删除内置文件后自动停用
    public void BuiltinDefaultLexicon_PriorityAndMerge()
    {
        var dir = TestEnv.TempDir();
        var appDir = Path.Combine(dir, "app");
        Directory.CreateDirectory(Path.Combine(appDir, "lexicon"));
        File.WriteAllText(Path.Combine(appDir, "lexicon", "default_hotwords.txt"), "# 内置\n银企直联\n拨备覆盖率\n共享词\n");
        File.WriteAllText(Path.Combine(appDir, "lexicon", "default_rules.txt"), "甲 = 内置甲\n乙 = 内置乙\n");

        var share = Path.Combine(dir, "share");
        Directory.CreateDirectory(share);
        var entHw = Path.Combine(share, "hotwords.txt");
        var entRules = Path.Combine(share, "rules.txt");
        File.WriteAllText(entHw, "企业专属词\n共享词\n");
        File.WriteAllText(entRules, "甲 = 企业甲\n");

        var policy = new PolicyConfig { EnterpriseLexiconPath = entHw, EnterpriseRulesPath = entRules };
        var paths = new AppPaths(dataRoot: dir, appDir: appDir);
        using var svc = new LexiconService(paths, () => policy);
        svc.Start();
        svc.SavePersonal("个人专属词\n拨备覆盖率\n", "甲 = 个人甲\n乙 = 个人乙\n");

        Assert.Equal(3, svc.BuiltinHotwords.Count);
        Assert.Equal(new[] { "企业专属词", "共享词", "个人专属词", "拨备覆盖率", "银企直联" }, svc.Current.Hotwords);
        Assert.Equal("企业甲", svc.Current.Rules.Single(r => r.From == "甲").To);
        Assert.Equal("个人乙", svc.Current.Rules.Single(r => r.From == "乙").To);

        // 管理员或用户删除内置默认文件后重载即停用
        File.Delete(paths.BuiltinHotwordsFile);
        svc.Reload();
        Assert.Empty(svc.BuiltinHotwords);
        Assert.False(svc.Current.Hotwords.Contains("银企直联"));
        Assert.Contains("个人专属词", svc.Current.Hotwords);
    }

    [Fact] // R-02 / v1.9.0 双模式快捷键校验：默认长按 F1 + 免按右 Ctrl；禁止冲突；禁止全空
    public void R02_DualModeConfig_ValidatesHoldAndToggleHotkeys()
    {
        var def = new AppConfig();
        Assert.Equal("F1", def.Hotkey);
        Assert.Equal("RightCtrl", def.ToggleHotkey);
        Assert.True(def.DoubleTapForToggle);
        Assert.True(def.LocalLearningEnabled);
        Assert.True(def.BuiltinLexiconEnabled);
        Assert.True(def.DynamicCandidateInjection);

        var conflict = new AppConfig { Hotkey = "RightCtrl", ToggleHotkey = "RightCtrl" };
        ConfigService.Validate(conflict);
        Assert.Equal("RightCtrl", conflict.Hotkey);
        Assert.Equal("", conflict.ToggleHotkey);

        var bothEmpty = new AppConfig { Hotkey = "", ToggleHotkey = "" };
        ConfigService.Validate(bothEmpty);
        Assert.Equal("F1", bothEmpty.Hotkey);

        var onlyToggle = new AppConfig { Hotkey = "", ToggleHotkey = "RightAlt" };
        ConfigService.Validate(onlyToggle);
        Assert.Equal("", onlyToggle.Hotkey);
        Assert.Equal("RightAlt", onlyToggle.ToggleHotkey);
    }

    [Fact] // R-04 本地个人专词记忆：2 次自动晋升、改错 1 次即晋升、关闭即物理删除文件（HC-4）
    public void R04_LearnedLexiconService_LifecycleAndPrivacyDelete()
    {
        var dir = TestEnv.TempDir();
        var file = Path.Combine(dir, "learned_lexicon.json");
        var svc = new LearnedLexiconService(file);
        svc.SetEnabled(true);

        // 第 1 次出现仅计数，尚未晋升
        svc.ObserveFinalText("请登录司库国资监管平台核对数据。");
        Assert.False(svc.ActiveTerms.Contains("司库国资监管平台"));
        Assert.True(File.Exists(file));

        // 第 2 次出现自动晋升：长词进 ActiveSafeHotwords，2 字词只进 ActiveTerms 不污染无上下文热词
        svc.ObserveFinalText("下午继续使用司库国资监管平台。");
        Assert.Contains("司库国资监管平台", svc.ActiveTerms);
        Assert.Contains("司库国资监管平台", svc.ActiveSafeHotwords);

        // 用户改错 1 次立即晋升（含 2 字专词“司库”）
        svc.RecordCorrection("司库");
        Assert.Contains("司库", svc.ActiveTerms);
        Assert.False(svc.ActiveSafeHotwords.Contains("司库"));

        // 重启重新加载持久化
        var reloaded = new LearnedLexiconService(file);
        reloaded.SetEnabled(true);
        Assert.Contains("司库", reloaded.ActiveTerms);
        Assert.Contains("司库国资监管平台", reloaded.ActiveTerms);

        // 关闭开关立即物理删除学习文件（HC-4）
        reloaded.SetEnabled(false);
        Assert.Empty(reloaded.ActiveTerms);
        Assert.False(File.Exists(file));
    }

    [Fact] // P1-1 对抗测试：12 柱声波包络抗 NaN/Infinity/负数/爆音输入与自然中心包络
    public void P1_1_Adversarial_WaveformEnvelopeSanitizesExtremeInputs()
    {
        var env = new WaveformEnvelope();
        float[] hostile = { float.NaN, float.PositiveInfinity, float.NegativeInfinity, -100f, -0.001f, 0f, 1e-10f, 0.25f, 9999f, float.NaN };
        for (int iter = 0; iter < 500; iter++)
        {
            var hs = env.NextHeights(hostile[iter % hostile.Length], minHeight: 4, maxHeight: 22);
            Assert.Equal(WaveformEnvelope.BarCount, hs.Length);
            foreach (var h in hs)
            {
                Assert.True(double.IsFinite(h), $"出现非有限高度: {h}");
                Assert.True(h >= 4.0 && h <= 22.0, $"高度越界: {h}");
            }
        }

        // 非法 min/max 参数也不抛异常
        var safeBadRange = env.NextHeights(0.1f, minHeight: double.NaN, maxHeight: -10);
        Assert.Equal(WaveformEnvelope.BarCount, safeBadRange.Length);
        foreach (var h in safeBadRange) Assert.True(double.IsFinite(h) && h >= 1.0);

        // 有效人声高度显著大于静默且中心柱高于边缘柱
        env.Reset();
        double[] silent = env.NextHeights(0f, 4, 22);
        double[] loud = Array.Empty<double>();
        for (int i = 0; i < 8; i++) loud = env.NextHeights(0.25f, 4, 22);
        Assert.True(loud[5] > silent[5] + 6.0, $"中心柱未明显起跳: silent={silent[5]:F1} loud={loud[5]:F1}");
        Assert.True(loud[5] > loud[0], $"中心柱应高于边缘柱: center={loud[5]:F1} edge={loud[0]:F1}");
    }

    [Fact] // P1-1 对抗测试：多显示器负坐标、4K 高分屏边缘翻转、最小化垃圾光标与超大窗口安全钳位
    public void P1_1_Adversarial_FloatPositionerMultiMonitorAndDpiClamping()
    {
        // 1) 左侧副屏负坐标（-1920..0, 0..1080）+ 光标贴底角 → 必须翻到光标上方并严守负坐标工作区
        var leftMon = new IntRect(-1920, 0, 0, 1080);
        var (x1, y1, used1) = FloatPositioner.Compute(new CaretAnchor(-1918, 1068, 22), leftMon, 260, 48);
        Assert.True(used1);
        Assert.True(x1 >= leftMon.Left + FloatPositioner.EdgePaddingPx && x1 + 260 <= leftMon.Right - FloatPositioner.EdgePaddingPx, $"x1={x1}");
        Assert.True(y1 >= leftMon.Top + FloatPositioner.EdgePaddingPx && y1 + 48 <= 1068, $"贴底应上翻: y1={y1}");

        // 2) 4K 200% 屏最右边缘光标 → 自动左移钳位不溢出
        var uhd = new IntRect(0, 0, 3840, 2100);
        var (x2, y2, used2) = FloatPositioner.Compute(new CaretAnchor(3835, 500, 32), uhd, 320, 60);
        Assert.True(used2);
        Assert.True(x2 + 320 <= uhd.Right - FloatPositioner.EdgePaddingPx, $"x2={x2}");

        // 3) 最小化窗口垃圾光标坐标 (-32000, -32000) → 拒绝光标，回退底部居中
        var fhd = new IntRect(0, 0, 1920, 1040);
        var (x3, y3, used3) = FloatPositioner.Compute(new CaretAnchor(-32000, -32000, 16), fhd, 240, 46);
        Assert.False(used3);
        Assert.Equal((1920 - 240) / 2, x3);
        Assert.Equal(1040 - 46 - FloatPositioner.BottomMarginPx, y3);

        // 4) 窗口尺寸大于极小工作区 → 不抛 ArgumentException，固定左上角
        var tiny = new IntRect(100, 50, 200, 90);
        var (x4, y4, _) = FloatPositioner.Compute(null, tiny, 500, 200);
        Assert.Equal(100, x4);
        Assert.Equal(50, y4);

        // 5) 锁定锚点后预览文字变长变高 → 仍被重新钳位在屏幕工作区内
        var (x5, y5, used5) = FloatPositioner.Compute(null, fhd, 520, 180, lockedAnchor: (1700, 950));
        Assert.True(used5);
        Assert.True(x5 + 520 <= fhd.Right - FloatPositioner.EdgePaddingPx);
        Assert.True(y5 + 180 <= fhd.Bottom - FloatPositioner.EdgePaddingPx);
    }

    [Fact] // P1-3 对抗测试：零分配环形预缓冲多次绕回、单次超容量爆冲、边界写入与 HC-4 内存物理擦零
    public void P1_3_Adversarial_AudioPreRollRingWrapOverflowAndZeroWipe()
    {
        var ring = new AudioPreRollRing(sampleRate: 16000, preRollMs: 300);
        Assert.Equal(4800, ring.Capacity);

        // 1) 空写入不改变状态
        ring.Write(ReadOnlySpan<float>.Empty);
        Assert.Equal(0, ring.Count);
        Assert.Empty(ring.DrainToArray());

        // 2) 连续写入 100 块 × 800 样本 = 80,000 样本（绕回 16+ 圈），验证导出严格等于最后 4800 个按序样本
        int seq = 0;
        var chunk = new float[800];
        for (int b = 0; b < 100; b++)
        {
            for (int i = 0; i < chunk.Length; i++) chunk[i] = seq++;
            ring.Write(chunk);
        }
        Assert.Equal(4800, ring.Count);
        Assert.Equal(300.0, ring.BufferedMs, 3);
        var drained = ring.DrainToArray();
        Assert.Equal(4800, drained.Length);
        for (int i = 0; i < drained.Length; i++)
            Assert.Equal(80000 - 4800 + i, drained[i]);

        // 3) 导出后已自动清空且底层数组全零擦除（HC-4 内存中不留音频残影）
        Assert.Equal(0, ring.Count);
        Assert.Empty(ring.DrainToArray());
        var backing = (float[])typeof(AudioPreRollRing).GetField("_ring", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(ring)!;
        Assert.True(backing.All(v => v == 0f), "DrainToArray 后底层缓冲应物理擦零");

        // 4) 单次写入 20,000 样本（超过 4800 容量 4 倍）→ 仅保留最后 4800 个最新样本
        var huge = Enumerable.Range(0, 20000).Select(i => (float)i).ToArray();
        ring.Write(huge);
        var drainedHuge = ring.DrainToArray();
        Assert.Equal(4800, drainedHuge.Length);
        Assert.Equal(15200f, drainedHuge[0]);
        Assert.Equal(19999f, drainedHuge[^1]);
    }

    [Fact] // P1-3 对抗测试：蓝牙识别、冷启动慢速诊断、内置麦零误报与切设备重置
    public void P1_3_Adversarial_MicHealthMonitorBluetoothAndSlowStartDetection()
    {
        var mon = new MicHealthMonitor();

        // 1) 普通笔记本内置麦快速冷启动 → 不误报建议
        mon.UpdateDevice("Microphone Array (Realtek(R) Audio)");
        mon.RecordStart("Microphone Array (Realtek(R) Audio)", openMs: 22, coldStart: true);
        mon.RecordFirstFrame(58);
        var s1 = mon.Snapshot(keepMicOpen: false);
        Assert.False(s1.IsLikelyBluetooth);
        Assert.False(s1.SuggestKeepMicOpen);

        // 2) 普通麦 1 次偶发偏慢不急着提示，第 2 次冷启动偏慢触发清晰建议
        mon.RecordStart("Microphone Array (Realtek(R) Audio)", openMs: 135, coldStart: true);
        Assert.False(mon.Snapshot(keepMicOpen: false).SuggestKeepMicOpen);
        mon.RecordStart("Microphone Array (Realtek(R) Audio)", openMs: 148, coldStart: true);
        var s2 = mon.Snapshot(keepMicOpen: false);
        Assert.True(s2.SuggestKeepMicOpen);
        Assert.Contains("148ms", s2.AdviceMessage!);
        // 一旦用户开启 keepMicOpen，建议立即消失
        Assert.False(mon.Snapshot(keepMicOpen: true).SuggestKeepMicOpen);

        // 3) 切换为蓝牙耳麦 → 立即识别并给出蓝牙专属提示
        mon.UpdateDevice("AirPods Pro Hands-Free AG Audio");
        var s3 = mon.Snapshot(keepMicOpen: false);
        Assert.True(s3.IsLikelyBluetooth);
        Assert.True(s3.SuggestKeepMicOpen);
        Assert.Contains("蓝牙", s3.AdviceMessage!);

        // 4) 中文蓝牙设备名识别 + 单次极端首帧延迟（260ms）立即提示
        Assert.True(MicHealthMonitor.IsLikelyBluetoothDevice("华为 FreeBuds Pro 蓝牙免提"));
        mon.UpdateDevice("USB Audio Device");
        mon.RecordStart("USB Audio Device", openMs: 30, coldStart: true);
        mon.RecordFirstFrame(260);
        Assert.True(mon.Snapshot(keepMicOpen: false).SuggestKeepMicOpen);
    }

    [Fact] // P1-3 对抗测试：MicrophoneCapture 不存在设备、重复停止/取消、Dispose 后防僵尸重连与 HotkeyPoller 冲突防护
    public void P1_3_Adversarial_MicrophoneLifecycleAndHotkeySafety()
    {
        var mic = new VoiceInput.Platform.MicrophoneCapture();
        mic.Configure("不存在的虚拟耳麦-XYZ", keepOpen: false);
        Assert.False(mic.IsRecording);
        Assert.Empty(mic.Stop(keepTail: false));
        mic.Cancel();
        var health = mic.GetHealthSnapshot();
        Assert.NotNull(health);

        // 多次 Dispose + Dispose 后调用 Configure/Start 绝不抛异常也不重启采集
        mic.Dispose();
        mic.Dispose();
        mic.Configure("default", keepOpen: true);
        var st = mic.Start();
        Assert.NotEqual(VoiceInput.Platform.MicStatus.Ok, st);
        Assert.False(mic.IsRecording);

        // R-02 HotkeyPoller 同键冲突自动清零免按键 + 录键挂起安全
        using var hk = new VoiceInput.Platform.HotkeyPoller("RightCtrl", "RightCtrl", true);
        Assert.Equal("RightCtrl", hk.Hotkey);
        Assert.Equal("", hk.ToggleHotkey);
        hk.SetHotkeys("RightCtrl", "RightAlt", true);
        Assert.Equal("RightAlt", hk.ToggleHotkey);
        hk.SuspendedForCapture = true;
        Assert.True(hk.SuspendedForCapture);
        hk.SuspendedForCapture = false;

        // P1-3 高并发锁内环形缓冲压测（模拟 WaveIn 20fps 写入 + 主控频繁 Drain/Clear 无数据竞争与越界）
        var ring = new AudioPreRollRing(16000, 300);
        var gate = new object();
        int errors = 0;
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(350));
        var writer = Task.Run(() =>
        {
            var buf = new float[800];
            int k = 0;
            while (!cts.IsCancellationRequested)
            {
                Array.Fill(buf, ++k);
                lock (gate) { try { ring.Write(buf); } catch { Interlocked.Increment(ref errors); } }
            }
        });
        var reader = Task.Run(() =>
        {
            while (!cts.IsCancellationRequested)
            {
                lock (gate)
                {
                    try
                    {
                        var arr = ring.DrainToArray();
                        if (arr.Length > ring.Capacity) Interlocked.Increment(ref errors);
                    }
                    catch { Interlocked.Increment(ref errors); }
                }
            }
        });
        Task.WaitAll(writer, reader);
        Assert.Equal(0, errors);
        lock (gate) { ring.Clear(); Assert.Equal(0, ring.Count); }
    }

    [Theory] // FR-24 从修改中提取建议热词
    [InlineData("请秦海鸥同志牵头", "请覃海鸥同志牵头", "覃")]
    [InlineData("请秦海鸥同志牵头", "请覃海鸥同志牵头。", null)]
    [InlineData("在范围OA里", "在泛微OA里", "泛微")]
    [InlineData("一样", "一样", null)]
    public void FR24_SuggestHotword(string before, string after, string? expectedContains)
    {
        var s = HistoryStore.SuggestHotword(before, after);
        if (expectedContains == null) { if (s != null) Assert.True(s.Length >= 2); }
        else { Assert.NotNull(s); Assert.Contains(expectedContains, s!); }
    }
}

public class HistoryTests
{
    [Fact] // FR-34 默认关闭；开启后最多 200 条；关闭时立即删除文件
    public void FR34_History()
    {
        var dir = TestEnv.TempDir();
        var file = Path.Combine(dir, "history.json");
        var h = new HistoryStore(file);
        h.Add("a", "a");
        Assert.False(File.Exists(file)); // 默认关闭，不写盘
        h.SetEnabled(true);
        for (int i = 0; i < 250; i++) h.Add("原始" + i, "最终" + i);
        Assert.Equal(200, h.Items.Count);
        Assert.Equal("最终249", h.Items[^1].FinalText);
        Assert.True(File.Exists(file));
        var h2 = new HistoryStore(file);
        h2.SetEnabled(true);
        Assert.Equal(200, h2.Items.Count);
        h.Clear();
        Assert.False(File.Exists(file));
        h.Add("x", "y");
        h.SetEnabled(false);
        Assert.False(File.Exists(file));
        Assert.Empty(h.Items);
    }
}

public class LogTests
{
    [Fact] // FR-42 按天滚动，保留 7 天
    public void FR42_Retention()
    {
        var dir = TestEnv.TempDir();
        for (int i = 0; i < 12; i++) File.WriteAllText(Path.Combine(dir, DateTime.Now.Date.AddDays(-i).ToString("yyyy-MM-dd") + ".log"), "x");
        Log.Init(dir);
        var files = Directory.GetFiles(dir, "*.log").Select(Path.GetFileNameWithoutExtension).OrderBy(x => x).ToList();
        Assert.Equal(7, files.Count);
        Assert.Equal(DateTime.Now.ToString("yyyy-MM-dd"), files[^1]);
    }

    [Trait("Category", "SlowModel")]
    [Fact] // FR-42 / 硬约束 4：管线写的日志不含识别内容
    public void FR42_PipelineLogsNoContent()
    {
        if (!TestEnv.HasVad || !TestEnv.TestWavs().Any()) { Console.WriteLine("      未执行"); return; }
        var dir = TestEnv.TempDir();
        Log.Init(dir);
        var fake = new FakeRecognizer { Impl = _ => throw new InvalidOperationException("boom") };
        var p = new RecognitionPipeline(fake, new VadSegmenter(ModelCatalog.VadPath(TestEnv.ModelsDir!)), new TextPostProcessor(Lexicon.Empty, new PostProcessOptions()));
        var r = p.Process(WavFile.Read16k(TestEnv.TestWavs().First().Wav));
        Assert.Equal(RecognitionStatus.Failed, r.Status);
        var fake2 = new FakeRecognizer { Impl = _ => "机密内容甲乙丙" };
        var p2 = new RecognitionPipeline(fake2, new VadSegmenter(ModelCatalog.VadPath(TestEnv.ModelsDir!)), new TextPostProcessor(Lexicon.Empty, new PostProcessOptions()));
        Assert.Equal("机密内容甲乙丙", p2.Process(WavFile.Read16k(TestEnv.TestWavs().First().Wav)).FinalText);
        var logs = Log.ReadAllForTest();
        Assert.Contains("识别失败", logs);
        Assert.DoesNotContain("机密内容", logs);
    }
}

public class NoNetworkTests
{
    private static readonly string[] ForbiddenNamespaces =
    {
        "System.Net.Http", "System.Net.Sockets", "System.Net.WebSockets", "System.Net.Mail", "System.Net.NetworkInformation",
        "System.Net.Security", "System.Net.Quic", "System.Net.Requests",
    };

    private static readonly string[] ForbiddenTypes =
    {
        "System.Net.WebRequest", "System.Net.HttpWebRequest", "System.Net.WebClient", "System.Net.Dns", "System.Net.FtpWebRequest",
        "System.Net.HttpListener", "System.Net.ServicePointManager",
    };

    private static readonly string[] ForbiddenAssemblies =
    {
        "System.Net.Http", "System.Net.Sockets", "System.Net.WebClient", "System.Net.Requests", "System.Net.WebSockets",
        "System.Net.WebSockets.Client", "System.Net.Mail", "System.Net.NetworkInformation", "System.Net.Quic", "System.Net.HttpListener",
    };

    /// <summary>需要扫描的程序集：本解决方案和内置第三方源码编出来的所有程序集（不含 .NET 运行库本身）。</summary>
    private static IEnumerable<string> Targets()
    {
        var dirs = new List<string> { AppContext.BaseDirectory };
        var publish = Environment.GetEnvironmentVariable("OVI_PUBLISH_DIR");
        if (!string.IsNullOrEmpty(publish) && Directory.Exists(publish))
        {
            dirs.Add(publish);
            foreach (var sub in new[] { "bin", "tools" })
            {
                var sd = Path.Combine(publish, sub);
                if (Directory.Exists(sd)) dirs.Add(sd);
            }
        }
        // 同时扫描 App 和 Bench 工程的构建输出（App 目标为 net8.0-windows，测试工程不能直接引用；程序集名为 typeoffline）
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !Directory.Exists(Path.Combine(d.FullName, "src"))) d = d.Parent;
        if (d != null)
            foreach (var (proj, asm) in new[] { ("VoiceInput.App", "typeoffline"), ("VoiceInput.Bench", "VoiceInput.Bench") })
            {
                var bin = Path.Combine(d.FullName, "src", proj, "bin");
                if (Directory.Exists(bin))
                    dirs.AddRange(Directory.GetDirectories(bin, "*", SearchOption.AllDirectories)
                        .Where(x => File.Exists(Path.Combine(x, asm + ".dll"))));
            }
        return dirs.SelectMany(x => Directory.GetFiles(x, "*.dll").Concat(Directory.GetFiles(x, "*.exe")))
            .Where(f =>
            {
                var n = Path.GetFileName(f);
                return n.StartsWith("VoiceInput.", StringComparison.OrdinalIgnoreCase)
                    || n.Equals("typeoffline.dll", StringComparison.OrdinalIgnoreCase)
                    || n.Equals("typeoffline.exe", StringComparison.OrdinalIgnoreCase)
                    || n.StartsWith("NAudio", StringComparison.OrdinalIgnoreCase)
                    || n.Equals("sherpa-onnx.dll", StringComparison.OrdinalIgnoreCase);
            })
            .Where(f => !Path.GetFileName(f).Contains(".Tests", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase);
    }

    [Fact] // 硬约束 1 / 9.1 无联网：扫描程序集引用，发现网络命名空间就失败
    public void HC1_NoNetworkReferences()
    {
        var violations = new List<string>();
        var scannedNames = new List<string>();
        foreach (var file in Targets())
        {
            PEReader pe;
            try { pe = new PEReader(File.OpenRead(file)); if (!pe.HasMetadata) { pe.Dispose(); continue; } }
            catch { continue; }
            using (pe)
            {
                var md = pe.GetMetadataReader();
                scannedNames.Add(Path.GetFileName(file));
                foreach (var h in md.AssemblyReferences)
                {
                    var name = md.GetString(md.GetAssemblyReference(h).Name);
                    if (ForbiddenAssemblies.Contains(name)) violations.Add($"{Path.GetFileName(file)} 引用程序集 {name}");
                }
                foreach (var h in md.TypeReferences)
                {
                    var tr = md.GetTypeReference(h);
                    var ns = md.GetString(tr.Namespace);
                    var full = ns + "." + md.GetString(tr.Name);
                    if (ForbiddenNamespaces.Any(f => ns == f || ns.StartsWith(f + ".")) || ForbiddenTypes.Contains(full))
                        violations.Add($"{Path.GetFileName(file)} 使用类型 {full}");
                }
            }
        }
        Console.WriteLine($"      扫描程序集 {scannedNames.Count} 个: {string.Join(", ", scannedNames.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x))}");
        Assert.True(scannedNames.Count >= 3, "没有找到要扫描的程序集");
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("OVI_PUBLISH_DIR")))
            Assert.True(scannedNames.Any(n => n.Equals("typeoffline.dll", StringComparison.OrdinalIgnoreCase)), "发布目录未扫描到 typeoffline.dll");
        Assert.True(violations.Count == 0, string.Join("\n", violations.Distinct()));
    }
}

public class VadTests
{
    [Trait("Category", "SlowModel")]
    [Fact] // FR-07 VAD 裁掉首尾静音
    public void FR07_TrimsLeadingTrailingSilence()
    {
        if (!TestEnv.HasVad || !TestEnv.TestWavs().Any()) { Console.WriteLine("      未执行"); return; }
        var vad = new VadSegmenter(ModelCatalog.VadPath(TestEnv.ModelsDir!));
        var a = WavFile.Read16k(TestEnv.TestWavs().First().Wav);
        var audio = AudioUtil.Concat(new[] { AudioUtil.Silence(2), a, AudioUtil.Silence(2) });
        var spans = vad.Detect(audio);
        Assert.NotEmpty(spans);
        Assert.True(spans[0].Start > 16000 * 1.3, "开头静音没有裁掉: " + spans[0].Start);
        Assert.True(spans[^1].End < audio.Length - 16000 * 1.3, "结尾静音没有裁掉");
    }

    [Trait("Category", "SlowModel")]
    [Fact] // FR-10 MakeChunks 保证每段 ≤ 20 秒
    public void FR10_MakeChunks()
    {
        if (!TestEnv.HasVad) { Console.WriteLine("      未执行"); return; }
        var vad = new VadSegmenter(ModelCatalog.VadPath(TestEnv.ModelsDir!));
        var spans = Enumerable.Range(0, 30).Select(i => new SpeechSpan(i * 16000 * 3, i * 16000 * 3 + 16000 * 2)).ToList();
        spans.Add(new SpeechSpan(100 * 16000, 150 * 16000)); // 50 秒的超长段
        var chunks = vad.MakeChunks(spans);
        Assert.True(chunks.All(c => c.Seconds <= 20.0001));
        Assert.Equal(spans[^1].End, chunks[^1].End);
    }

    [Trait("Category", "SlowModel")]
    [Fact] // FR-10 超长连续语音在停顿处切开，而不是在 20 秒处硬切；段首尾相接、不重叠、不丢音频
    public void FR10_LongSpan_CutsAtQuietPoint()
    {
        if (!TestEnv.HasVad) { Console.WriteLine("      未执行"); return; }
        var vad = new VadSegmenter(ModelCatalog.VadPath(TestEnv.ModelsDir!));
        // 50 秒“语音”（正弦），在 17 秒和 35 秒处各有 0.3 秒静音
        var audio = new float[50 * 16000];
        for (int i = 0; i < audio.Length; i++) audio[i] = 0.3f * MathF.Sin(i * 0.1f);
        foreach (int q in new[] { 17, 35 }) Array.Clear(audio, q * 16000, 4800);
        var chunks = vad.MakeChunks(new[] { new SpeechSpan(0, audio.Length) }, audio);
        Assert.True(chunks.All(c => c.Span.Seconds <= 20.0001));
        for (int i = 1; i < chunks.Count; i++) Assert.Equal(chunks[i - 1].Span.End, chunks[i].Span.Start);
        Assert.Equal(audio.Length, chunks[^1].Span.End);
        Assert.False(chunks[0].ForcedCut);
        Assert.True(chunks[1].ForcedCut);
        // 第一刀落在 17 秒的静音里
        double cut = chunks[0].Span.End / 16000.0;
        Assert.True(cut >= 17.0 && cut <= 17.3, $"切点 {cut:F2}s");
    }

    [Fact] // 强制切点处：前一段末尾模型补的句号换成逗号
    public void FR10_JoinForcedCut()
    {
        Assert.Equal("要严格，控制一般性支出。", RecognitionPipeline.JoinSegments(new[] { "要严格。", "控制一般性支出。" }, new[] { false, true }));
        Assert.Equal("第一句。第二句。", RecognitionPipeline.JoinSegments(new[] { "第一句。", "第二句。" }, new[] { false, false }));
        Assert.Equal("use OA system", RecognitionPipeline.JoinSegments(new[] { "use OA.", "system" }, new[] { false, true }));
        // 词组之间的短停顿：去掉句号直接相连；问号保留；英文之间补空格
        var d = new[] { JoinKind.Natural, JoinKind.Direct };
        Assert.Equal("召开座谈会四场。", RecognitionPipeline.JoinSegments(new[] { "召开座谈会。", "四场。" }, d));
        Assert.Equal("是吗？对。", RecognitionPipeline.JoinSegments(new[] { "是吗？", "对。" }, d));
        Assert.Equal("Office 365", RecognitionPipeline.JoinSegments(new[] { "Office.", "365" }, d));
    }

    [Fact] // Qwen3 上下文预算：热词越多单段越短；热词受字数上限约束
    public void Qwen3_ChunkBudget()
    {
        Assert.Equal(20.0, Qwen3BudgetFor(Array.Empty<string>()));
        var many = Enumerable.Range(0, 300).Select(i => "热词词条" + i).ToList();
        Assert.True(Qwen3AsrRecognizer.FormatHotwords(many).Length <= Qwen3AsrRecognizer.MaxHotwordsChars);
        double s = Qwen3BudgetFor(many);
        Assert.True(s >= 8 && s < 20, $"{s}");
        // 预算内：提示 + 热词 + 音频 + 输出不超过 512
        int h = Qwen3AsrRecognizer.EstimateHotwordTokens(Qwen3AsrRecognizer.FormatHotwords(many));
        Assert.True(Qwen3AsrRecognizer.PromptOverheadTokens + h + s * Qwen3AsrRecognizer.TokensPerSecond <= 512);
    }

    private static double Qwen3BudgetFor(IReadOnlyList<string> hw)
    {
        int h = Qwen3AsrRecognizer.EstimateHotwordTokens(Qwen3AsrRecognizer.FormatHotwords(hw));
        return Math.Clamp(Math.Floor((Qwen3AsrRecognizer.ContextTokens - Qwen3AsrRecognizer.PromptOverheadTokens - h) / Qwen3AsrRecognizer.TokensPerSecond), 8.0, 20.0);
    }

    [Fact] // 改名 typeoffline：首次运行把旧目录 OfflineVoiceInput 的设置、词库复制过来（日志除外），已有新目录时不动
    public void Rename_MigratesLegacyDirs()
    {
        var root = Path.Combine(Path.GetTempPath(), "ovi-migrate-" + Guid.NewGuid().ToString("N"));
        try
        {
            var oldRoaming = Path.Combine(root, "Roaming", AppPaths.LegacyAppName);
            var oldLocal = Path.Combine(root, "Local", AppPaths.LegacyAppName);
            Directory.CreateDirectory(oldRoaming);
            Directory.CreateDirectory(Path.Combine(oldLocal, "logs"));
            Directory.CreateDirectory(Path.Combine(oldLocal, "cache"));
            File.WriteAllText(Path.Combine(oldRoaming, "config.json"), "{\"hotkey\":\"RightCtrl\"}");
            File.WriteAllText(Path.Combine(oldRoaming, "hotwords.txt"), "覃海鸥");
            File.WriteAllText(Path.Combine(oldLocal, "history.json"), "[]");
            File.WriteAllText(Path.Combine(oldLocal, "cache", "enterprise-hotwords.txt"), "泛微");
            File.WriteAllText(Path.Combine(oldLocal, "logs", "2026-11-09.log"), "x");

            var paths = new AppPaths(dataRoot: root, appDir: root, modelsDir: root);
            Assert.True(paths.RoamingDir.EndsWith("typeoffline"));
            paths.EnsureUserDirs();
            Assert.Equal("{\"hotkey\":\"RightCtrl\"}", File.ReadAllText(paths.ConfigFile));
            Assert.Equal("覃海鸥", File.ReadAllText(paths.PersonalHotwordsFile));
            Assert.True(File.Exists(paths.HistoryFile));
            Assert.True(File.Exists(paths.EnterpriseHotwordsCache));
            Assert.False(File.Exists(Path.Combine(paths.LogDir, "2026-11-09.log")));
            Assert.True(File.Exists(Path.Combine(oldRoaming, "config.json")));   // 旧目录保留

            // 新目录已存在时不再覆盖
            File.WriteAllText(paths.ConfigFile, "{}");
            File.WriteAllText(Path.Combine(oldRoaming, "config.json"), "{\"changed\":1}");
            paths.EnsureUserDirs();
            Assert.Equal("{}", File.ReadAllText(paths.ConfigFile));

            // 策略：新目录没有、旧目录有时用旧的
            var oldMachine = Path.Combine(root, "ProgramData", AppPaths.LegacyAppName);
            Directory.CreateDirectory(oldMachine);
            File.WriteAllText(Path.Combine(oldMachine, "policy.json"), "{}");
            Assert.Equal(Path.Combine(oldMachine, "policy.json"), paths.PolicyFile);
            Directory.CreateDirectory(paths.MachineDir);
            File.WriteAllText(Path.Combine(paths.MachineDir, "policy.json"), "{}");
            Assert.Equal(Path.Combine(paths.MachineDir, "policy.json"), paths.PolicyFile);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    // ================= 边说边识别 =================

    private static TextPostProcessor Post() => new(Lexicon.Empty, new PostProcessOptions());

    [Fact]
    public void Incremental_AudioBufferCopyFrom()
    {
        var b = new AudioBuffer();
        b.Append(new float[] { 1, 2, 3 });
        b.Append(new float[] { 4, 5 });
        b.Append(new float[] { 6 });
        Assert.Equal(new float[] { 1, 2, 3, 4, 5, 6 }, b.CopyFrom(0));
        Assert.Equal(new float[] { 3, 4, 5, 6 }, b.CopyFrom(2));
        Assert.Equal(new float[] { 6 }, b.CopyFrom(5));
        Assert.Empty(b.CopyFrom(6));
        Assert.Empty(b.CopyFrom(99));
    }

    [Fact] // 按音量找停顿：0.4 秒静音被找到，位置正确
    public void Incremental_LongestPause()
    {
        var a = new float[16000 * 10];
        var rnd = new Random(3);
        for (int i = 0; i < a.Length; i++) a[i] = 0.3f * MathF.Sin(i * 0.07f) + (float)(rnd.NextDouble() - 0.5) * 0.001f;
        for (int i = 16000 * 6; i < 16000 * 6 + 6400; i++) a[i] = (float)(rnd.NextDouble() - 0.5) * 0.001f;   // 6.0–6.4 秒
        for (int i = 16000 * 3; i < 16000 * 3 + 1600; i++) a[i] = (float)(rnd.NextDouble() - 0.5) * 0.001f;   // 3.0–3.1 秒（较短）
        var (start, len) = IncrementalSession.LongestPause(a, 16000, a.Length - 4800);
        Assert.True(Math.Abs(start / 16000.0 - 6.0) < 0.03, $"起点 {start / 16000.0:F2}s");
        Assert.True(Math.Abs(len / 16000.0 - 0.4) < 0.03, $"长度 {len / 16000.0:F2}s");
        // 全是同样音量的声音时判断不了停顿
        var flat = Enumerable.Range(0, 16000 * 5).Select(i => 0.3f * MathF.Sin(i * 0.07f)).ToArray();
        Assert.Equal(0, IncrementalSession.LongestPause(flat, 0, flat.Length).Length);
    }

    /// <summary>65 秒左右的连续口述（测试音频 + 0.4 秒停顿循环拼接），每个样本值唯一可定位。</summary>
    private static float[] LongSpeech(out double seconds)
    {
        var wavs = TestEnv.TestWavs().Select(t => WavFile.Read16k(t.Wav)).ToList();
        var parts = new List<float[]>();
        double total = 0;
        var rnd = new Random(7);
        while (total < 65)
            foreach (var w in wavs)
            {
                // 每轮加一点不同的微小噪声，让片段在完整音频里能唯一定位
                parts.Add(w.Select(v => v + (float)(rnd.NextDouble() - 0.5) * 1e-4f).ToArray());
                parts.Add(Enumerable.Range(0, 6400).Select(_ => (float)(rnd.NextDouble() - 0.5) * 1e-4f).ToArray());
                total += w.Length / 16000.0 + 0.4;
            }
        seconds = total;
        return AudioUtil.Concat(parts);
    }

    private static int Locate(float[] full, float[] slice)
    {
        for (int i = 0; i + slice.Length <= full.Length; i++)
        {
            bool ok = true;
            for (int k = 0; k < 64 && k < slice.Length; k++) if (full[i + k] != slice[k]) { ok = false; break; }
            if (ok) return i;
        }
        return -1;
    }

    [Trait("Category", "SlowModel")]
    [Fact] // 边说边识别：每段音频恰好识别一次（不重叠、不遗漏），说话时已识别多段，覆盖的语音与整段识别相当
    public void Incremental_NoOverlapNoLoss()
    {
        if (!TestEnv.HasVad || !TestEnv.TestWavs().Any()) { Console.WriteLine("      未执行"); return; }
        var audio = LongSpeech(out double total);
        var vad = new VadSegmenter(ModelCatalog.VadPath(TestEnv.ModelsDir!));

        var batchFake = new FakeRecognizer();
        var batch = new RecognitionPipeline(batchFake, vad, Post()).Process(audio);

        var slices = new List<float[]>();
        var fake = new FakeRecognizer { Impl = a => { lock (slices) slices.Add(a); return "段"; } };
        var p = new RecognitionPipeline(fake, vad, Post());
        int avail = 0;
        bool released = false;
        using var session = new IncrementalSession(p, from =>
        {
            if (Volatile.Read(ref released)) return null;
            int a = Volatile.Read(ref avail);
            return from >= a ? Array.Empty<float>() : audio.AsSpan(from, a - from).ToArray();
        }) { PollMs = 10 };
        session.Start();
        // 以 50 倍速“说话”
        while (avail < audio.Length) { Thread.Sleep(10); Volatile.Write(ref avail, Math.Min(audio.Length, avail + 8000)); }
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (session.SegmentsWhileSpeaking < 3 && DateTime.UtcNow < deadline) Thread.Sleep(30);
        Volatile.Write(ref released, true);
        var r = session.Finish(audio);

        Assert.Equal(RecognitionStatus.Ok, r.Status);
        Assert.True(r.ChunksWhileSpeaking >= 3, $"说话时只识别了 {r.ChunksWhileSpeaking} 段");
        var spans = slices.Select(sl => (Start: Locate(audio, sl), sl.Length)).ToList();
        Assert.True(spans.All(x => x.Start >= 0), "有片段在完整音频里找不到");
        spans = spans.OrderBy(x => x.Start).ToList();
        for (int i = 1; i < spans.Count; i++)
            Assert.True(spans[i].Start >= spans[i - 1].Start + spans[i - 1].Length, $"第 {i} 段与前一段重叠");
        double covered = spans.Sum(x => x.Length) / 16000.0;
        Assert.True(covered >= batch.SpeechSeconds * 0.95, $"覆盖 {covered:F1}s，整段识别 {batch.SpeechSeconds:F1}s");
        Assert.True(slices.All(sl => sl.Length <= 20 * 16000), "存在超过 20 秒的段");
    }

    [Trait("Category", "SlowModel")]
    [Fact] // 收到的音频与完整录音对不上时（例如缓冲区被换成了别的录音），退回整段识别
    public void Incremental_FallbackOnMismatch()
    {
        if (!TestEnv.HasVad || !TestEnv.TestWavs().Any()) { Console.WriteLine("      未执行"); return; }
        var audio = LongSpeech(out _);
        var other = audio.Select(v => v * 0.5f).ToArray();
        var fake = new FakeRecognizer { Impl = a => "段" };
        var p = new RecognitionPipeline(fake, new VadSegmenter(ModelCatalog.VadPath(TestEnv.ModelsDir!)), Post());
        bool released = false;
        using var session = new IncrementalSession(p, from => Volatile.Read(ref released) ? null : audio.AsSpan(from).ToArray()) { PollMs = 10 };
        session.Start();
        Thread.Sleep(1500);
        Volatile.Write(ref released, true);
        int callsBefore = fake.Calls;
        var r = session.Finish(other);
        var expected = new RecognitionPipeline(new FakeRecognizer { Impl = a => "段" }, new VadSegmenter(ModelCatalog.VadPath(TestEnv.ModelsDir!)), Post()).Process(other);
        Assert.Equal(expected.FinalText, r.FinalText);
        Assert.Equal(0, r.ChunksWhileSpeaking);
    }

    [Trait("Category", "SlowModel")]
    [Fact] // 取消后后台线程很快结束，不阻塞
    public void Incremental_CancelIsQuick()
    {
        if (!TestEnv.HasVad) { Console.WriteLine("      未执行"); return; }
        var fake = new FakeRecognizer { Impl = a => "段" };
        var p = new RecognitionPipeline(fake, new VadSegmenter(ModelCatalog.VadPath(TestEnv.ModelsDir!)), Post());
        var session = new IncrementalSession(p, from => Array.Empty<float>()) { PollMs = 10 };
        session.Start();
        Thread.Sleep(100);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        session.Cancel();
        session.Dispose();
        Assert.True(sw.ElapsedMilliseconds < 1000, $"{sw.ElapsedMilliseconds}ms");
    }

    [Trait("Category", "SlowModel")]
    [Fact] // 真实模型：边说边识别与整段识别的准确率相当
    public void Incremental_RealModel_SameAccuracy()
    {
        if (!TestEnv.Has(ModelCatalog.Qwen3) || !TestEnv.HasVad || !TestEnv.TestWavs().Any()) { Console.WriteLine("      未执行：模型未安装"); return; }
        var wavs = TestEnv.TestWavs().ToList();
        var parts = new List<float[]>();
        var refText = "";
        for (int round = 0; round < 2; round++)
            foreach (var (w, r) in wavs) { parts.Add(WavFile.Read16k(w)); parts.Add(AudioUtil.Silence(0.6)); refText += r; }
        var audio = AudioUtil.Concat(parts);
        using var rec = RecognizerFactory.Create(ModelCatalog.Qwen3, TestEnv.ModelsDir!, 2);
        var p = new RecognitionPipeline(rec, new VadSegmenter(ModelCatalog.VadPath(TestEnv.ModelsDir!)), Post());
        var batch = p.Process(audio);
        bool released = false;
        using var session = new IncrementalSession(p, from => Volatile.Read(ref released) ? null : audio.AsSpan(from).ToArray()) { PollMs = 10 };
        session.Start();
        while (session.CommittedSeconds < audio.Length / 16000.0 - 8) Thread.Sleep(50);
        Volatile.Write(ref released, true);
        var inc = session.Finish(audio);
        int eb = ErrorRate.Compute(refText, batch.FinalText).Errors, ei = ErrorRate.Compute(refText, inc.FinalText).Errors;
        Console.WriteLine($"      整段 {eb} 错 / 边说边识别 {ei} 错（{inc.ChunksWhileSpeaking} 段）");
        Assert.True(inc.ChunksWhileSpeaking >= 1);
        Assert.True(ei <= eb + 2, $"整段 {eb} 错，边说边识别 {ei} 错\n{batch.FinalText}\n{inc.FinalText}");
    }

    // ================= 光标前文字作为上下文 =================

    [Fact] // 上下文只取最后 50 字，尽量从分句开头截；英文逗号换成中文逗号；与热词一起放进提示
    public void Context_TrimAndFormat()
    {
        Assert.Equal("", Qwen3AsrRecognizer.TrimContext(null));
        Assert.Equal("", Qwen3AsrRecognizer.TrimContext("  \r\n "));
        Assert.Equal("关于覃海鸥同志的任职，请审议", Qwen3AsrRecognizer.TrimContext("关于覃海鸥同志的任职,请审议"));
        var longText = string.Concat(Enumerable.Repeat("一二三四五六七八九十", 6)) + "，最后一句话在这里";
        var t = Qwen3AsrRecognizer.TrimContext(longText);
        Assert.True(t.Length <= Qwen3AsrRecognizer.MaxContextChars, $"{t.Length}");
        Assert.True(t.EndsWith("最后一句话在这里"));
        Assert.Equal("泛微OA,用友NC,关于泛微OA的说明", Qwen3AsrRecognizer.FormatPrompt(new[] { "泛微OA", "用友NC" }, "关于泛微OA的说明"));
        Assert.Equal("关于泛微OA的说明", Qwen3AsrRecognizer.FormatPrompt(Array.Empty<string>(), "关于泛微OA的说明"));
        Assert.Equal("泛微OA", Qwen3AsrRecognizer.FormatPrompt(new[] { "泛微OA" }, ""));
    }

    [Fact] // 上下文计入分段预算：带满上下文时单段更短，且总量不超 512
    public void Context_ChunkBudget()
    {
        var hw = Enumerable.Range(0, 300).Select(i => "热词词条" + i).ToList();
        var full = new string('字', Qwen3AsrRecognizer.MaxContextChars);
        int h = Qwen3AsrRecognizer.EstimateHotwordTokens(Qwen3AsrRecognizer.FormatHotwords(hw)) + Qwen3AsrRecognizer.EstimateContextTokens(full);
        double withCtx = Math.Clamp(Math.Floor((Qwen3AsrRecognizer.ContextTokens - Qwen3AsrRecognizer.PromptOverheadTokens - h) / Qwen3AsrRecognizer.TokensPerSecond), 8.0, 20.0);
        Assert.True(Qwen3AsrRecognizer.PromptOverheadTokens + h + withCtx * Qwen3AsrRecognizer.TokensPerSecond <= 512);
    }

    [Fact] // 模型复述上下文时去掉复述部分（含精确后缀与模糊前缀回显）；正常结果不受影响
    public void Context_StripEcho()
    {
        var ctx = "根据集团工作安排，现将有关事项通知如下。";
        Assert.Equal("一、提高认识。", RecognitionPipeline.StripEchoedContext("现将有关事项通知如下。一、提高认识。", ctx));
        Assert.Equal("一、提高认识。", RecognitionPipeline.StripEchoedContext("现将有关事项，通知如下：一、提高认识。", ctx));
        Assert.Equal("一、提高认识。", RecognitionPipeline.StripEchoedContext("一、提高认识。", ctx));
        Assert.Equal("通知如下。", RecognitionPipeline.StripEchoedContext("通知如下。", ctx));   // 少于 6 字不算复述
        Assert.Equal("现将", RecognitionPipeline.StripEchoedContext("现将", ""));

        // 模糊前缀回显（如 1.5B 模型漏掉上文末尾“前往”或 CTC 拼句后修改了上文标点）
        var ctx1 = "关于安徽省皖北地区调研行程安排，本次拟前往";
        var raw1 = "下周二上午先到棒埠再去淮南考察园区";
        Assert.Equal("下周二上午先到蚌埠再去淮南考察园区。",
            RecognitionPipeline.StripEchoedContext("关于安徽省皖北地区调研行程安排，本次拟下周二上午先到蚌埠再去淮南考察园区。", ctx1, raw1));
        Assert.Equal("下周二上午先到蚌埠再去淮南考察园区。",
            RecognitionPipeline.StripEchoedContext("关于安徽省皖北地区调研行程安排，本次拟前往，下周二上午先到蚌埠再去淮南考察园区。", ctx1, raw1));

        // 正常未复述的输出不能被误剥
        var ctx4 = "请各单位严格落实网络信息安全等级保护要求，";
        var raw4 = "年底前必须完成等保三级册评和漏洞整改";
        Assert.Equal("年底前必须完成等保三级测评和漏洞整改。",
            RecognitionPipeline.StripEchoedContext("年底前必须完成等保三级测评和漏洞整改。", ctx4, raw4));

        // 提示词协议自动识别
        Assert.Equal(PolishPromptProfile.ChineseTextCorrection, PolishModelCatalog.DetectPromptProfile("chinese-text-correction-1.5b.Q4_K_M.gguf"));
        Assert.Equal(PolishPromptProfile.AsrCorrectorSft, PolishModelCatalog.DetectPromptProfile("qwen2.5-1.5b-asr-correct-q4_k_m.gguf"));
        Assert.Equal(PolishPromptProfile.GeneralInstruct, PolishModelCatalog.DetectPromptProfile("qwen2.5-1.5b-instruct-q4_k_m.gguf"));
        Assert.True(PolishModelCatalog.ChineseTextCorrection_15B.IsLargeModel);
        Assert.False(PolishModelCatalog.Qwen25_05B.IsLargeModel);
    }

    [Trait("Category", "SlowModel")]
    [Fact] // 管线把光标前文字交给识别器；默认不把本次已识别文字当上下文
    public void Context_PassedToRecognizer()
    {
        if (!TestEnv.HasVad || !TestEnv.TestWavs().Any()) { Console.WriteLine("      未执行"); return; }
        var audio = LongSpeech(out _);
        var fake = new FakeRecognizer { SupportsContext = true, Impl = a => "段" };
        var p = new RecognitionPipeline(fake, new VadSegmenter(ModelCatalog.VadPath(TestEnv.ModelsDir!)), Post());
        var r = p.Process(audio, default, "关于覃海鸥同志");
        Assert.True(fake.Contexts.Count >= 2);
        Assert.True(fake.Contexts.All(c => c == "关于覃海鸥同志"), string.Join("|", fake.Contexts));
        // 不支持上下文的识别器收到空上下文
        var fake2 = new FakeRecognizer { SupportsContext = false, Impl = a => "段" };
        new RecognitionPipeline(fake2, new VadSegmenter(ModelCatalog.VadPath(TestEnv.ModelsDir!)), Post()).Process(audio, default, "关于覃海鸥同志");
        Assert.True(fake2.Contexts.All(c => c == ""));
    }

    [Trait("Category", "SlowModel")]
    [Fact] // 真实模型：上文提到过的名字，关掉热词也能认对
    public void Context_RealModel_HelpsNames()
    {
        if (!TestEnv.Has(ModelCatalog.Qwen3) || !TestEnv.HasVad) { Console.WriteLine("      未执行：模型未安装"); return; }
        var corpus = TestEnv.CorpusDir;
        var corpusWav = corpus == null ? "" : Path.Combine(corpus, "hotword", "001.wav");
        if (!File.Exists(corpusWav)) { Console.WriteLine("      未执行：缺少语料"); return; }
        var reference = File.ReadAllText(Path.ChangeExtension(corpusWav, ".txt")).Trim();
        var names = File.ReadAllLines(Path.Combine(corpus!, "hotwords.txt")).Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith("#") && reference.Contains(l)).ToList();
        if (names.Count == 0) { Console.WriteLine("      未执行：语料无热词"); return; }
        using var rec = RecognizerFactory.Create(ModelCatalog.Qwen3, TestEnv.ModelsDir!, 2);
        var p = new RecognitionPipeline(rec, new VadSegmenter(ModelCatalog.VadPath(TestEnv.ModelsDir!)), Post());
        var audio = WavFile.Read16k(corpusWav);
        var without = p.Process(audio);
        var with = p.Process(audio, default, $"关于{string.Join("、", names)}的有关情况说明如下。");
        int hitWithout = names.Count(n => without.FinalText.Contains(n)), hitWith = names.Count(n => with.FinalText.Contains(n));
        Console.WriteLine($"      热词 {names.Count} 个：无上下文命中 {hitWithout}，有上下文命中 {hitWith}");
        Assert.True(hitWith >= hitWithout);
        Assert.True(hitWith >= 1, with.FinalText);
    }
}

/// <summary>M2 测试用假轻度润色器。</summary>
public sealed class FakePolisher : ITextPolisher
{
    public int Calls;
    public List<string> Inputs = new();
    public Func<string, PolishOptions, CancellationToken, PolishCallResult> Impl =
        (raw, _, _) => new PolishCallResult { Text = raw + "。", ElapsedMs = 12 };
    public PolishModelInfo Model { get; set; } = PolishModelCatalog.Qwen25_05B;
    public int NumThreads => 4;

    public PolishCallResult Polish(string rawText, PolishOptions options, CancellationToken ct = default)
    {
        Calls++;
        Inputs.Add(rawText);
        return Impl(rawText, options, ct);
    }

    public void Dispose() { }
}

public class PolishCoreTests
{
    [Fact] // FR-45 验证 llama.cpp b12921 C ABI 结构体尺寸（纯托管，无原生 DLL 依赖，直接进 CI）
    public void FR45_LlamaAbiStructSizes()
    {
        Assert.Equal(80, System.Runtime.InteropServices.Marshal.SizeOf<LlamaNative.LlamaModelParams>());
        Assert.Equal(176, System.Runtime.InteropServices.Marshal.SizeOf<LlamaNative.LlamaContextParams>());
    }

    [Trait("Category", "SlowModel")]
    [Fact] // FR-45 验证原生 llama.dll 默认参数调用（依赖本地 native/win-x64/llama.dll）
    public void FR45_LlamaNativeDefaultParams()
    {
        LlamaNative.EnsureInitialized();
        var mp = LlamaNative.llama_model_default_params();
        var cp = LlamaNative.llama_context_default_params();
        Assert.True(cp.NCtx >= 512, $"unexpected n_ctx={cp.NCtx}");
        Assert.True(cp.NBatch >= 512, $"unexpected n_batch={cp.NBatch}");
        Assert.True(mp.LoadMode != 999);
    }

    [Trait("Category", "SlowModel")]
    [Fact] // FR-46 短句分流：≤ 12 字且无自纠信号/密集口头禅时跳过本地 LLM（0 调用、不触发整理中状态）
    public void FR46_Pipeline_ShortTextSkipsPolisher()
    {
        if (!TestEnv.HasVad || !TestEnv.TestWavs().Any()) { Console.WriteLine("      未执行"); return; }
        var wav = WavFile.Read16k(TestEnv.TestWavs().First().Wav);
        var rec = new FakeRecognizer { Impl = _ => "好的收到明天准时参会" };
        var pol = new FakePolisher();
        var post = new TextPostProcessor(Lexicon.Empty, new PostProcessOptions());
        var p = new RecognitionPipeline(rec, new VadSegmenter(ModelCatalog.VadPath(TestEnv.ModelsDir!)), post, pol,
            new PipelinePolishConfig { Enabled = true, ShortTextThreshold = 12 });
        bool polishingNotified = false;
        var r = p.Process(wav, default, "", () => polishingNotified = true);
        Assert.Equal(RecognitionStatus.Ok, r.Status);
        Assert.Equal(0, pol.Calls);
        Assert.False(polishingNotified);
        Assert.False(r.PolishApplied);
        Assert.Equal("short_direct", r.PolishNote);
        Assert.Equal(r.FinalText, r.RuleDraftText);
    }

    [Trait("Category", "SlowModel")]
    [Fact] // FR-46 / FR-49 / FR-51 热词与规则后置保护 + 保留纯规则原稿
    public void FR46_FR49_FR51_Pipeline_PolishPostOrderAndRawDraft()
    {
        if (!TestEnv.HasVad || !TestEnv.TestWavs().Any()) { Console.WriteLine("      未执行"); return; }
        var wav = WavFile.Read16k(TestEnv.TestWavs().First().Wav);
        var rawInput = "就是说我这边觉得呢先把泛微 OA 里面的报销单审完吧";
        var rec = new FakeRecognizer { Impl = _ => rawInput };
        // 模拟 LLM 成功清理废话，但误把“泛微 OA”反向改回“范围 OA”
        var pol = new FakePolisher
        {
            Impl = (_, _, _) => new PolishCallResult
            {
                Text = "我觉得先把范围 OA 里面的报销单审完。",
                ElapsedMs = 35,
            },
        };
        var lex = Lexicon.Merge(new[] { "泛微 OA" }, new[] { new ReplaceRule("报销单", "费用报销单") }, Array.Empty<string>(), Array.Empty<ReplaceRule>());
        var post = new TextPostProcessor(lex, new PostProcessOptions());
        var p = new RecognitionPipeline(rec, new VadSegmenter(ModelCatalog.VadPath(TestEnv.ModelsDir!)), post, pol,
            new PipelinePolishConfig { Enabled = true, ShortTextThreshold = 12 });

        bool polishingNotified = false;
        var r = p.Process(wav, default, "", () => polishingNotified = true);
        Assert.Equal(RecognitionStatus.Ok, r.Status);
        Assert.Equal(1, pol.Calls);
        Assert.True(polishingNotified);
        Assert.True(r.PolishApplied);
        Assert.False(r.PolishFallback);
        // FR-49：后置拼音替换把“范围 OA”拉回“泛微 OA”，并应用强制替换规则
        Assert.Contains("泛微 OA", r.FinalText);
        Assert.Contains("费用报销单", r.FinalText);
        Assert.DoesNotContain("就是说我这边", r.FinalText);
        // FR-51：同时保留未润色纯规则原稿供一键复制
        Assert.Contains("就是说我这边", r.RuleDraftText);
        Assert.Contains("泛微 OA", r.RuleDraftText);
    }

    [Trait("Category", "SlowModel")]
    [Fact] // FR-48 / FR-42 护栏拦截与超时熔断无感回退规则版，且日志严禁包含识别内容
    public void FR48_FR42_Pipeline_GuardrailAndTimeoutFallbackNoTextInLogs()
    {
        if (!TestEnv.HasVad || !TestEnv.TestWavs().Any()) { Console.WriteLine("      未执行"); return; }
        var logDir = TestEnv.TempDir();
        Log.Init(logDir);
        var wav = WavFile.Read16k(TestEnv.TestWavs().First().Wav);
        var secretRaw = "请问机密项目甲的审计法务部意见今天下班前能出具吗";
        var rec = new FakeRecognizer { Impl = _ => secretRaw };
        var lex = Lexicon.Merge(new[] { "审计法务部" }, Array.Empty<ReplaceRule>(), Array.Empty<string>(), Array.Empty<ReplaceRule>());
        var post = new TextPostProcessor(lex, new PostProcessOptions());

        // 1) 问句被回答 → 护栏拦截回退
        var polAnswer = new FakePolisher { Impl = (_, _, _) => new PolishCallResult { Text = "好的，今天下班前可以出具。", ElapsedMs = 20 } };
        var p1 = new RecognitionPipeline(rec, new VadSegmenter(ModelCatalog.VadPath(TestEnv.ModelsDir!)), post, polAnswer, new PipelinePolishConfig { Enabled = true });
        var r1 = p1.Process(wav);
        Assert.True(r1.PolishFallback);
        Assert.False(r1.PolishApplied);
        Assert.Equal(r1.RuleDraftText, r1.FinalText);
        Assert.Contains("QuestionAnswered", r1.PolishNote);

        // 2) 元回复前缀 → 护栏拦截回退
        var polMeta = new FakePolisher { Impl = (_, _, _) => new PolishCallResult { Text = "整理后如下：" + secretRaw + "？", ElapsedMs = 20 } };
        var p2 = new RecognitionPipeline(rec, new VadSegmenter(ModelCatalog.VadPath(TestEnv.ModelsDir!)), post, polMeta, new PipelinePolishConfig { Enabled = true });
        var r2 = p2.Process(wav);
        Assert.True(r2.PolishFallback);
        Assert.Equal(r2.RuleDraftText, r2.FinalText);

        // 3) 超时熔断 → 无感回退
        var polTimeout = new FakePolisher { Impl = (_, _, _) => new PolishCallResult { TimedOut = true, ElapsedMs = 4005 } };
        var p3 = new RecognitionPipeline(rec, new VadSegmenter(ModelCatalog.VadPath(TestEnv.ModelsDir!)), post, polTimeout, new PipelinePolishConfig { Enabled = true });
        var r3 = p3.Process(wav);
        Assert.True(r3.PolishFallback);
        Assert.Equal(r3.RuleDraftText, r3.FinalText);
        Assert.Contains("Timeout", r3.PolishNote);

        // FR-42：日志必须记事件、绝不含敏感原文
        var logs = Log.ReadAllForTest();
        Assert.Contains("轻度润色护栏回退", logs);
        Assert.Contains("Timeout", logs);
        Assert.DoesNotContain("机密项目甲", logs);
        Assert.DoesNotContain("审计法务部", logs);
    }

    [Trait("Category", "SlowModel")]
    [Fact] // FR-47 长段口述流水线并行：>20s 且出现 ≥500ms 句间停顿时后台预润色，松开后不丢字、不乱序
    public void FR47_Incremental_LongAudioPrePolishInOrder()
    {
        if (!TestEnv.HasVad || !TestEnv.TestWavs().Any()) { Console.WriteLine("      未执行"); return; }
        var wavs = TestEnv.TestWavs().Select(t => WavFile.Read16k(t.Wav)).ToList();
        var parts = new List<float[]>();
        double total = 0;
        while (total < 38)
        {
            foreach (var w in wavs)
            {
                parts.Add(w);
                parts.Add(AudioUtil.Silence(0.9)); // ≥ 500ms 明确句间停顿
                total += w.Length / 16000.0 + 0.9;
                if (total >= 38) break;
            }
        }
        var audio = AudioUtil.Concat(parts);

        int segIdx = 0;
        var rec = new FakeRecognizer
        {
            Impl = _ =>
            {
                int n = Interlocked.Increment(ref segIdx);
                return $"就是说第{n}段关于资产财务部两金压降的汇报内容请大家核对。";
            },
        };
        var pol = new FakePolisher
        {
            Impl = (raw, _, _) => new PolishCallResult
            {
                Text = raw.Replace("就是说", ""),
                ElapsedMs = 15,
            },
        };
        var post = new TextPostProcessor(Lexicon.Empty, new PostProcessOptions());
        var p = new RecognitionPipeline(rec, new VadSegmenter(ModelCatalog.VadPath(TestEnv.ModelsDir!)), post, pol,
            new PipelinePolishConfig { Enabled = true, ShortTextThreshold = 12 });

        int avail = 0;
        bool released = false;
        using var session = new IncrementalSession(p, from =>
        {
            if (Volatile.Read(ref released)) return null;
            int a = Volatile.Read(ref avail);
            return from >= a ? Array.Empty<float>() : audio.AsSpan(from, a - from).ToArray();
        }) { PollMs = 10, PrePolishAfterSeconds = 20.0, MinSentencePauseSeconds = 0.5 };
        session.Start();
        while (avail < audio.Length)
        {
            Thread.Sleep(10);
            Volatile.Write(ref avail, Math.Min(audio.Length, avail + 8000));
        }
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while ((session.SegmentsWhileSpeaking < 2 || session.PolishedSegmentsWhileSpeaking < 1) && DateTime.UtcNow < deadline)
            Thread.Sleep(30);
        Volatile.Write(ref released, true);
        var r = session.Finish(audio);

        Assert.Equal(RecognitionStatus.Ok, r.Status);
        Assert.True(r.ChunksWhileSpeaking >= 2, $"ChunksWhileSpeaking={r.ChunksWhileSpeaking}");
        Assert.True(r.PolishedChunksWhileSpeaking >= 1, $"FR-47 未触发后台预润色: PolishedChunksWhileSpeaking={r.PolishedChunksWhileSpeaking}");
        Assert.True(r.PolishApplied);
        Assert.DoesNotContain("就是说", r.FinalText);
        // 严格顺序且不丢任何一段
        int lastPos = -1;
        for (int i = 1; i <= segIdx; i++)
        {
            string marker = $"第{i}段";
            int pos = r.FinalText.IndexOf(marker, StringComparison.Ordinal);
            Assert.True(pos > lastPos, $"顺序错乱或丢段 {marker}: {r.FinalText}");
            lastPos = pos;
            Assert.Contains(marker, r.RuleDraftText);
        }
        // FR-51 未润色原稿包含原始“就是说”
        Assert.Contains("就是说", r.RuleDraftText);
    }

    [Fact] // FR-50 性能自检自动降级优先级：三模型全达标 → 优先关预览保润色 → 仍超限则关润色
    public void FR50_SelfTest_AutoDowngradePriority()
    {
        // 1) SenseVoice（快速档限 1536MB）+ 预览 + Qwen2.5-0.5B（1049MB ≤ 1536MB，0.36s ≤ 2.0s）：三者齐开，首选 Qwen2.5
        var d1 = SelfTest.DecidePolishAndPreview(
            "sensevoice-small", "streaming-zipformer-zh",
            new[]
            {
                new PolishTestRecord { ModelId = "qwen3-0.6b-q4_k_m", FinalModelId = "sensevoice-small", Median40CharSeconds = 0.42, CombinedPeakMemoryMb = 1160, CombinedWithPreviewPeakMemoryMb = 1387, Ok = true },
                new PolishTestRecord { ModelId = "qwen2.5-0.5b-instruct-q4_k_m", FinalModelId = "sensevoice-small", Median40CharSeconds = 0.36, CombinedPeakMemoryMb = 832, CombinedWithPreviewPeakMemoryMb = 1049, Ok = true },
            });
        Assert.Equal("streaming-zipformer-zh", d1.FinalPreviewModelId);
        Assert.Equal("qwen2.5-0.5b-instruct-q4_k_m", d1.ChosenPolishModelId);
        Assert.False(d1.PreviewDowngraded);

        // 2) 含预览超限（1620MB > 1536MB）但不含预览达标（1380MB ≤ 1536MB）：优先关闭实时预览，保留轻度润色
        var d2 = SelfTest.DecidePolishAndPreview(
            "sensevoice-small", "streaming-zipformer-zh",
            new[]
            {
                new PolishTestRecord { ModelId = "qwen2.5-0.5b-instruct-q4_k_m", FinalModelId = "sensevoice-small", Median40CharSeconds = 0.45, CombinedPeakMemoryMb = 1380, CombinedWithPreviewPeakMemoryMb = 1620, Ok = true },
            });
        Assert.Null(d2.FinalPreviewModelId);
        Assert.Equal("qwen2.5-0.5b-instruct-q4_k_m", d2.ChosenPolishModelId);
        Assert.True(d2.PreviewDowngraded);

        // 3) Qwen3-ASR（限 2048MB）+ 润色仍超限（2199MB > 2048MB）：自动关闭轻度润色
        var d3 = SelfTest.DecidePolishAndPreview(
            "qwen3-asr-0.6b", null,
            new[]
            {
                new PolishTestRecord { ModelId = "qwen2.5-0.5b-instruct-q4_k_m", FinalModelId = "qwen3-asr-0.6b", Median40CharSeconds = 0.40, CombinedPeakMemoryMb = 2199, CombinedWithPreviewPeakMemoryMb = 2199, Ok = true },
            });
        Assert.Null(d3.ChosenPolishModelId);
        Assert.False(d3.PreviewDowngraded);

        // 4) 耗时超过 2.0s 门槛：自动关闭轻度润色，保留原有预览决策
        var d4 = SelfTest.DecidePolishAndPreview(
            "sensevoice-small", "streaming-zipformer-zh",
            new[]
            {
                new PolishTestRecord { ModelId = "qwen2.5-0.5b-instruct-q4_k_m", FinalModelId = "sensevoice-small", Median40CharSeconds = 2.35, CombinedPeakMemoryMb = 832, CombinedWithPreviewPeakMemoryMb = 1049, Ok = true },
            });
        Assert.Equal("streaming-zipformer-zh", d4.FinalPreviewModelId);
        Assert.Null(d4.ChosenPolishModelId);

        // 5) v1.3.0 高精度 1.5B SFT 润色模型（含 GUI 常驻约 1580MB ≤ 2048MB）：与 SenseVoice 搭配按 2.0GB 上限放行，超 2048MB 仍熔断
        Assert.Equal(4, new AppConfig().PolishShortTextThreshold);
        Assert.Equal(SelfTest.MaxFastAsrPolishMemoryMb, SelfTest.PolishMemoryLimitMb("sensevoice-small", "qwen2.5-0.5b-instruct-q4_k_m"));
        Assert.Equal(SelfTest.MaxCombinedPolishMemoryMb, SelfTest.PolishMemoryLimitMb("sensevoice-small", "qwen2.5-1.5b-asr-correct-q4_k_m"));
        var d5 = SelfTest.DecidePolishAndPreview(
            "sensevoice-small", null,
            new[]
            {
                new PolishTestRecord { ModelId = "qwen2.5-1.5b-asr-correct-q4_k_m", FinalModelId = "sensevoice-small", Median40CharSeconds = 0.86, CombinedPeakMemoryMb = 1580, CombinedWithPreviewPeakMemoryMb = 1580, Ok = true },
            });
        Assert.Equal("qwen2.5-1.5b-asr-correct-q4_k_m", d5.ChosenPolishModelId);
        Assert.False(d5.PreviewDowngraded);
    }

    [Trait("Category", "SlowModel")]
    [Fact] // FR-45 / FR-46 / FR-48 真实 GGUF 冒烟：Lookup 加速、禁用思考模式、超时中止回调生效
    public void FR45_FR46_FR48_RealPolisher_LookupAndTimeout()
    {
        if (TestEnv.ModelsDir == null) { Console.WriteLine("      未执行：无模型目录"); return; }
        var installed = PolishModelCatalog.Installed(TestEnv.ModelsDir);
        if (installed.Count == 0) { Console.WriteLine("      未执行：未安装轻度润色 GGUF 模型"); return; }
        var model = installed.FirstOrDefault(m => m.Id == PolishModelCatalog.Qwen25_05B.Id) ?? installed[0];
        using var polisher = new LlamaTextPolisher(model, TestEnv.ModelsDir, Hardware.DefaultThreads);

        var input = "就是说我这边觉得呢可能还是得先找一下那个资产财务部核对一下两金压降的数据吧";
        var off = polisher.Polish(input, new PolishOptions { LookupDecoding = false, TimeoutMs = 8000 });
        var on = polisher.Polish(input, new PolishOptions { LookupDecoding = true, TimeoutMs = 8000 });
        Assert.True(off.Ok, off.Error ?? "off failed");
        Assert.True(on.Ok, on.Error ?? "on failed");
        Assert.DoesNotContain("<think>", on.Text);
        // Lookup 投机解码（批量 GEMM）与逐 token 贪心（单行 GEMV）仅在极近 logit 边界处可有微小浮点差异，核心语义应高度一致（CER <= 10%）
        var diffCer = ErrorRate.Compute(off.Text, on.Text).Rate;
        Assert.True(diffCer <= 0.10, $"Lookup 与普通解码差异过大 CER={diffCer:P1}: off={off.Text} | on={on.Text}");
        Assert.True(on.ForwardPasses < off.ForwardPasses, $"Lookup 步数 {on.ForwardPasses} 未少于普通解码 {off.ForwardPasses}");
        Console.WriteLine($"      [{model.Id}] off={off.ElapsedMs:F0}ms({off.ForwardPasses}步) on={on.ElapsedMs:F0}ms({on.ForwardPasses}步, 采纳{on.DraftAcceptedTokens}/{on.DraftProposedTokens}) -> {on.Text}");

        // FR-48 超时熔断验证（极短超时应迅速中止推理）
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var to = polisher.Polish(input + input, new PolishOptions { LookupDecoding = false, TimeoutMs = 15 });
        sw.Stop();
        Assert.True(to.TimedOut || sw.ElapsedMilliseconds < 2000, $"timeout={to.TimedOut} elapsed={sw.ElapsedMilliseconds}ms");
    }

    [Trait("Category", "SlowModel")]
    [Fact] // R-03 / R-04 / R-05 真实 1.5B SFT 端到端管线：前置词库容错 + 本机自学习 + 护栏保真
    public void R03_R04_R05_RealPipeline_TreasuryAndLearnedTermsEndToEnd()
    {
        if (TestEnv.ModelsDir == null || !TestEnv.HasVad || !TestEnv.TestWavs().Any()) { Console.WriteLine("      未执行"); return; }
        var sft = PolishModelCatalog.Resolve(TestEnv.ModelsDir, PolishModelCatalog.AsrCorrector_15B.Id);
        if (sft == null) { Console.WriteLine("      未执行：未安装 1.5B SFT 模型"); return; }

        var wav = WavFile.Read16k(TestEnv.TestWavs().First().Wav);
        using var polisher = new LlamaTextPolisher(sft, TestEnv.ModelsDir, Hardware.DefaultThreads);

        // 模拟 R-04 学到新专词“华东财资数据中台”（2 次自动晋升），并叠加司库默认热词
        var dir = TestEnv.TempDir();
        var learned = new LearnedLexiconService(Path.Combine(dir, "learned.json"));
        learned.SetEnabled(true);
        learned.ObserveFinalText("请登录华东财资数据中台查看明细。");
        learned.ObserveFinalText("下午继续使用华东财资数据中台。");
        Assert.Contains("华东财资数据中台", learned.ActiveSafeHotwords);

        var hotwords = new[] { "司库国资监管平台", "司库体系", "国资监管平台" }.Concat(learned.ActiveSafeHotwords);
        var lex = new Lexicon(hotwords, Array.Empty<ReplaceRule>());
        var post = new TextPostProcessor(lex, new PostProcessOptions());
        var fakeRec = new FakeRecognizer();
        var pipe = new RecognitionPipeline(fakeRec, new VadSegmenter(ModelCatalog.VadPath(TestEnv.ModelsDir)), post, polisher,
            new PipelinePolishConfig { Enabled = true, ShortTextThreshold = 4, TimeoutMs = 8000, LookupDecoding = true, DynamicCandidateInjection = true });
        pipe.UpdateCandidatePool(learned.ActiveTerms.Concat(new[] { "司库" }));

        var cases = new (string Raw, string MustContain, string MustNotContain, bool ExpectPolishApplied)[]
        {
            ("那个请把私募国资监管平台的资金数据发我一下", "司库国资监管平台", "私募", false),
            ("请把丝库国资监管平台的资金数据发我一下", "司库国资监管平台", "支行", false),
            ("请核对一下国资委私募体系的账户直联报表", "司库体系", "私募", false),
            ("请把私募基金的备案材料发我一下", "私募基金", "司库", true),
            ("请把华东才字数据中台的报表发我一下", "华东财资数据中台", "才字", false),
        };
        foreach (var (raw, must, forbid, expectPolish) in cases)
        {
            fakeRec.Impl = _ => raw;
            var r = pipe.Process(wav);
            Console.WriteLine($"      [R03-05 管线] {r.PolishMs:F0}ms({r.PolishNote}) {raw} -> {r.FinalText}");
            Assert.Equal(RecognitionStatus.Ok, r.Status);
            if (expectPolish)
            {
                Assert.True(r.PolishApplied, $"note={r.PolishNote}");
                Assert.False(r.PolishFallback, $"fallback={r.PolishNote}");
            }
            Assert.Contains(must, r.FinalText);
            Assert.DoesNotContain(forbid, r.FinalText);
        }
    }

    [Trait("Category", "SlowModel")]
    [Fact] // FR-44 / FR-49 / FR-51 真实首选模型（Qwen2.5-0.5B）端到端管线冒烟 + 超长段切块校验
    public void FR44_FR49_RealPipeline_Qwen25EndToEnd()
    {
        if (TestEnv.ModelsDir == null || !TestEnv.HasVad || !TestEnv.TestWavs().Any()) { Console.WriteLine("      未执行"); return; }
        var pm = PolishModelCatalog.Resolve(TestEnv.ModelsDir, PolishModelCatalog.Qwen25_05B.Id);
        if (pm == null) { Console.WriteLine("      未执行：未安装首选润色模型 Qwen2.5-0.5B"); return; }

        // 验证超长段切块（SplitForPolish）不丢字
        var longText = string.Join("", Enumerable.Range(1, 10).Select(i => $"第{i}条建议是请资产财务部在十一月二十日前完成两金压降核对工作。"));
        var chunks = RecognitionPipeline.SplitForPolish(longText, 100);
        Assert.True(chunks.Count >= 3, $"chunks={chunks.Count}");
        Assert.Equal(longText, string.Concat(chunks));

        using var polisher = new LlamaTextPolisher(pm, TestEnv.ModelsDir, Hardware.DefaultThreads);
        var wav = WavFile.Read16k(TestEnv.TestWavs().First().Wav);
        var raw = "就是说我这边觉得呢可能还是得先找一下那个资产财务部核对一下两金压降的数据吧";
        var lex = Lexicon.Merge(new[] { "资产财务部", "两金压降" }, Array.Empty<ReplaceRule>(), Array.Empty<string>(), Array.Empty<ReplaceRule>());
        var post = new TextPostProcessor(lex, new PostProcessOptions());
        var p = new RecognitionPipeline(new FakeRecognizer { Impl = _ => raw }, new VadSegmenter(ModelCatalog.VadPath(TestEnv.ModelsDir)), post, polisher,
            new PipelinePolishConfig { Enabled = true, ShortTextThreshold = 12, TimeoutMs = 4000, LookupDecoding = true });
        var r = p.Process(wav);
        Assert.Equal(RecognitionStatus.Ok, r.Status);
        Assert.True(r.PolishApplied, $"note={r.PolishNote}");
        Assert.False(r.PolishFallback);
        Assert.Contains("资产财务部", r.FinalText);
        Assert.Contains("两金压降", r.FinalText);
        Assert.Contains("就是说", r.RuleDraftText);
        Assert.DoesNotContain("就是说", r.FinalText);
        Console.WriteLine($"      [真实管线 Qwen2.5] polish={r.PolishMs:F0}ms final={r.FinalText}");
    }
}

public class V160Tier1CoreTests
{
    [Fact] // v1.6.0 T1-4 剪贴板自适应恢复延时边界与防整数溢出
    public void T1_4_AdaptivePasteRestoreDelay_BoundariesAndOverflow()
    {
        Assert.Equal(300, VoiceInput.Platform.TextInserter.ComputePasteRestoreDelayMs(-100));
        Assert.Equal(300, VoiceInput.Platform.TextInserter.ComputePasteRestoreDelayMs(0));
        Assert.Equal(300, VoiceInput.Platform.TextInserter.ComputePasteRestoreDelayMs(199));
        Assert.Equal(350, VoiceInput.Platform.TextInserter.ComputePasteRestoreDelayMs(200));
        Assert.Equal(400, VoiceInput.Platform.TextInserter.ComputePasteRestoreDelayMs(400));
        Assert.Equal(550, VoiceInput.Platform.TextInserter.ComputePasteRestoreDelayMs(1000));
        Assert.Equal(600, VoiceInput.Platform.TextInserter.ComputePasteRestoreDelayMs(1200));
        Assert.Equal(600, VoiceInput.Platform.TextInserter.ComputePasteRestoreDelayMs(50000));
        Assert.Equal(600, VoiceInput.Platform.TextInserter.ComputePasteRestoreDelayMs(int.MaxValue));
    }

    [Fact] // v1.6.0 T1-1/T1-3/T1-4 配置向后兼容、策略合并与进程名校验
    public void T1_4_ConfigBackwardsCompat_PunctuationParagraphAndProcessRules()
    {
        // 旧版配置仅有 removeTrailingPeriod: true 时自动迁移至 punctuationMode = "no_trailing"
        var legacyNode = (System.Text.Json.Nodes.JsonObject)System.Text.Json.Nodes.JsonNode.Parse("""
            { "removeTrailingPeriod": true }
        """)!;
        var legacyCfg = ConfigService.FromJsonLenient(legacyNode);
        Assert.Equal("no_trailing", legacyCfg.PunctuationMode);
        Assert.Equal(PunctuationMode.NoTrailing, legacyCfg.EffectivePunctuationMode);
        Assert.True(legacyCfg.RemoveTrailingPeriod);

        // 新版配置字段完整解析且同步 removeTrailingPeriod
        var newNode = (System.Text.Json.Nodes.JsonObject)System.Text.Json.Nodes.JsonNode.Parse("""
            {
              "punctuationMode": "space_instead",
              "paragraphMode": "auto",
              "formatNumberGroups": true,
              "normalizeEnglishCase": false,
              "insertMethodByProcess": {
                "wps": "typing",
                "C:\\evil\\bad.exe": "typing",
                "notepad.exe": "invalid_mode"
              }
            }
        """)!;
        var newCfg = ConfigService.FromJsonLenient(newNode);
        Assert.Equal("space_instead", newCfg.PunctuationMode);
        Assert.Equal(PunctuationMode.SpaceInstead, newCfg.EffectivePunctuationMode);
        Assert.False(newCfg.RemoveTrailingPeriod);
        Assert.Equal("auto", newCfg.ParagraphMode);
        Assert.Equal(ParagraphMode.Auto, newCfg.EffectiveParagraphMode);
        Assert.True(newCfg.FormatNumberGroups);
        Assert.False(newCfg.NormalizeEnglishCase);
        Assert.Equal("typing", newCfg.InsertMethodFor("wps.exe"));
        Assert.Equal("typing", newCfg.InsertMethodFor("WPS"));
        Assert.Equal(1, newCfg.InsertMethodByProcess.Count); // 非法路径与非法模式已被清洗

        // 非法标点/分段值安全回退默认值
        var badNode = (System.Text.Json.Nodes.JsonObject)System.Text.Json.Nodes.JsonNode.Parse("""
            { "punctuationMode": "weird", "paragraphMode": "unknown" }
        """)!;
        var badCfg = ConfigService.FromJsonLenient(badNode);
        Assert.Equal("full", badCfg.PunctuationMode);
        Assert.Equal("compact", badCfg.ParagraphMode);

        // 旧版企业策略只锁 removeTrailingPeriod=true 时同样作用于 punctuationMode
        var policy = new PolicyConfig
        {
            Locked = new() { "removeTrailingPeriod" },
            Values = (System.Text.Json.Nodes.JsonObject)System.Text.Json.Nodes.JsonNode.Parse("""{"removeTrailingPeriod": true}""")!,
        };
        var merged = ConfigService.Merge(new AppConfig { PunctuationMode = "full" }, policy);
        Assert.Equal("no_trailing", merged.PunctuationMode);
        Assert.True(merged.RemoveTrailingPeriod);

        // 进程名校验对抗用例
        Assert.Equal("wps.exe", AppConfig.NormalizeProcessName("  wps  "));
        Assert.Equal("WINWORD.EXE", AppConfig.NormalizeProcessName("WINWORD.EXE"));
        foreach (var bad in new[] { null, "", "   ", ".exe", "..exe", "a/b.exe", @"C:\a.exe", "a*b.exe", "bad\nname" })
            Assert.Null(AppConfig.NormalizeProcessName(bad));
    }

    [Trait("Category", "SlowModel")]
    [Fact] // v1.6.0 T1-1/T1-2 标点策略与 ITN 在 1.5B 智能文字整理之后统一生效（FR-49 一致性）
    public void T1_1_PipelineIntegration_PunctuationAndItnApplyAfterPolish()
    {
        if (!TestEnv.HasVad || !TestEnv.TestWavs().Any()) { Console.WriteLine("      未执行：缺少 VAD 模型或测试音频"); return; }
        var wav = WavFile.Read16k(TestEnv.TestWavs().First().Wav);
        var fakeRec = new FakeRecognizer { Impl = _ => "那个请通知张三，电话幺三八一二三四五六七八，预算三点一四万元，上午10:30在oa开会。" };
        var polisher = new FakePolisher
        {
            Impl = (_, _, _) => new PolishCallResult
            {
                Text = "请通知张三，电话幺三八一二三四五六七八，预算三点一四万元，上午10:30在oa开会。",
                ElapsedMs = 10,
            },
        };
        var post = new TextPostProcessor(Lexicon.Empty, new PostProcessOptions
        {
            Punctuation = PunctuationMode.SpaceInstead,
            FormatNumberGroups = false,
            NormalizeEnglishCase = true,
        });
        var pipe = new RecognitionPipeline(fakeRec, new VadSegmenter(ModelCatalog.VadPath(TestEnv.ModelsDir!)), post, polisher,
            new PipelinePolishConfig { Enabled = true, ShortTextThreshold = 4, TimeoutMs = 4000, LookupDecoding = true });
        var r = pipe.Process(wav);
        Assert.Equal(RecognitionStatus.Ok, r.Status);
        Assert.True(r.PolishApplied);
        Assert.Equal("请通知张三 电话13812345678 预算3.14万元 上午10:30在OA开会", r.FinalText);
    }
}

public class V170PriorityACoreTests
{
    [Trait("Category", "SlowModel")]
    [Fact] // v1.7.0 G-01 >20s 后台预润色跨段拼接：SpaceInstead 不补逗号、NoTrailing 不丢中间句号、AutoParagraph 跨段正常分段、问句不被误杀
    public void G01_MultiSegmentPrePolish_CrossSegmentFormattingAndQuestionSafety()
    {
        if (!TestEnv.HasVad || !TestEnv.TestWavs().Any()) { Console.WriteLine("      未执行：缺少 VAD 模型或测试音频"); return; }
        var wav = WavFile.Read16k(TestEnv.TestWavs().First().Wav);
        var vad = new VadSegmenter(ModelCatalog.VadPath(TestEnv.ModelsDir!));

        // 1) SpaceInstead 跨预润色段：段间不应残余中文逗号，且小数/时间受保护
        {
            var pol = new FakePolisher { Impl = (raw, _, _) => new PolishCallResult { Text = raw, ElapsedMs = 5 } };
            var post = new TextPostProcessor(Lexicon.Empty, new PostProcessOptions { Punctuation = PunctuationMode.SpaceInstead });
            var pipe = new RecognitionPipeline(new FakeRecognizer(), vad, post, pol, new PipelinePolishConfig { Enabled = true, ShortTextThreshold = 4 });
            var acc = new RecognitionPipeline.RecognizedParts { Chunks = 2, SpeechSeconds = 25 };
            acc.Texts.Add("张三，预算三点一四万元。"); acc.Joins.Add(JoinKind.Natural);
            Assert.True(pipe.PrePolishPending(acc, default));
            acc.Texts.Add("上午10:30在oa开会。"); acc.Joins.Add(JoinKind.Natural);
            var r = pipe.Compose(acc, 16000 * 25);
            Assert.Equal("张三 预算3.14万元 上午10:30在OA开会", r.FinalText);
            Assert.DoesNotContain("，", r.FinalText);
        }

        // 2) NoTrailing 跨预润色段：前序段保留句号，仅去掉全句最末尾标点
        {
            var pol = new FakePolisher { Impl = (raw, _, _) => new PolishCallResult { Text = raw, ElapsedMs = 5 } };
            var post = new TextPostProcessor(Lexicon.Empty, new PostProcessOptions { Punctuation = PunctuationMode.NoTrailing });
            var pipe = new RecognitionPipeline(new FakeRecognizer(), vad, post, pol, new PipelinePolishConfig { Enabled = true, ShortTextThreshold = 4 });
            var acc = new RecognitionPipeline.RecognizedParts { Chunks = 2, SpeechSeconds = 25 };
            acc.Texts.Add("今天上午完成了风险排查。"); acc.Joins.Add(JoinKind.Natural);
            Assert.True(pipe.PrePolishPending(acc, default));
            acc.Texts.Add("下午同步给相关业务部门。"); acc.Joins.Add(JoinKind.Natural);
            var r = pipe.Compose(acc, 16000 * 25);
            Assert.Equal("今天上午完成了风险排查。下午同步给相关业务部门", r.FinalText);
        }

        // 3) AutoParagraph 跨预润色段：前序段与尾段拼接后统一执行智能分段
        {
            var pol = new FakePolisher { Impl = (raw, _, _) => new PolishCallResult { Text = raw, ElapsedMs = 5 } };
            var post = new TextPostProcessor(Lexicon.Empty, new PostProcessOptions { Paragraph = ParagraphMode.Auto });
            var pipe = new RecognitionPipeline(new FakeRecognizer(), vad, post, pol, new PipelinePolishConfig { Enabled = true, ShortTextThreshold = 4 });
            var acc = new RecognitionPipeline.RecognizedParts { Chunks = 2, SpeechSeconds = 25 };
            acc.Texts.Add("关于本次系统升级我有两点意见。第一，预算严格控制在十万元以内。"); acc.Joins.Add(JoinKind.Natural);
            Assert.True(pipe.PrePolishPending(acc, default));
            acc.Texts.Add("第二，本周五之前必须完成全量联调。"); acc.Joins.Add(JoinKind.Natural);
            var r = pipe.Compose(acc, 16000 * 25);
            var lines = r.FinalText.Split('\n');
            Assert.Equal(3, lines.Length);
            Assert.Equal("关于本次系统升级我有两点意见。", lines[0]);
            Assert.Equal("第一，预算严格控制在10万元以内。", lines[1]);
            Assert.Equal("第二，本周五之前必须完成全量联调。", lines[2]);
        }

        // 4) 对抗：问句仅靠末尾“？”标识 + SpaceInstead/NoTrailing 时，护栏绝不误判为 QuestionAnswered 回退
        {
            var fakeRec = new FakeRecognizer { Impl = _ => "那个明天上午十点在会议室开会？" };
            var pol = new FakePolisher { Impl = (_, _, _) => new PolishCallResult { Text = "明天上午十点在会议室开会？", ElapsedMs = 5 } };
            var post = new TextPostProcessor(Lexicon.Empty, new PostProcessOptions { Punctuation = PunctuationMode.NoTrailing });
            var pipe = new RecognitionPipeline(fakeRec, vad, post, pol, new PipelinePolishConfig { Enabled = true, ShortTextThreshold = 4 });
            var r = pipe.Process(wav);
            Assert.True(r.PolishApplied, $"note={r.PolishNote}");
            Assert.False(r.PolishFallback);
            Assert.Equal("明天上午十点在会议室开会", r.FinalText);
        }
    }

    [Trait("Category", "SlowModel")]
    [Fact] // v1.7.0 G-01 管线端到端验证：1.5B 热词微偏被精准锚定回写，不再整句回退丢弃去废话成果
    public void G01_Pipeline_HotwordAlteredRescuedWithoutDroppingFillerCleanup()
    {
        if (!TestEnv.HasVad || !TestEnv.TestWavs().Any()) { Console.WriteLine("      未执行"); return; }
        var wav = WavFile.Read16k(TestEnv.TestWavs().First().Wav);
        var lex = new Lexicon(new[] { "司库国资监管平台" }, Array.Empty<ReplaceRule>());
        var fakeRec = new FakeRecognizer { Impl = _ => "那个请把私募国资监管平台的资金数据发我一下" };
        // 模拟 1.5B 成功去掉了“那个”并补了句号，但误把热词拆成“司库、国资监管平台”
        var pol = new FakePolisher
        {
            Impl = (_, _, _) => new PolishCallResult { Text = "请把司库、国资监管平台的资金数据发我一下。", ElapsedMs = 15 },
        };
        var pipe = new RecognitionPipeline(fakeRec, new VadSegmenter(ModelCatalog.VadPath(TestEnv.ModelsDir!)),
            new TextPostProcessor(lex, new PostProcessOptions()), pol,
            new PipelinePolishConfig { Enabled = true, ShortTextThreshold = 4 });
        var r = pipe.Process(wav);
        Assert.Equal(RecognitionStatus.Ok, r.Status);
        Assert.True(r.PolishApplied, $"note={r.PolishNote}");
        Assert.False(r.PolishFallback, $"note={r.PolishNote}");
        Assert.Equal("请把司库国资监管平台的资金数据发我一下。", r.FinalText);
    }

    [Trait("Category", "SlowModel")]
    [Fact] // v1.7.0 G-02 增量定稿实时预览回调 + 零钩子原稿快捷键组合校验
    public void G02_IncrementalLivePreview_AndRawDraftHotkeyCombos()
    {
        // 1) 零钩子组合键纯函数判定（含互斥修饰键对抗）
        bool Sim(int vk, params int[] down) => Array.IndexOf(down, vk) >= 0;
        const int CTRL = 0x11, ALT = 0x12, SHIFT = 0x10, Z = 0x5A, BACK = 0x08;
        Assert.True(VoiceInput.Platform.HotkeyPoller.IsRawDraftComboDown("Ctrl+Alt+Z", vk => Sim(vk, CTRL, ALT, Z)));
        Assert.False(VoiceInput.Platform.HotkeyPoller.IsRawDraftComboDown("Ctrl+Alt+Z", vk => Sim(vk, CTRL, Z))); // 普通 Ctrl+Z 绝不触发
        Assert.False(VoiceInput.Platform.HotkeyPoller.IsRawDraftComboDown("Ctrl+Alt+Z", vk => Sim(vk, CTRL, ALT, SHIFT, Z)));
        Assert.True(VoiceInput.Platform.HotkeyPoller.IsRawDraftComboDown("Ctrl+Shift+Z", vk => Sim(vk, CTRL, SHIFT, Z)));
        Assert.True(VoiceInput.Platform.HotkeyPoller.IsRawDraftComboDown("Ctrl+Shift+Backspace", vk => Sim(vk, CTRL, SHIFT, BACK)));
        Assert.False(VoiceInput.Platform.HotkeyPoller.IsRawDraftComboDown("", vk => Sim(vk, CTRL, ALT, Z)));

        // 2) 增量会话说话期间实时发出 SegmentCommitted 预览文本
        if (!TestEnv.HasVad || !TestEnv.TestWavs().Any()) { Console.WriteLine("      未执行：缺少 VAD 模型或测试音频"); return; }
        var wav = WavFile.Read16k(TestEnv.TestWavs().First().Wav);
        var parts = new List<float[]>();
        double sec = 0;
        while (sec < 18) { parts.Add(wav); parts.Add(AudioUtil.Silence(0.9)); sec += wav.Length / 16000.0 + 0.9; }
        var audio = AudioUtil.Concat(parts);

        int idx = 0;
        var fakeRec = new FakeRecognizer { Impl = _ => $"第{++idx}段识别文本" };
        var pipe = new RecognitionPipeline(fakeRec, new VadSegmenter(ModelCatalog.VadPath(TestEnv.ModelsDir!)), new TextPostProcessor(Lexicon.Empty, new PostProcessOptions()));
        var previews = new List<string>();
        int avail = 0;
        bool done = false;
        using var session = new IncrementalSession(pipe, from =>
        {
            if (Volatile.Read(ref done)) return null;
            int a = Volatile.Read(ref avail);
            return from >= a ? Array.Empty<float>() : audio.AsSpan(from, a - from).ToArray();
        }) { PollMs = 10 };
        session.SegmentCommitted += p => { lock (previews) previews.Add(p); };
        session.Start();
        while (avail < audio.Length) { Thread.Sleep(10); Volatile.Write(ref avail, Math.Min(audio.Length, avail + 16000)); }
        var dl = DateTime.UtcNow.AddSeconds(5);
        while (session.SegmentsWhileSpeaking < 1 && DateTime.UtcNow < dl) Thread.Sleep(25);
        Volatile.Write(ref done, true);
        var final = session.Finish(audio);
        Assert.Equal(RecognitionStatus.Ok, final.Status);
        Assert.True(previews.Count >= 1, "说话过程中未推送增量实时预览");
        Assert.Contains("第1段识别文本", previews[0]);
    }

    [Trait("Category", "SlowModel")]
    [Fact] // v1.7.0 G-03 音频前级预处理（高通去直流/50Hz、低音量软 AGC、纯静音/平稳底噪免疫、NaN/削波防御）
    public void G03_AudioPreprocessor_HpfQuietMicBoostSilenceImmunityAndNaNSafety()
    {
        // 1) 高通滤除直流偏置与 50Hz 工频交流哼声
        var hum = new float[16000];
        for (int i = 0; i < hum.Length; i++)
            hum[i] = 0.25f + 0.20f * MathF.Sin(2f * MathF.PI * 50f * i / 16000f);
        var humRes = AudioPreprocessor.ProcessWithStats(hum);
        Assert.True(AudioUtil.Rms(humRes.Output) < AudioUtil.Rms(hum) * 0.45f,
            $"50Hz+DC 未有效衰减: before={AudioUtil.Rms(hum):F3} after={AudioUtil.Rms(humRes.Output):F3}");

        // 2) 纯静音与微弱环境底噪绝不放大（保证不误触发 Silero VAD）
        var silRes = AudioPreprocessor.ProcessWithStats(AudioUtil.Silence(2));
        Assert.Equal(1f, silRes.AppliedGain);
        var rnd = new Random(42);
        var faintNoise = Enumerable.Range(0, 32000).Select(_ => (float)(rnd.NextDouble() - 0.5) * 0.002f).ToArray();
        var faintRes = AudioPreprocessor.ProcessWithStats(faintNoise);
        Assert.Equal(1f, faintRes.AppliedGain);

        // 3) 较强平稳白噪声（无语音动态起伏）也不放大
        var flatNoise = Enumerable.Range(0, 32000).Select(_ => (float)(rnd.NextDouble() - 0.5) * 0.04f).ToArray();
        var flatRes = AudioPreprocessor.ProcessWithStats(flatNoise);
        Assert.Equal(1f, flatRes.AppliedGain);

        // 4) 低音量麦克风语音（1s 安静 + 1s 轻声 400Hz 正弦）自动柔和提亮至目标区间，且不篡改原数组
        var quiet = new float[32000];
        for (int i = 0; i < 16000; i++) quiet[i] = (float)(rnd.NextDouble() - 0.5) * 0.001f;
        for (int i = 16000; i < 32000; i++) quiet[i] = 0.02f * MathF.Sin(2f * MathF.PI * 400f * i / 16000f);
        var quietCopy = (float[])quiet.Clone();
        var qRes = AudioPreprocessor.ProcessWithStats(quiet);
        Assert.True(qRes.AppliedGain > 3.0f, $"gain={qRes.AppliedGain:F2}");
        float boostedSpeechRms = AudioUtil.Rms(qRes.Output.AsSpan(16000, 16000));
        Assert.True(boostedSpeechRms >= 0.07f && boostedSpeechRms <= 0.14f, $"boostedRms={boostedSpeechRms:F3}");
        Assert.Equal(quietCopy, quiet); // 原数组未被原地篡改

        // 5) 正常音量语音保持 1.0x 不变
        var normal = new float[32000];
        for (int i = 16000; i < 32000; i++) normal[i] = 0.18f * MathF.Sin(2f * MathF.PI * 400f * i / 16000f);
        Assert.Equal(1f, AudioPreprocessor.ProcessWithStats(normal).AppliedGain);

        // 6) 对抗：NaN / +Infinity / -Infinity / 极端脉冲安全消毒且软限幅在 [-1, 1]
        var hostile = new float[1000];
        hostile[0] = float.NaN; hostile[1] = float.PositiveInfinity; hostile[2] = float.NegativeInfinity;
        hostile[10] = 50f; hostile[11] = -50f;
        var hOut = AudioPreprocessor.Process(hostile);
        foreach (var v in hOut)
        {
            Assert.False(float.IsNaN(v) || float.IsInfinity(v));
            Assert.True(v >= -1f && v <= 1f);
        }

        // 7) 端到端开启预处理后，纯噪声输入仍被 VAD 拦截为 NoSpeech（0 识别调用）
        if (TestEnv.HasVad)
        {
            var fakeRec = new FakeRecognizer();
            var pipe = new RecognitionPipeline(fakeRec, new VadSegmenter(ModelCatalog.VadPath(TestEnv.ModelsDir!)),
                new TextPostProcessor(Lexicon.Empty, new PostProcessOptions()))
            {
                AudioPreprocessEnabled = true,
            };
            Assert.Equal(RecognitionStatus.NoSpeech, pipe.Process(faintNoise).Status);
            Assert.Equal(0, fakeRec.Calls);
        }
    }

    [Fact] // v1.7.0 配置默认值与非法值回退校验
    public void G01_G02_G03_ConfigValidation_LanguagePreprocessAndRawDraftHotkey()
    {
        var def = new AppConfig();
        Assert.Equal("zh", def.RecognitionLanguage);
        Assert.True(def.AudioPreprocessEnabled);
        Assert.Equal("Ctrl+Alt+Z", def.RawDraftHotkey);

        var okNode = (System.Text.Json.Nodes.JsonObject)System.Text.Json.Nodes.JsonNode.Parse("""
            { "recognitionLanguage": "auto", "audioPreprocessEnabled": false, "rawDraftHotkey": "" }
        """)!;
        var okCfg = ConfigService.FromJsonLenient(okNode);
        Assert.Equal("auto", okCfg.RecognitionLanguage);
        Assert.False(okCfg.AudioPreprocessEnabled);
        Assert.Equal("", okCfg.RawDraftHotkey);

        var badNode = (System.Text.Json.Nodes.JsonObject)System.Text.Json.Nodes.JsonNode.Parse("""
            { "recognitionLanguage": "klingon", "rawDraftHotkey": "Ctrl+Alt+Delete" }
        """)!;
        var badCfg = ConfigService.FromJsonLenient(badNode);
        Assert.Equal("zh", badCfg.RecognitionLanguage);
        Assert.Equal("Ctrl+Alt+Z", badCfg.RawDraftHotkey);
    }
}

public class V180UiAndHistoryTests
{
    [Fact] // v1.8.0 豆包深黑 20 柱 60fps 声波包络：零分配 Span 写入、对称边缘收敛、对抗浮点值钳位与 Reset
    public void V180_DoubaoWaveEnvelope_ZeroAlloc20BarsAndAdversarialClamping()
    {
        var env = new DoubaoWaveEnvelope();
        var buf = new double[DoubaoWaveEnvelope.BarCount];

        // 1) 对抗非法输入：NaN / +Infinity / -Infinity / 负数 / 超大爆音
        foreach (var bad in new[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity, -10f, 0f, 100f })
        {
            env.FillHeights(bad, buf, minHeight: 3.2, maxHeight: 21.5);
            for (int i = 0; i < buf.Length; i++)
            {
                Assert.True(double.IsFinite(buf[i]), $"bar[{i}] non-finite for rms={bad}");
                Assert.True(buf[i] >= 3.2 && buf[i] <= 21.5, $"bar[{i}]={buf[i]} out of [3.2, 21.5]");
            }
        }

        // 2) 非法 min/max 参数防御 + 缓冲区不足抛 ArgumentException
        env.FillHeights(0.15f, buf, minHeight: double.NaN, maxHeight: double.PositiveInfinity);
        foreach (var h in buf) Assert.True(double.IsFinite(h) && h >= 1.0);
        Assert.Throws<ArgumentException>(() => env.FillHeights(0.1f, new double[5]));

        // 3) 真实语音激励下：中间主峰显著高于最两侧微圆点（复现豆包声波形态）
        env.Reset();
        for (int frame = 0; frame < 30; frame++)
            env.FillHeights(0.25f, buf, minHeight: 3.2, maxHeight: 21.5);
        double edgeAvg = (buf[0] + buf[19]) * 0.5;
        double centerPeak = Math.Max(buf[9], buf[10]);
        Assert.True(centerPeak > edgeAvg + 5.0, $"center={centerPeak:F2} edge={edgeAvg:F2}");

        // 4) Reset 后回到低幅静默状态
        env.Reset();
        env.FillHeights(0f, buf, minHeight: 3.2, maxHeight: 21.5);
        foreach (var h in buf) Assert.True(h <= 5.0, $"expected calm after Reset, got {h:F2}");
    }

    [Fact] // v1.8.0 历史记录单条删除（RemoveAt）：持久化落盘、事件触发与越界/关闭态防御
    public void V180_HistoryStore_RemoveAtPersistenceAndBoundsDefense()
    {
        var dir = TestEnv.TempDir();
        var file = Path.Combine(dir, "history.json");
        var store = new HistoryStore(file);

        // 未启用时调用 RemoveAt 静默返回 false
        Assert.False(store.RemoveAt(0));

        int changes = 0;
        store.Changed += () => changes++;
        store.SetEnabled(true);
        store.Add("口语一", "成文一。");
        store.Add("口语二", "成文二。");
        store.Add("口语三", "成文三。");
        Assert.Equal(3, store.Items.Count);

        // 越界拦截
        Assert.False(store.RemoveAt(-1));
        Assert.False(store.RemoveAt(3));
        Assert.Equal(3, store.Items.Count);

        // 删除中间项，校验事件与顺序
        int before = changes;
        Assert.True(store.RemoveAt(1));
        Assert.True(changes > before);
        Assert.Equal(2, store.Items.Count);
        Assert.Equal("成文一。", store.Items[0].FinalText);
        Assert.Equal("成文三。", store.Items[1].FinalText);

        // 重新从磁盘加载，验证持久化生效
        var reloaded = new HistoryStore(file);
        reloaded.SetEnabled(true);
        Assert.Equal(2, reloaded.Items.Count);
        Assert.Equal("成文一。", reloaded.Items[0].FinalText);
        Assert.Equal("成文三。", reloaded.Items[1].FinalText);

        // 删空剩余项
        Assert.True(reloaded.RemoveAt(1));
        Assert.True(reloaded.RemoveAt(0));
        Assert.Equal(0, reloaded.Items.Count);
        Assert.False(reloaded.RemoveAt(0));
    }
}

public class V190ComplexSceneAndUxTests
{
    [Trait("Category", "SlowModel")]
    [Fact] // v1.9.0 峰值安全防削波 + 嘈杂环境 STFT 抑噪不放大底噪 + 轻声/嘈杂真实 SenseVoice 端到端识别稳定度
    public void V190_ComplexAudio_NoisyAndQuietSpeechStabilityEndToEnd()
    {
        var rnd = new Random(190);

        // 1) 峰值安全软 AGC：轻声语音中夹杂突发高尖峰时，增益受 0.85/Peak 严格限制，零削波失真
        var spiked = new float[32000];
        for (int i = 0; i < 16000; i++) spiked[i] = (float)(rnd.NextDouble() - 0.5) * 0.001f;
        for (int i = 16000; i < 32000; i++) spiked[i] = 0.015f * MathF.Sin(2f * MathF.PI * 300f * i / 16000f);
        spiked[20000] = 0.45f; // 突发敲击/爆破尖峰
        var spRes = AudioPreprocessor.ProcessWithStats(spiked);
        float maxOut = spRes.Output.Max(MathF.Abs);
        Assert.True(maxOut <= 0.88f, $"峰值安全未生效，发生非线性削波: maxOut={maxOut:F3}, gain={spRes.AppliedGain:F2}");

        // 2) 嘈杂环境：高底噪下严禁线性放大（AppliedGain == 1），且 STFT 稳态频谱减噪显著压低底噪
        var noisySynth = new float[48000];
        for (int i = 0; i < noisySynth.Length; i++)
            noisySynth[i] = (float)(rnd.NextDouble() - 0.5) * 0.07f; // 较强办公白噪 floorRms ~0.02
        for (int i = 16000; i < 32000; i++)
            noisySynth[i] += 0.12f * MathF.Sin(2f * MathF.PI * 500f * i / 16000f);
        var nRes = AudioPreprocessor.ProcessWithStats(noisySynth);
        Assert.True(nRes.IsNoisy);
        Assert.True(nRes.NoiseSuppressed);
        Assert.Equal(1f, nRes.AppliedGain);
        Assert.True(nRes.FloorRms < nRes.RawFloorRms * 0.65f,
            $"嘈杂底噪未有效抑制: raw={nRes.RawFloorRms:F4} after={nRes.FloorRms:F4}");

        // 3) 真实 SenseVoice 模型端到端校验：极轻声（约 0.0045 RMS）+ 嘈杂环境（含稳态底噪）均稳定识别，纯噪声仍 0 误触发
        if (TestEnv.ModelsDir == null || !TestEnv.HasVad || !TestEnv.TestWavs().Any())
        {
            Console.WriteLine("      未执行：无模型或测试音频");
            return;
        }
        var svModel = ModelCatalog.SenseVoice;
        if (!svModel.IsInstalled(TestEnv.ModelsDir))
        {
            Console.WriteLine("      未执行：未安装 SenseVoice");
            return;
        }

        var sample = TestEnv.TestWavs().First();
        var cleanWav = WavFile.Read16k(sample.Wav);
        float cleanRms = AudioUtil.Rms(cleanWav);

        using var rec = RecognizerFactory.Create(svModel, TestEnv.ModelsDir, Hardware.DefaultThreads, "zh");
        var post = new TextPostProcessor(Lexicon.Empty, new PostProcessOptions());
        var pipe = new RecognitionPipeline(rec, new VadSegmenter(ModelCatalog.VadPath(TestEnv.ModelsDir)), post)
        {
            AudioPreprocessEnabled = true,
        };

        var baseline = pipe.Process(cleanWav);
        Assert.Equal(RecognitionStatus.Ok, baseline.Status);
        Assert.True(baseline.FinalText.Length >= 4, $"基线文本过短: {baseline.FinalText}");

        // 3a) 极轻声场景（衰减至 ~0.005 RMS + 轻微本底 + 1s 前后静音；v2.2.0 需在 Quiet 高灵敏模式下验证极轻声兜底）
        pipe.NoiseSuppression = NoiseSuppressionProfile.Quiet;
        float quietScale = 0.005f / MathF.Max(cleanRms, 1e-4f);
        var quietWav = new float[cleanWav.Length + 32000];
        for (int i = 0; i < quietWav.Length; i++)
            quietWav[i] = (float)(rnd.NextDouble() - 0.5) * 0.0008f;
        for (int i = 0; i < cleanWav.Length; i++)
            quietWav[16000 + i] += cleanWav[i] * quietScale;
        var quietRes = pipe.Process(quietWav);
        Assert.Equal(RecognitionStatus.Ok, quietRes.Status);
        var quietCer = ErrorRate.Compute(baseline.FinalText, quietRes.FinalText).Rate;
        Console.WriteLine($"      [v1.9.0 极轻声 ~0.005 RMS] CER={quietCer:P1} -> {quietRes.FinalText}");
        Assert.True(quietCer <= 0.25, $"轻声识别退化 CER={quietCer:P1}: base={baseline.FinalText} quiet={quietRes.FinalText}");

        // 3b) 嘈杂环境场景（标准办公默认模式下叠加 ~10dB SNR 稳态办公噪声 + 50Hz 空调低频哼声）
        pipe.NoiseSuppression = NoiseSuppressionProfile.Office;
        var noisyWav = new float[cleanWav.Length + 32000];
        float noiseAmp = cleanRms * 0.30f; // 强背景噪声
        for (int i = 0; i < noisyWav.Length; i++)
            noisyWav[i] = (float)(rnd.NextDouble() - 0.5) * 2f * noiseAmp + 0.03f * MathF.Sin(2f * MathF.PI * 50f * i / 16000f);
        for (int i = 0; i < cleanWav.Length; i++)
            noisyWav[16000 + i] += cleanWav[i];
        var noisyRes = pipe.Process(noisyWav);
        Assert.Equal(RecognitionStatus.Ok, noisyRes.Status);
        var noisyCer = ErrorRate.Compute(baseline.FinalText, noisyRes.FinalText).Rate;
        Console.WriteLine($"      [v1.9.0 嘈杂环境 +50Hz底噪] CER={noisyCer:P1} -> {noisyRes.FinalText}");
        Assert.True(noisyCer <= 0.25, $"嘈杂环境识别退化 CER={noisyCer:P1}: base={baseline.FinalText} noisy={noisyRes.FinalText}");

        // 3c) 纯稳态噪声依然 100% 判为 NoSpeech（绝不误触轻声兜底）
        var pureNoise = new float[32000];
        for (int i = 0; i < pureNoise.Length; i++) pureNoise[i] = (float)(rnd.NextDouble() - 0.5) * 0.03f;
        Assert.Equal(RecognitionStatus.NoSpeech, pipe.Process(pureNoise).Status);
    }

    [Fact] // v1.9.0 悬浮胶囊固定正中下方定位（多屏负坐标、高 DPI、超宽安全钳位）与老配置迁移兼容
    public void V190_FloatBottomCenterAndLegacyHotkeyMigration()
    {
        // 主屏 1920x1040（任务栏 40px），胶囊窗总尺寸 142x60（含阴影安全边距）
        var primary = new IntRect(0, 0, 1920, 1040);
        var (x1, y1) = FloatPositioner.ComputeBottomCenter(primary, 142, 60, bottomMarginPx: 22);
        Assert.Equal((1920 - 142) / 2, x1);
        Assert.Equal(1040 - 60 - 22, y1);

        // 左侧负坐标副屏 [-1920, 0) × [0, 1040)
        var leftMon = new IntRect(-1920, 0, 0, 1040);
        var (x2, y2) = FloatPositioner.ComputeBottomCenter(leftMon, 142, 60, bottomMarginPx: 33);
        Assert.Equal(-1920 + (1920 - 142) / 2, x2);
        Assert.Equal(1040 - 60 - 33, y2);

        // 极端小屏安全钳位不越界
        var tiny = new IntRect(0, 0, 100, 50);
        var (x3, y3) = FloatPositioner.ComputeBottomCenter(tiny, 142, 60, bottomMarginPx: 22);
        Assert.Equal(0, x3);
        Assert.Equal(0, y3);

        // 旧版仅配置 hotkey="RightCtrl"（无 toggleHotkey）的 config.json 升级后不冲突：保留长按 RightCtrl，免按自动清空
        var legacyNode = (System.Text.Json.Nodes.JsonObject)System.Text.Json.Nodes.JsonNode.Parse("""
            { "hotkey": "RightCtrl" }
        """)!;
        var migrated = ConfigService.FromJsonLenient(legacyNode);
        Assert.Equal("RightCtrl", migrated.Hotkey);
        Assert.Equal("", migrated.ToggleHotkey);
    }
}

public class V200SemanticCoreAndRealModelTests
{
    [Fact] // v2.0.0 纯内存跨句会话记忆：同应用连贯、跨应用严格隔离防泄密、TTL 过期、UIA 去重合并与隐私清零
    public void V200_SessionContextMemory_ProcessIsolationTtlDedupeAndPrivacyClear()
    {
        var mem = new SessionContextMemory(TimeSpan.FromMinutes(5));
        var t0 = new DateTime(2026, 12, 8, 9, 0, 0, DateTimeKind.Utc);

        // 1) 同应用（WeChat，无 UIA 前文）连续口述：自动串联最近上下文
        mem.Record("WeChat.exe", "今天下午重点讨论国资委司库体系考核。", t0);
        mem.Record("WeChat.exe", "资产财务部需要同步提交两金压降台账。", t0.AddSeconds(20));
        var wxCtx = mem.ComposeContext("", "WeChat.exe", 120, t0.AddSeconds(30));
        Assert.Contains("司库体系", wxCtx);
        Assert.Contains("两金压降", wxCtx);

        // 2) 切换应用（从微信切到 Word）：严格隔离，绝不把微信里的内容带入 Word
        Assert.Equal("", mem.GetSessionContext("WINWORD.EXE", t0.AddSeconds(35)));
        Assert.Equal("会议纪要正文：", mem.ComposeContext("会议纪要正文：", "WINWORD.EXE", 120, t0.AddSeconds(35)));

        // 在 Word 里记录新句后，旧微信记忆自动清空
        mem.Record("WINWORD.EXE", "关于三季度流动性风险压力测试方案。", t0.AddSeconds(40));
        Assert.Equal("", mem.GetSessionContext("WeChat.exe", t0.AddSeconds(41)));
        Assert.Contains("流动性风险", mem.GetSessionContext("WINWORD.EXE", t0.AddSeconds(41)));

        // 3) UIA 已包含尾部内容时不重复拼接；UIA 仅剩少量新行内容时与会话记忆互补
        var deduped = mem.ComposeContext("前文摘要。关于三季度流动性风险压力测试方案。", "WINWORD.EXE", 120, t0.AddSeconds(42));
        Assert.Equal("前文摘要。关于三季度流动性风险压力测试方案。", deduped);
        var combined = mem.ComposeContext("第一点：", "WINWORD.EXE", 120, t0.AddSeconds(43));
        Assert.Contains("流动性风险", combined);
        Assert.Contains("第一点：", combined);

        // 4) 超过 5 分钟 TTL 自动过期清理
        Assert.Equal("", mem.GetSessionContext("WINWORD.EXE", t0.AddMinutes(6)));

        // 5) 显式 Clear 立即清零
        mem.Record("WeChat.exe", "隐私句子。", t0.AddMinutes(7));
        Assert.Equal(1, mem.Count);
        mem.Clear();
        Assert.Equal(0, mem.Count);
        Assert.Equal("", mem.GetSessionContext("WeChat.exe", t0.AddMinutes(7)));
    }

    [Fact] // v2.0.0 前台应用场景分类与 scene_auto 配置校验 + 语义跨段边界自动降级
    public void V200_AppSceneClassifier_ConfigSceneAutoAndJoinBoundaryRepair()
    {
        Assert.Equal(InputScene.Chat, AppSceneClassifier.Classify("WeChat.exe"));
        Assert.Equal(InputScene.Chat, AppSceneClassifier.Classify("WXWork"));
        Assert.Equal(InputScene.Document, AppSceneClassifier.Classify("wps.exe"));
        Assert.Equal(InputScene.Document, AppSceneClassifier.Classify("WINWORD.EXE"));
        Assert.Equal(InputScene.Mail, AppSceneClassifier.Classify("OUTLOOK.EXE"));
        Assert.Equal(InputScene.Spreadsheet, AppSceneClassifier.Classify("EXCEL.EXE"));
        Assert.Equal(InputScene.Code, AppSceneClassifier.Classify("Code.exe"));
        Assert.Equal(InputScene.General, AppSceneClassifier.Classify(""));
        Assert.Equal(InputScene.General, AppSceneClassifier.Classify(null));

        // Config 支持 scene_auto
        var node = (System.Text.Json.Nodes.JsonObject)System.Text.Json.Nodes.JsonNode.Parse("""
            { "punctuationMode": "scene_auto" }
        """)!;
        var cfg = ConfigService.FromJsonLenient(node);
        Assert.Equal("scene_auto", cfg.PunctuationMode);
        Assert.Equal(PunctuationMode.SceneAuto, cfg.EffectivePunctuationMode);

        // 跨段拼接：物理停顿导致的悬空前缀与续接连词自动取消硬句号，正常双句仍保留句号
        Assert.Equal("请把司库报表发我一下。", RecognitionPipeline.JoinSegments(new[] { "请把。", "司库报表发我一下。" }));
        Assert.Equal("这个方案很好，但是预算偏高。", RecognitionPipeline.JoinSegments(new[] { "这个方案很好。", "但是预算偏高。" }));
        Assert.Equal("第一项工作已完成。第二项明天开始。", RecognitionPipeline.JoinSegments(new[] { "第一项工作已完成。", "第二项明天开始。" }));

        // 120 字跨句上下文回显剥离验证（> 50 字也能完整剥离）
        var longCtx = "上午例会安排了两项重点工作，第一是全面推进国资委司库体系建设与账户直联，第二是重新核对三季度财务报表里的利息计算方式与资金台账。";
        Assert.True(longCtx.Length > 60);
        Assert.Equal("这个公式错了。", RecognitionPipeline.StripEchoedContext(longCtx + "这个公式错了。", longCtx, "这个公事错了"));
    }

    [Trait("Category", "SlowModel")]
    [Fact] // v2.0.0 真实 1.5B SFT 端到端四维语义增强回归（跨句记忆消歧、短句消歧、停顿错断句修复、隐式/显式改口、吞音补全与安全红线）
    public void V200_Real15B_SemanticEnhancement4DimEndToEnd()
    {
        if (TestEnv.ModelsDir == null || !TestEnv.HasVad || !TestEnv.TestWavs().Any())
        {
            Console.WriteLine("      未执行：无模型或测试音频");
            return;
        }
        var sft = PolishModelCatalog.Resolve(TestEnv.ModelsDir, PolishModelCatalog.AsrCorrector_15B.Id);
        if (sft == null)
        {
            Console.WriteLine("      未执行：未安装 1.5B SFT 模型");
            return;
        }

        var wav = WavFile.Read16k(TestEnv.TestWavs().First().Wav);
        using var polisher = new LlamaTextPolisher(sft, TestEnv.ModelsDir, Hardware.DefaultThreads);
        var lex = new Lexicon(new[] { "司库国资监管平台", "两金压降", "资产财务部" }, Array.Empty<ReplaceRule>());
        var post = new TextPostProcessor(lex, new PostProcessOptions { Punctuation = PunctuationMode.SceneAuto });
        var fakeRec = new FakeRecognizer();
        var pipe = new RecognitionPipeline(fakeRec, new VadSegmenter(ModelCatalog.VadPath(TestEnv.ModelsDir)), post, polisher,
            new PipelinePolishConfig { Enabled = true, ShortTextThreshold = 4, TimeoutMs = 8000, LookupDecoding = true, DynamicCandidateInjection = true });
        pipe.UpdateCandidatePool(new[] { "司库", "公式", "权力", "权利" });

        // 维度 1a：跨句会话记忆驱动的 2–4 字短句零回显消歧（模拟微信无 UIA 光标前文，靠 SessionContextMemory 串联）
        var mem = new SessionContextMemory();
        mem.Record("WeChat.exe", "请核对一下这份财务报表里的利息计算方式。");
        var ctx1 = mem.ComposeContext("", "WeChat.exe");
        fakeRec.Impl = _ => "公事错了";
        var rShort = pipe.Process(wav, context: ctx1, scene: InputScene.Chat);
        Console.WriteLine($"      [v2.0 维度1a-极短句语境消歧] {rShort.PolishMs:F0}ms({rShort.PolishNote}) 公事错了 -> {rShort.FinalText}");
        Assert.Equal(RecognitionStatus.Ok, rShort.Status);
        Assert.True(rShort.PolishApplied && !rShort.PolishFallback, $"note={rShort.PolishNote}");
        Assert.Contains("公式", rShort.FinalText);
        Assert.False(rShort.FinalText.EndsWith('。'), $"聊天场景应省去句末句号: {rShort.FinalText}");

        // 维度 1b：120 字跨句记忆 + 真实 1.5B SFT 整句语境消歧（公事→公式 / 行使管理权利→权力 / 司库 vs 私募精准隔离）
        mem.Record("WeChat.exe", "刚才资产财务部提出需要重新验算存款利差与年化利率。");
        var ctxMulti = mem.ComposeContext("", "WeChat.exe");
        fakeRec.Impl = _ => "这个公事算出来的结果明显偏高";
        var rMulti = pipe.Process(wav, context: ctxMulti, scene: InputScene.Document);
        Console.WriteLine($"      [v2.0 维度1b-跨句1.5B消歧] {rMulti.PolishMs:F0}ms({rMulti.PolishNote}) -> {rMulti.FinalText}");
        Assert.True(rMulti.PolishApplied && !rMulti.PolishFallback, $"note={rMulti.PolishNote}");
        Assert.Contains("公式", rMulti.FinalText);
        Assert.True(rMulti.FinalText.EndsWith('。'), $"办公文档场景应保留句末句号: {rMulti.FinalText}");

        // 维度 1c：同词异境精准隔离（司库语境下“私募余额”→“司库余额”；私募基金语境下严守“私募余额”不误改）
        fakeRec.Impl = _ => "查一下私募余额";
        var rSiku = pipe.Process(wav, context: "今天下午重点核对国资委司库体系账户直联数据。", scene: InputScene.Chat);
        var rSimu = pipe.Process(wav, context: "客户咨询高净值私募股权基金产品。", scene: InputScene.Chat);
        Console.WriteLine($"      [v2.0 维度1c-同词异境] 司库语境->{rSiku.FinalText} | 私募语境->{rSimu.FinalText}");
        Assert.Contains("司库余额", rSiku.FinalText);
        Assert.Contains("私募余额", rSimu.FinalText);

        // 无歧义短回复（“好的”）即使有上下文也 0 延迟直出，绝不浪费 1.5B 算力
        fakeRec.Impl = _ => "好的。";
        var rAck = pipe.Process(wav, context: ctx1, scene: InputScene.Chat);
        Assert.False(rAck.PolishApplied);
        Assert.Equal("short_direct", rAck.PolishNote);
        Assert.Equal("好的", rAck.FinalText);

        // 维度 2：停顿错断句修复 + 热词精准保真 + 办公文档全标点
        fakeRec.Impl = _ => "那个请把。司库国资监管平台的台账发给资产财务部。但是先别发邮件";
        var rPunct = pipe.Process(wav, scene: InputScene.Document);
        Console.WriteLine($"      [v2.0 维度2-语义断句] {rPunct.PolishMs:F0}ms({rPunct.PolishNote}) -> {rPunct.FinalText}");
        Assert.Equal(RecognitionStatus.Ok, rPunct.Status);
        Assert.Contains("司库国资监管平台", rPunct.FinalText);
        Assert.Contains("资产财务部", rPunct.FinalText);
        Assert.DoesNotContain("请把。", rPunct.FinalText);
        Assert.DoesNotContain("。但是", rPunct.FinalText);

        // 维度 3a：显式改口意图还原 + 保留最终数字与热词
        fakeRec.Impl = _ => "明天周三，哦不对周四下午四点讨论两金压降进度";
        var rCorr = pipe.Process(wav, scene: InputScene.Document);
        Console.WriteLine($"      [v2.0 维度3a-显式改口] {rCorr.PolishMs:F0}ms({rCorr.PolishNote}) -> {rCorr.FinalText}");
        Assert.Equal(RecognitionStatus.Ok, rCorr.Status);
        Assert.True(rCorr.PolishApplied && !rCorr.PolishFallback, $"note={rCorr.PolishNote}");
        Assert.Contains("周四", rCorr.FinalText);
        Assert.Contains("两金压降", rCorr.FinalText);
        Assert.DoesNotContain("周三", rCorr.FinalText);

        // 维度 3b：隐式改口意图还原（无“不对/不是”关键词）
        fakeRec.Impl = _ => "周三，呃周四上午十点开项目评审会";
        var rImp = pipe.Process(wav, scene: InputScene.Document);
        Console.WriteLine($"      [v2.0 维度3b-隐式改口] {rImp.PolishMs:F0}ms({rImp.PolishNote}) -> {rImp.FinalText}");
        Assert.True(rImp.PolishApplied && !rImp.PolishFallback, $"note={rImp.PolishNote}");
        Assert.Contains("周四", rImp.FinalText);
        Assert.DoesNotContain("周三", rImp.FinalText);

        // 维度 3c：吞音漏字语义补全（v2.0.0 分级意图护栏放行 1–2 字吞音补全）
        fakeRec.Impl = _ => "这个方案的不确性还是比较大";
        var rSwallow = pipe.Process(wav, scene: InputScene.Document);
        Console.WriteLine($"      [v2.0 维度3c-吞音补全] {rSwallow.PolishMs:F0}ms({rSwallow.PolishNote}) -> {rSwallow.FinalText}");
        Assert.True(rSwallow.PolishApplied && !rSwallow.PolishFallback, $"note={rSwallow.PolishNote}");
        Assert.Contains("不确定性", rSwallow.FinalText);

        // 维度 4a：问句防回答红线 + 1.5B 自动补全问号 + 聊天场景保留问号
        fakeRec.Impl = _ => "请问明天下午三点在三楼会议室开会方便吗";
        var rAsk1 = pipe.Process(wav, scene: InputScene.Chat);
        Console.WriteLine($"      [v2.0 维度4a-问句红线] {rAsk1.PolishMs:F0}ms({rAsk1.PolishNote}) -> {rAsk1.FinalText}");
        Assert.Equal(RecognitionStatus.Ok, rAsk1.Status);
        Assert.True(rAsk1.PolishApplied && !rAsk1.PolishFallback, $"note={rAsk1.PolishNote}");
        Assert.Contains("？", rAsk1.FinalText);
        Assert.Contains("三点", rAsk1.FinalText);
        Assert.Contains("三楼会议室", rAsk1.FinalText);

        // 维度 4b：疑问句尾“吗。”修正 + 热词与时间点双重防误删（即便 1.5B 删减热词也绝不吞掉“三点”）
        fakeRec.Impl = _ => "请问下午三点资产财务部开会方便吗。";
        var rAsk2 = pipe.Process(wav, scene: InputScene.Chat);
        Console.WriteLine($"      [v2.0 维度4b-热词时间双保] {rAsk2.PolishMs:F0}ms({rAsk2.PolishNote}) -> {rAsk2.FinalText}");
        Assert.Equal(RecognitionStatus.Ok, rAsk2.Status);
        Assert.Contains("？", rAsk2.FinalText);
        Assert.Contains("三点", rAsk2.FinalText);
        Assert.Contains("资产财务部", rAsk2.FinalText);
    }
}

public class V210StreamingLiveTests
{
    /// <summary>模拟真实 Windows 输入框的进程内内存靶机（支持 UIA 读回、退格、切窗、挪光标与用户点击仿真）。</summary>
    private sealed class InMemoryInputBoxSink : IStreamingInputSink
    {
        private readonly object _gate = new();
        private string _buffer;
        private int _caret;
        public nint WindowHandle { get; set; } = (nint)0x1001;
        public uint ProcessId { get; set; } = 4200;
        public string ProcessName { get; set; } = "WINWORD.EXE";
        public bool HasInputFocus { get; set; } = true;
        public bool IsElevated { get; set; } = false;
        public bool AnyModifierHeld { get; set; } = false;
        public bool UiaReadable { get; set; } = true;
        public bool UserIntervened { get; private set; }
        public int TotalEmitCalls { get; private set; }
        public int TotalCorrectionCalls { get; private set; }
        public int TotalBackspacesSent { get; private set; }
        public List<string> EmittedDeltas { get; } = new();

        public InMemoryInputBoxSink(string initialContent = "")
        {
            _buffer = initialContent;
            _caret = initialContent.Length;
        }

        public string Content { get { lock (_gate) return _buffer; } }
        public void ResetUserIntervention() => UserIntervened = false;
        public void SimulateUserClickAndMoveCaret(int newCaretPos)
        {
            lock (_gate)
            {
                _caret = Math.Clamp(newCaretPos, 0, _buffer.Length);
                UserIntervened = true;
            }
        }

        public StreamingTargetSnapshot GetCurrentTarget() =>
            new(WindowHandle, ProcessId, ProcessName, HasInputFocus, IsElevated, AnyModifierHeld);

        public (bool Readable, string Text) ReadCaretBefore(int maxChars, int timeoutMs)
        {
            lock (_gate)
            {
                if (!UiaReadable) return (false, "");
                int start = Math.Max(0, _caret - maxChars);
                return (true, _buffer[start.._caret]);
            }
        }

        public bool EmitDelta(string text, StreamingTargetSnapshot target)
        {
            if (string.IsNullOrEmpty(text)) return true;
            lock (_gate)
            {
                _buffer = _buffer[.._caret] + text + _buffer[_caret..];
                _caret += text.Length;
                TotalEmitCalls++;
                EmittedDeltas.Add(text);
                return true;
            }
        }

        public bool ApplyCorrection(int backspaceCount, string appendText, StreamingTargetSnapshot target)
        {
            lock (_gate)
            {
                TotalCorrectionCalls++;
                TotalBackspacesSent += backspaceCount;
                for (int i = 0; i < backspaceCount && _caret > 0; i++)
                {
                    int removeLen = (_caret >= 2 && char.IsLowSurrogate(_buffer[_caret - 1]) && char.IsHighSurrogate(_buffer[_caret - 2])) ? 2 : 1;
                    _buffer = _buffer.Remove(_caret - removeLen, removeLen);
                    _caret -= removeLen;
                }
                if (!string.IsNullOrEmpty(appendText))
                {
                    _buffer = _buffer[.._caret] + appendText + _buffer[_caret..];
                    _caret += appendText.Length;
                }
                return true;
            }
        }
    }

    [Fact] // v2.1.0 意群稳定缓冲器（Local Agreement 两帧稳定、词组批量吐字、英文不断词、严格只追加不回删）
    public void V210_PhraseStabilizer_LocalAgreementBatchingAndNoRegression()
    {
        var stab = new PhraseStabilizer { MinBatchChars = 2, FlushStaleMs = 450 };

        // 首帧不立即抖动输出，等待第二帧确认公共前缀
        Assert.Equal("", stab.Feed("今天", 0));
        // 两帧公共前缀="今天"（≥2字），平滑吐出一个完整词组
        Assert.Equal("今天", stab.Feed("今天下", 200));
        // 尾字“下”仅单字且未超时，继续攒词；下帧“下午三”两帧稳定="今天下午"→ 批量吐出“下午”
        Assert.Equal("", stab.Feed("今天下午", 350));
        Assert.Equal("下午", stab.Feed("今天下午三", 500));

        // 对抗：解码器局部重排导致前缀不再匹配已上屏串时，严格只追加不回删（返回空串）
        Assert.Equal("", stab.Feed("今天夏午三点", 650));

        // 恢复一致后继续稳定追加（含繁体自动转简体）
        Assert.Equal("", stab.Feed("今天下午三點開會", 800));
        Assert.Equal("三点开会", stab.Feed("今天下午三點開會了", 950));

        // 超时 450ms 后单个尾字正常冲刷，不永久挂起
        Assert.Equal("了", stab.Feed("今天下午三點開會了", 1500));
        Assert.Equal("今天下午三点开会了", stab.EmittedText);

        // 英文单词中间不拆分闪烁，遇到空格边界确认词完整后批量吐出
        stab.Reset();
        Assert.Equal("", stab.Feed("check", 0));
        Assert.Equal("", stab.Feed("check", 150));
        Assert.Equal("check", stab.Feed("check OA", 300));
        Assert.Equal(" OA", stab.Feed("check OA system", 450));
    }

    [Fact] // v2.1.0 LCP 差量规划器（最小退格、代理对安全、幅度熔断与跨段标点衔接）
    public void V210_StreamingDiffPlanner_LcpMinimalBackspacesSurrogatesAndSegmentJoin()
    {
        // 完全一致：0 键鼠事件
        var noop = StreamingDiffPlanner.Plan("今天下午三点开会。", "今天下午三点开会。");
        Assert.True(noop.IsNoOp);
        Assert.Equal(0, noop.BackspaceCount);

        // 纯追加标点：0 Backspace
        var appendOnly = StreamingDiffPlanner.Plan("今天下午三点开会", "今天下午三点开会。");
        Assert.False(appendOnly.IsNoOp);
        Assert.False(appendOnly.NeedsBackspace);
        Assert.Equal("。", appendOnly.AppendText);

        // 尾部同音字精准微调：只退格公共前缀之后的部分
        var tailFix = StreamingDiffPlanner.Plan("这个公事错了", "这个公式错了。");
        Assert.Equal(3, tailFix.CommonPrefixChars); // "这个公"
        Assert.Equal(3, tailFix.BackspaceCount);    // 删 "事错了"
        Assert.Equal("式错了。", tailFix.AppendText);
        Assert.False(tailFix.BlockedByLimit);

        // UTF-16 代理对表情按单个视觉字符计 1 次退格，绝不截断代理对
        var emojiFix = StreamingDiffPlanner.Plan("好的😀", "好的。");
        Assert.Equal(2, emojiFix.CommonPrefixChars);
        Assert.Equal(1, emojiFix.BackspaceCount);
        Assert.Equal("。", emojiFix.AppendText);

        // 超长回删熔断保护（> 28 字拒绝破坏性回删）
        var huge = StreamingDiffPlanner.Plan(new string('甲', 35), new string('乙', 35));
        Assert.True(huge.BlockedByLimit);

        // 跨段衔接：聊天省句末句号后自动补逗号防粘连，问号/文档句号不重复补逗号，表格补空格
        Assert.Equal("，明天上午开会", StreamingDiffPlanner.FormatNextSegmentJoin("请核对财务报表", "明天上午开会", PunctuationMode.SceneAuto, InputScene.Chat));
        Assert.Equal("我把材料发你", StreamingDiffPlanner.FormatNextSegmentJoin("明天开会吗？", "我把材料发你", PunctuationMode.SceneAuto, InputScene.Chat));
        Assert.Equal("第二项开始。", StreamingDiffPlanner.FormatNextSegmentJoin("第一项完成。", "第二项开始。", PunctuationMode.Full, InputScene.Document));
        Assert.Equal(" 3.14", StreamingDiffPlanner.FormatNextSegmentJoin("张三", "3.14", PunctuationMode.SceneAuto, InputScene.Spreadsheet));
    }

    [Fact] // v2.1.0 五重安全锁、表格/终端自动降级方案一与配置校验
    public void V210_FiveLockSafetyPolicy_AllLocksAutoDegradeAndConfigValidation()
    {
        // 1) 进程黑名单：Excel / WPS 表格 / 终端 / SSH / 远程桌面自动降级为方案一零回删
        foreach (var proc in new[] { "EXCEL.EXE", "et.exe", "cmd.exe", "powershell.exe", "WindowsTerminal.exe", "mstsc.exe", "putty.exe", "ToDesk.exe" })
        {
            Assert.True(StreamingSafetyPolicy.IsBackspaceUnsafeProcess(proc), proc);
            Assert.Equal(EffectiveStreamingTrack.SegmentDirect,
                StreamingSafetyPolicy.ResolveTrack(StreamingInputMode.Dual, isContinuousMode: true, hasStreamingModel: true, hasInputFocus: true, isElevatedTarget: false, proc));
        }

        // 正常办公/聊天软件 + 流式模型就绪 → 双轨流式；无流式模型 → 自动降级方案一；长按模式 → 禁用流式上屏
        Assert.Equal(EffectiveStreamingTrack.DualTrack,
            StreamingSafetyPolicy.ResolveTrack(StreamingInputMode.Dual, true, true, true, false, "WeChat.exe"));
        Assert.Equal(EffectiveStreamingTrack.SegmentDirect,
            StreamingSafetyPolicy.ResolveTrack(StreamingInputMode.Dual, true, false, true, false, "WINWORD.EXE"));
        Assert.Equal(EffectiveStreamingTrack.Disabled,
            StreamingSafetyPolicy.ResolveTrack(StreamingInputMode.Dual, false, true, true, false, "WINWORD.EXE"));
        Assert.Equal(EffectiveStreamingTrack.Disabled,
            StreamingSafetyPolicy.ResolveTrack(StreamingInputMode.Off, true, true, true, false, "WINWORD.EXE"));

        // 2) 五重安全锁逐项对抗验证
        var safeBase = new StreamingSafetyCheck(true, true, false, true, false, false, false, CaretVerifyStatus.VerifiedMatch, 5);
        Assert.True(StreamingSafetyPolicy.EvaluateCorrection(safeBase).AllowCorrection);

        Assert.False(StreamingSafetyPolicy.EvaluateCorrection(safeBase with { SameForegroundWindow = false }).AllowCorrection);
        Assert.False(StreamingSafetyPolicy.EvaluateCorrection(safeBase with { HasInputFocus = false }).AllowCorrection);
        Assert.False(StreamingSafetyPolicy.EvaluateCorrection(safeBase with { IsElevatedTarget = true }).AllowCorrection);
        Assert.False(StreamingSafetyPolicy.EvaluateCorrection(safeBase with { IsContinuousMode = false }).AllowCorrection);
        Assert.False(StreamingSafetyPolicy.EvaluateCorrection(safeBase with { AnyModifierHeld = true }).AllowCorrection);
        Assert.False(StreamingSafetyPolicy.EvaluateCorrection(safeBase with { UserIntervened = true }).AllowCorrection);
        Assert.False(StreamingSafetyPolicy.EvaluateCorrection(safeBase with { IsUnsafeProcess = true }).AllowCorrection);
        Assert.False(StreamingSafetyPolicy.EvaluateCorrection(safeBase with { CaretStatus = CaretVerifyStatus.VerifiedMismatch }).AllowCorrection);
        Assert.False(StreamingSafetyPolicy.EvaluateCorrection(safeBase with { PlannedBackspaces = 29 }).AllowCorrection);

        // 无 UIA（微信场景）：≤ 16 字放行，> 16 字熔断
        Assert.True(StreamingSafetyPolicy.EvaluateCorrection(safeBase with { CaretStatus = CaretVerifyStatus.Unavailable, PlannedBackspaces = 16 }).AllowCorrection);
        Assert.False(StreamingSafetyPolicy.EvaluateCorrection(safeBase with { CaretStatus = CaretVerifyStatus.Unavailable, PlannedBackspaces = 17 }).AllowCorrection);

        // 纯追加（0 Backspace）即使在 Excel 中也是绝对安全的
        Assert.True(StreamingSafetyPolicy.EvaluateCorrection(safeBase with { IsUnsafeProcess = true, UserIntervened = true, CaretStatus = CaretVerifyStatus.VerifiedMismatch, PlannedBackspaces = 0 }).AllowCorrection);

        // UIA 后缀核验
        Assert.Equal(CaretVerifyStatus.VerifiedMatch, StreamingSafetyPolicy.VerifyCaretSuffix("前文：公事错了", true, "公事错了"));
        Assert.Equal(CaretVerifyStatus.VerifiedMismatch, StreamingSafetyPolicy.VerifyCaretSuffix("前文：别的位置", true, "公事错了"));
        Assert.Equal(CaretVerifyStatus.VerifiedMismatch, StreamingSafetyPolicy.VerifyCaretSuffix("", true, "公事错了"));
        Assert.Equal(CaretVerifyStatus.Unavailable, StreamingSafetyPolicy.VerifyCaretSuffix("", false, "公事错了"));

        // 3) ConfigService 校验 streamingInputMode（v2.1.1 默认关闭以保障最强抗噪与整句语义，按需开启）
        Assert.Equal("off", new AppConfig().StreamingInputMode);
        var cfgSeg = ConfigService.FromJsonLenient((System.Text.Json.Nodes.JsonObject)System.Text.Json.Nodes.JsonNode.Parse("""{ "streamingInputMode": "segment" }""")!);
        Assert.Equal(StreamingInputMode.Segment, cfgSeg.EffectiveStreamingInputMode);
        var cfgDual = ConfigService.FromJsonLenient((System.Text.Json.Nodes.JsonObject)System.Text.Json.Nodes.JsonNode.Parse("""{ "streamingInputMode": "dual" }""")!);
        Assert.Equal(StreamingInputMode.Dual, cfgDual.EffectiveStreamingInputMode);
        var cfgBad = ConfigService.FromJsonLenient((System.Text.Json.Nodes.JsonObject)System.Text.Json.Nodes.JsonNode.Parse("""{ "streamingInputMode": "invalid_xyz" }""")!);
        Assert.Equal("off", cfgBad.StreamingInputMode);
    }

    [Trait("Category", "SlowModel")]
    [Fact] // v2.1.0 对抗全链路仿真：Excel 零回删分段直出、用户中途点鼠标/挪光标绝不误删正文、中途切窗冻结防串窗
    public void V210_StreamingLiveSession_AdversarialSafetyAndPlan1AutoDegradeEndToEnd()
    {
        if (TestEnv.ModelsDir == null || !TestEnv.HasVad || !TestEnv.TestWavs().Any())
        {
            Console.WriteLine("      未执行：无 VAD 或测试音频");
            return;
        }

        // 构造两句带 0.8s 停顿的真实语音波形
        var clip = WavFile.Read16k(TestEnv.TestWavs().First().Wav);
        var shortClip = clip.Length > 32000 ? clip[..32000] : clip;
        var pause = new float[12800]; // 0.8s 静音停顿
        var twoSentAudio = new float[shortClip.Length + pause.Length + shortClip.Length];
        Array.Copy(shortClip, 0, twoSentAudio, 0, shortClip.Length);
        Array.Copy(shortClip, 0, twoSentAudio, shortClip.Length + pause.Length, shortClip.Length);

        var post = new TextPostProcessor(Lexicon.Empty, new PostProcessOptions { Punctuation = PunctuationMode.SceneAuto });
        var fakeRec = new FakeRecognizer();
        int segCall = 0;
        fakeRec.Impl = _ => ++segCall == 1 ? "请核对财务报表里的利息计算方式。" : "公事错了";

        // 场景 A：Excel 进程触发自动降级方案一（SegmentDirect）+ 跨句记忆接力把第二句“公事错了”消歧为“公式错了” + 全程 0 退格
        var pipeA = new RecognitionPipeline(fakeRec, new VadSegmenter(ModelCatalog.VadPath(TestEnv.ModelsDir)), post);
        var memA = new SessionContextMemory();
        var sinkA = new InMemoryInputBoxSink("【合同台账】") { ProcessName = "EXCEL.EXE" };
        int fedA = 0;
        var trackA = StreamingSafetyPolicy.ResolveTrack(StreamingInputMode.Dual, true, hasStreamingModel: true, true, false, sinkA.ProcessName);
        Assert.Equal(EffectiveStreamingTrack.SegmentDirect, trackA);

        using (var liveA = new StreamingLiveSession(pipeA, null, sinkA, from =>
        {
            int avail = Volatile.Read(ref fedA);
            if (from >= avail) return Array.Empty<float>();
            return twoSentAudio[from..avail];
        }, sinkA.GetCurrentTarget(), trackA, PunctuationMode.SceneAuto, InputScene.Spreadsheet, memA)
        { PollMs = 30 })
        {
            liveA.Start();
            // 先喂第一句 + 停顿，等待方案一在说话过程中把第一句实时直出到输入框
            Volatile.Write(ref fedA, shortClip.Length + pause.Length);
            var deadline = DateTime.UtcNow.AddSeconds(4);
            while (DateTime.UtcNow < deadline && sinkA.TotalEmitCalls == 0) Thread.Sleep(40);
            Assert.True(sinkA.TotalEmitCalls >= 1, "方案一应在停顿后立即把第一句直出到输入框");
            Assert.Equal(0, sinkA.TotalBackspacesSent);

            // 继续喂第二句并收口
            Volatile.Write(ref fedA, twoSentAudio.Length);
            Thread.Sleep(120);
            var srA = liveA.Finish(twoSentAudio);
            Assert.Equal(RecognitionStatus.Ok, srA.Status);
            Assert.Equal(0, sinkA.TotalBackspacesSent);
            Assert.True(sinkA.Content.StartsWith("【合同台账】", StringComparison.Ordinal), sinkA.Content);
            Assert.Contains("公式错了", sinkA.Content);
        }

        // 场景 B：用户中途切窗（Alt+Tab）→ 立即冻结实时写入，绝不把文字串写进新窗口，未上屏部分由 UnemittedRemainder 兜底返回
        segCall = 0;
        fakeRec.Impl = _ => "这段话绝不能写进切换后的新窗口。";
        var pipeB = new RecognitionPipeline(fakeRec, new VadSegmenter(ModelCatalog.VadPath(TestEnv.ModelsDir)), post);
        var sinkB = new InMemoryInputBoxSink("原窗口正文：") { WindowHandle = (nint)0x2001, ProcessId = 5001, ProcessName = "WINWORD.EXE" };
        int fedB = 0;
        using (var liveB = new StreamingLiveSession(pipeB, null, sinkB, from =>
        {
            int avail = Volatile.Read(ref fedB);
            return from >= avail ? Array.Empty<float>() : shortClip[from..avail];
        }, sinkB.GetCurrentTarget(), EffectiveStreamingTrack.SegmentDirect, PunctuationMode.Full, InputScene.Document)
        { PollMs = 30 })
        {
            liveB.Start();
            // 立即模拟用户 Alt+Tab 切到了微信窗口
            sinkB.WindowHandle = (nint)0x9999;
            sinkB.ProcessId = 9999;
            sinkB.ProcessName = "WeChat.exe";
            Volatile.Write(ref fedB, shortClip.Length);
            Thread.Sleep(150);
            var srB = liveB.Finish(shortClip);
            Assert.Equal("原窗口正文：", sinkB.Content);
            Assert.Equal(0, sinkB.TotalEmitCalls);
            Assert.Contains("新窗口", srB.UnemittedRemainder);
        }
    }

    [Trait("Category", "SlowModel")]
    [Fact] // v2.1.0 真实三模型全链路双轨流式实测（StreamingZipformer 第一轨 + SenseVoice + 1.5B SFT 第二轨 + Silero VAD + 内存验证）
    public void V210_RealModels_DualTrackStreamingZipformerSenseVoice15BEndToEnd()
    {
        if (TestEnv.ModelsDir == null || !TestEnv.HasVad || !TestEnv.TestWavs().Any())
        {
            Console.WriteLine("      未执行：无模型或测试音频");
            return;
        }
        var sv = ModelCatalog.SenseVoice;
        var streamModel = ModelCatalog.StreamingZipformer;
        var sft = PolishModelCatalog.Resolve(TestEnv.ModelsDir, PolishModelCatalog.AsrCorrector_15B.Id);
        if (!sv.IsInstalled(TestEnv.ModelsDir) || !streamModel.IsInstalled(TestEnv.ModelsDir) || sft == null)
        {
            Console.WriteLine("      未执行：缺少 SenseVoice / StreamingZipformer / 1.5B SFT 模型之一");
            return;
        }

        // 选择一段中文普通话测试语音（优先非 ar1 阿拉伯语测试音频）
        var zhWav = TestEnv.TestWavs()
            .FirstOrDefault(w => w.Wav.Contains("sense-voice", StringComparison.OrdinalIgnoreCase) && Path.GetFileName(w.Wav).StartsWith("zh", StringComparison.OrdinalIgnoreCase))
            .Wav;
        if (string.IsNullOrEmpty(zhWav))
            zhWav = TestEnv.TestWavs().First().Wav;

        var speech = WavFile.Read16k(zhWav);
        var trailSilence = new float[12800]; // 0.8s 自然句末停顿
        var fullAudio = new float[speech.Length + trailSilence.Length];
        Array.Copy(speech, 0, fullAudio, 0, speech.Length);

        using var sampler = new PeakMemorySampler(50);
        using var rec = RecognizerFactory.Create(sv, TestEnv.ModelsDir, Hardware.DefaultThreads, "zh");
        using var polisher = new LlamaTextPolisher(sft, TestEnv.ModelsDir, Hardware.DefaultThreads);
        using var preview = new StreamingPreview(streamModel, TestEnv.ModelsDir, 2);

        var post = new TextPostProcessor(Lexicon.Empty, new PostProcessOptions { Punctuation = PunctuationMode.Full });
        var pipe = new RecognitionPipeline(rec, new VadSegmenter(ModelCatalog.VadPath(TestEnv.ModelsDir)), post, polisher,
            new PipelinePolishConfig { Enabled = true, ShortTextThreshold = 4, TimeoutMs = 8000, LookupDecoding = true });

        // 1) 正常双轨流程：模拟 Word 文档已有前文“会议记录：”，以 200ms 实时分片喂入真实语音
        var sink = new InMemoryInputBoxSink("会议记录：") { ProcessName = "WINWORD.EXE" };
        var mem = new SessionContextMemory();
        int fed = 0;
        using (var live = new StreamingLiveSession(pipe, preview, sink, from =>
        {
            int avail = Volatile.Read(ref fed);
            return from >= avail ? Array.Empty<float>() : fullAudio[from..avail];
        }, sink.GetCurrentTarget(), EffectiveStreamingTrack.DualTrack, PunctuationMode.Full, InputScene.Document, mem)
        { PollMs = 40 })
        {
            live.Start();
            // 按 200ms 步进模拟实时麦克风录音（加快节奏 60ms 喂 200ms 音频，保留第一轨持续出字）
            int step = 3200;
            for (int pos = step; pos <= fullAudio.Length; pos += step)
            {
                Volatile.Write(ref fed, Math.Min(pos, fullAudio.Length));
                Thread.Sleep(55);
            }
            Volatile.Write(ref fed, fullAudio.Length);
            Thread.Sleep(200);

            var sr = live.Finish(fullAudio);
            double peakMb = sampler.PeakBytes / 1024.0 / 1024.0;
            Console.WriteLine($"      [v2.1 真实三模型双轨] track={sr.TrackUsed} peak={peakMb:F0}MB deltas={sr.Track1DeltasEmitted} segs={sr.SegmentsCommitted} fixes={sr.CorrectionsApplied}(skip={sr.CorrectionsSkippedBySafety}) backspaces={sink.TotalBackspacesSent}");
            Console.WriteLine($"      [v2.1 输入框最终内容] {sink.Content}");
            Console.WriteLine($"      [v2.1 汇总校准成稿]   {sr.FinalText}");

            Assert.Equal(RecognitionStatus.Ok, sr.Status);
            Assert.True(sr.AnyEmittedLive, "双轨模式应在说话过程中实时向输入框出字");
            Assert.True(sr.Track1DeltasEmitted > 0, "第一轨 StreamingZipformer 应输出实时意群增量");
            Assert.True(sink.Content.StartsWith("会议记录：", StringComparison.Ordinal), sink.Content);
            Assert.Equal("会议记录：" + sr.FinalText, sink.Content);
            Assert.True(peakMb <= SelfTest.MaxCombinedPolishMemoryMb, $"三模型叠加内存 {peakMb:F0}MB 超过 2048MB 上限");
        }

        // 2) 对抗测试：第一轨出字后用户突然点击鼠标把光标挪到“重要原文”中间 → 第二轨必须 0 退格保护原文档！
        var sinkAdv = new InMemoryInputBoxSink("重要原文不可破坏") { ProcessName = "WINWORD.EXE" };
        int fedAdv = 0;
        bool intervenedTriggered = false;
        using (var liveAdv = new StreamingLiveSession(pipe, preview, sinkAdv, from =>
        {
            int avail = Volatile.Read(ref fedAdv);
            return from >= avail ? Array.Empty<float>() : speech[from..avail];
        }, sinkAdv.GetCurrentTarget(), EffectiveStreamingTrack.DualTrack, PunctuationMode.Full, InputScene.Document)
        { PollMs = 40 })
        {
            liveAdv.Start();
            int step = 3200;
            for (int pos = step; pos <= speech.Length; pos += step)
            {
                Volatile.Write(ref fedAdv, Math.Min(pos, speech.Length));
                Thread.Sleep(45);
                if (!intervenedTriggered && sinkAdv.TotalEmitCalls > 0)
                {
                    // 模拟用户中途点击鼠标把光标点到了“重要原文”中间
                    sinkAdv.SimulateUserClickAndMoveCaret(4);
                    intervenedTriggered = true;
                }
            }
            Volatile.Write(ref fedAdv, speech.Length);
            var advDeadline = DateTime.UtcNow.AddMilliseconds(800);
            while (!intervenedTriggered && DateTime.UtcNow < advDeadline)
            {
                if (sinkAdv.TotalEmitCalls > 0)
                {
                    sinkAdv.SimulateUserClickAndMoveCaret(4);
                    intervenedTriggered = true;
                    break;
                }
                Thread.Sleep(25);
            }
            var srAdv = liveAdv.Finish(speech);
            Console.WriteLine($"      [v2.1 挪光标对抗] intervened={intervenedTriggered} backspaces={sinkAdv.TotalBackspacesSent} skipped={srAdv.CorrectionsSkippedBySafety} content={sinkAdv.Content}");
            Assert.True(intervenedTriggered, "对抗测试前置条件：第一轨应先产出初稿再模拟用户挪光标");
            Assert.Equal(0, sinkAdv.TotalBackspacesSent);
            Assert.True(sinkAdv.Content.StartsWith("重要原文不可破坏", StringComparison.Ordinal), sinkAdv.Content);
        }
    }

    [Trait("Category", "SlowModel")]
    [Fact] // v2.1.1 嘈杂环境双轨流式专项回归：高底噪自动静默第一轨 + 零前半句重复双写 + 抗噪准确度追平 v2.0.0 整段基线
    public void V211_NoisyEnvironmentStreaming_ZeroDuplicationAndPreservesNoiseRobustness()
    {
        if (TestEnv.ModelsDir == null || !TestEnv.HasVad)
        {
            Console.WriteLine("      未执行：无模型目录或 VAD");
            return;
        }
        var sv = ModelCatalog.SenseVoice;
        var streamModel = ModelCatalog.StreamingZipformer;
        var sft = PolishModelCatalog.Resolve(TestEnv.ModelsDir, PolishModelCatalog.AsrCorrector_15B.Id);
        if (!sv.IsInstalled(TestEnv.ModelsDir) || !streamModel.IsInstalled(TestEnv.ModelsDir) || sft == null)
        {
            Console.WriteLine("      未执行：缺少 SenseVoice / StreamingZipformer / 1.5B SFT 模型之一");
            return;
        }

        // 查找 12s 办公语料或测试音频
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? wps001 = null;
        while (dir != null)
        {
            var p = Path.Combine(dir.FullName, "corpus", "wps", "001.wav");
            if (File.Exists(p)) { wps001 = p; break; }
            dir = dir.Parent;
        }
        var wavPath = wps001 ?? TestEnv.TestWavs().FirstOrDefault().Wav;
        if (string.IsNullOrEmpty(wavPath)) { Console.WriteLine("      未执行：无测试音频"); return; }

        var clean = WavFile.Read16k(wavPath);
        if (clean.Length > 16000 * 12) clean = clean[..(16000 * 12)];
        float cleanRms = AudioUtil.Rms(clean);
        var rnd = new Random(2026);
        var noisy = new float[16000 + clean.Length + 16000];
        float noiseAmp = cleanRms * 0.35f;
        for (int i = 0; i < noisy.Length; i++)
            noisy[i] = (float)(rnd.NextDouble() - 0.5) * 2f * noiseAmp + 0.03f * MathF.Sin(2f * MathF.PI * 50f * i / 16000f);
        for (int i = 0; i < clean.Length; i++) noisy[16000 + i] += clean[i];

        using var rec = RecognizerFactory.Create(sv, TestEnv.ModelsDir, Hardware.DefaultThreads, "zh");
        using var polisher = new LlamaTextPolisher(sft, TestEnv.ModelsDir, Hardware.DefaultThreads);
        using var preview = new StreamingPreview(streamModel, TestEnv.ModelsDir, 2);
        var post = new TextPostProcessor(Lexicon.Empty, new PostProcessOptions());
        var pipe = new RecognitionPipeline(rec, new VadSegmenter(ModelCatalog.VadPath(TestEnv.ModelsDir)), post, polisher,
            new PipelinePolishConfig { Enabled = true, ShortTextThreshold = 4, TimeoutMs = 8000, LookupDecoding = true });

        var rBase = pipe.Process(clean);
        var sink = new InMemoryInputBoxSink("") { ProcessName = "WeChat.exe", UiaReadable = false };
        int fed = 0;
        using (var live = new StreamingLiveSession(pipe, preview, sink, from =>
        {
            int av = Volatile.Read(ref fed);
            return from >= av ? Array.Empty<float>() : noisy[from..av];
        }, sink.GetCurrentTarget(), EffectiveStreamingTrack.DualTrack, PunctuationMode.Full, InputScene.Document)
        { PollMs = 30 })
        {
            live.Start();
            for (int p = 3200; p <= noisy.Length; p += 3200) { Volatile.Write(ref fed, p); Thread.Sleep(45); }
            Volatile.Write(ref fed, noisy.Length);
            Thread.Sleep(200);
            var sr = live.Finish(noisy);
            var cerBox = ErrorRate.Compute(rBase.FinalText, sink.Content).Rate;
            Console.WriteLine($"      [v2.1.1 嘈杂双轨抗噪回归] CER={cerBox:P1} t1={sr.Track1DeltasEmitted} segs={sr.SegmentsCommitted} bs={sink.TotalBackspacesSent} -> {sink.Content}");
            Assert.Equal(RecognitionStatus.Ok, sr.Status);
            Assert.Equal(sr.FinalText, sink.Content); // 绝对零前半句重复双写！
            Assert.True(cerBox <= 0.15, $"嘈杂双轨 CER 过高 ({cerBox:P1}): ref={rBase.FinalText} box={sink.Content}");
        }

        // 同时验证 10 字中等短句带 27 字长 <ctx> 不再因复述上文触发 EmptyOutput 回退
        var ctxRetry = polisher.Polish("牛市输入不知道怎么样", new PolishOptions
        {
            CursorContext = "刚才发布了流式实时上屏功能，在输入框按下右Ctrl体验。",
            LookupDecoding = true,
            TimeoutMs = 8000,
        });
        Assert.True(ctxRetry.Ok && !string.IsNullOrWhiteSpace(ctxRetry.Text), $"中等短句长上下文复述未成功兜底重试: '{ctxRetry.Text}'");
    }
}

public class V220OfficeAntiInterferenceAndSpeakerLockTests
{
    [Fact] // v2.2.0 三档拾音抗干扰与主说话人声纹锁默认配置与宽松校验
    public void V220_ConfigValidation_NoiseSuppressionAndSpeakerLockDefaults()
    {
        var def = new AppConfig();
        Assert.Equal("office", def.NoiseSuppressionMode);
        Assert.Equal(NoiseSuppressionProfile.Office, def.EffectiveNoiseSuppressionMode);
        Assert.False(def.SpeakerLockEnabled);
        Assert.True(Math.Abs(def.SpeakerLockThreshold - 0.42) < 1e-6);

        var q = ConfigService.FromJsonLenient((System.Text.Json.Nodes.JsonObject)System.Text.Json.Nodes.JsonNode.Parse("""{ "noiseSuppressionMode": "quiet", "speakerLockEnabled": true, "speakerLockThreshold": 0.48 }""")!);
        Assert.Equal(NoiseSuppressionProfile.Quiet, q.EffectiveNoiseSuppressionMode);
        Assert.True(q.SpeakerLockEnabled);
        Assert.True(Math.Abs(q.SpeakerLockThreshold - 0.48) < 1e-6);

        var st = ConfigService.FromJsonLenient((System.Text.Json.Nodes.JsonObject)System.Text.Json.Nodes.JsonNode.Parse("""{ "noiseSuppressionMode": "strong" }""")!);
        Assert.Equal(NoiseSuppressionProfile.Strong, st.EffectiveNoiseSuppressionMode);

        var bad = ConfigService.FromJsonLenient((System.Text.Json.Nodes.JsonObject)System.Text.Json.Nodes.JsonNode.Parse("""{ "noiseSuppressionMode": "turbo_invalid", "speakerLockThreshold": 9.9 }""")!);
        Assert.Equal("office", bad.NoiseSuppressionMode);
        Assert.True(Math.Abs(bad.SpeakerLockThreshold - 0.42) < 1e-6);

        // WASAPI 语音通信模式默认首选且设备枚举零异常
        using var mic = new VoiceInput.Platform.MicrophoneCapture();
        Assert.True(mic.PreferWasapi);
        var devs = VoiceInput.Platform.MicrophoneCapture.ListDevices();
        Assert.True(devs != null);
    }

    [Fact] // v2.2.0 SenseVoice 原生音频事件与低置信度噪声幻觉拒识过滤器
    public void V220_SenseVoiceRejectionFilter_EventsAndLowConfidenceHallucinations()
    {
        Assert.True(SenseVoiceRejectionFilter.ShouldReject(new RecognitionOutput("嗯", "<|NOSPEECH|>"), out var r1));
        Assert.Equal("event_nospeech", r1);

        Assert.True(SenseVoiceRejectionFilter.ShouldReject(new RecognitionOutput("谢谢大家", "<|Applause|>"), out _));
        Assert.True(SenseVoiceRejectionFilter.ShouldReject(new RecognitionOutput("嗯啊", "<|Coughing|>"), out _));
        Assert.True(SenseVoiceRejectionFilter.ShouldReject(new RecognitionOutput("好的", "<|BGM|>"), out _));

        // 轻音乐背景下的真实长句（>6字）不得误拒
        Assert.False(SenseVoiceRejectionFilter.ShouldReject(new RecognitionOutput("今天下午三点在三楼会议室讨论司库报表", "<|BGM|>"), out _));
        // 正常人声事件放行
        Assert.False(SenseVoiceRejectionFilter.ShouldReject(new RecognitionOutput("好的", "<|Speech|>", "zh", "<|NEUTRAL|>", -0.25f), out _));
        // 极低声学置信度短幻觉拒识
        Assert.True(SenseVoiceRejectionFilter.ShouldReject(new RecognitionOutput("嗯", "<|Speech|>", "zh", "<|NEUTRAL|>", -2.30f), out var rLow));
        Assert.Contains("low_conf", rLow);
    }

    [Trait("Category", "SlowModel")]
    [Fact] // v2.2.0 核心红线实测：嘈杂办公环境静默 5 秒（敲键盘/撞击/远处微弱同事闲聊/50Hz底噪）0 误出字 + GTCRN 降噪长句零退化
    public void V220_OfficeSilent5SecZeroFalseTriggerAndGtcrnDenoiserEndToEnd()
    {
        if (TestEnv.ModelsDir == null || !TestEnv.HasVad || !ModelCatalog.HasDenoiser(TestEnv.ModelsDir))
        {
            Console.WriteLine("      未执行：缺少 VAD 或 GTCRN 神经降噪模型");
            return;
        }
        var sv = ModelCatalog.SenseVoice;
        if (!sv.IsInstalled(TestEnv.ModelsDir)) { Console.WriteLine("      未执行：缺少 SenseVoice"); return; }

        var rnd = new Random(2201);
        using var denoiser = SpeechDenoiser.TryCreate(TestEnv.ModelsDir, 1);
        Assert.True(denoiser != null, "GTCRN 神经降噪模型加载失败");
        using var rec = RecognizerFactory.Create(sv, TestEnv.ModelsDir, Hardware.DefaultThreads, "zh");
        var post = new TextPostProcessor(Lexicon.Empty, new PostProcessOptions());
        var pipe = new RecognitionPipeline(rec, new VadSegmenter(ModelCatalog.VadPath(TestEnv.ModelsDir)), post)
        {
            AudioPreprocessEnabled = true,
            NoiseSuppression = NoiseSuppressionProfile.Office,
        };
        pipe.UpdateDenoiser(denoiser);

        // 场景 1：5 秒办公室静默 + 突发键盘敲击/椅子拖动脉冲（旧版 4× 轻声兜底极易误放行！）
        var silentClicks = new float[16000 * 5];
        for (int i = 0; i < silentClicks.Length; i++)
            silentClicks[i] = (float)(rnd.NextDouble() - 0.5) * 0.028f + 0.02f * MathF.Sin(2f * MathF.PI * 50f * i / 16000f);
        for (int burst = 0; burst < 10; burst++)
        {
            int pos = 4000 + burst * 7200;
            for (int k = 0; k < 480 && pos + k < silentClicks.Length; k++)
                silentClicks[pos + k] += (float)(rnd.NextDouble() - 0.5) * 0.22f * MathF.Exp(-k / 140f);
        }
        var preCheck = AudioPreprocessor.ProcessWithStats(silentClicks, NoiseSuppressionProfile.Office, denoiser);
        Assert.False(preCheck.HasQuietSpeechCandidate, "标准办公模式下严禁开启 4× 轻声兜底放大杂音");
        var rClicks = pipe.Process(silentClicks);
        Console.WriteLine($"      [v2.2 静默5s+键盘敲击] status={rClicks.Status} filtered={rClicks.FilteredChunks} text='{rClicks.FinalText}'");
        Assert.Equal(RecognitionStatus.NoSpeech, rClicks.Status);

        // 场景 2：5 秒本人沉默 + 3–4 米外远处微弱同事闲聊（~0.0045 RMS 真实人声 + 办公底噪）
        var sample = TestEnv.TestWavs().First();
        var colleagueRaw = WavFile.Read16k(sample.Wav);
        float cRms = AudioUtil.Rms(colleagueRaw);
        var farColleague = new float[16000 * 5];
        for (int i = 0; i < farColleague.Length; i++)
            farColleague[i] = (float)(rnd.NextDouble() - 0.5) * 0.016f;
        float farScale = 0.0045f / MathF.Max(cRms, 1e-4f);
        for (int i = 0; i < Math.Min(colleagueRaw.Length, farColleague.Length - 8000); i++)
            farColleague[4000 + i] += colleagueRaw[i] * farScale;
        var rFar = pipe.Process(farColleague);
        Console.WriteLine($"      [v2.2 静默5s+远场微弱同事说话] status={rFar.Status} filtered={rFar.FilteredChunks} text='{rFar.FinalText}'");
        Assert.Equal(RecognitionStatus.NoSpeech, rFar.Status);

        // 场景 3：正常近场说话叠加 35% 办公室强噪声 + 50Hz 工频 → GTCRN 神经降噪稳定识别、耗时极低、不退化
        var clean = colleagueRaw;
        var baseRes = pipe.Process(clean);
        Assert.Equal(RecognitionStatus.Ok, baseRes.Status);
        var noisySpeech = new float[clean.Length + 32000];
        float nAmp = cRms * 0.35f;
        for (int i = 0; i < noisySpeech.Length; i++)
            noisySpeech[i] = (float)(rnd.NextDouble() - 0.5) * 2f * nAmp + 0.03f * MathF.Sin(2f * MathF.PI * 50f * i / 16000f);
        for (int i = 0; i < clean.Length; i++) noisySpeech[16000 + i] += clean[i];

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var denoisedCheck = denoiser!.Denoise(noisySpeech);
        sw.Stop();
        Assert.True(denoisedCheck.Length > 0);

        var rNoisy = pipe.Process(noisySpeech);
        var cer = ErrorRate.Compute(baseRes.FinalText, rNoisy.FinalText).Rate;
        Console.WriteLine($"      [v2.2 GTCRN神经降噪+35%底噪] denoise={sw.ElapsedMilliseconds}ms CER={cer:P1} -> {rNoisy.FinalText}");
        Assert.Equal(RecognitionStatus.Ok, rNoisy.Status);
        Assert.True(cer <= 0.20, $"GTCRN 降噪后强噪识别退化 CER={cer:P1}: base={baseRes.FinalText} noisy={rNoisy.FinalText}");

        // 场景 4：流式 OnlineSpeechDenoiserSession 200ms 分块冒烟
        using var online = denoiser.TryCreateOnlineSession();
        Assert.True(online != null);
        int outTotal = 0;
        for (int off = 0; off + 3200 <= clean.Length; off += 3200)
            outTotal += online!.ProcessChunk(clean[off..(off + 3200)]).Length;
        Assert.True(outTotal > 0);
    }

    [Trait("Category", "SlowModel")]
    [Fact] // v2.2.0 本机 CAM++ 5秒声纹门控真实多说话人实测：邻座同事大声打电话 100% 拦截、本人正常说话 100% 放行、关闭即物理删除
    public void V220_RealCamPlusPlusSpeakerGuard_BlocksColleagueAcceptsOwnerAndDeletesOnDisable()
    {
        if (TestEnv.ModelsDir == null || !TestEnv.HasVad || !ModelCatalog.HasSpeakerModel(TestEnv.ModelsDir))
        {
            Console.WriteLine("      未执行：缺少 VAD 或 CAM++ 声纹模型");
            return;
        }
        var sv = ModelCatalog.SenseVoice;
        if (!sv.IsInstalled(TestEnv.ModelsDir)) { Console.WriteLine("      未执行：缺少 SenseVoice"); return; }

        // 选取两位不同真人说话人的普通话音频：
        // 说话人 A（机主）：zipformer test_wavs/0.wav（前段建档，后段 + 1.wav 或同源音频验证）
        // 说话人 B（邻座打电话同事）：sensevoice test_wavs/zh.wav（完全不同的真实说话人，满音量！）
        var spkAWav0 = Path.Combine(TestEnv.ModelsDir, ModelCatalog.ZipformerCtc.DirName, "test_wavs", "0.wav");
        var spkAWav1 = Path.Combine(TestEnv.ModelsDir, ModelCatalog.ZipformerCtc.DirName, "test_wavs", "1.wav");
        var spkBWav = Path.Combine(TestEnv.ModelsDir, ModelCatalog.SenseVoice.DirName, "test_wavs", "zh.wav");
        if (!File.Exists(spkAWav0) || !File.Exists(spkAWav1) || !File.Exists(spkBWav))
        {
            Console.WriteLine("      未执行：缺少多说话人测试 WAV");
            return;
        }

        var ownerWav0 = WavFile.Read16k(spkAWav0);
        var ownerWav1 = WavFile.Read16k(spkAWav1);
        var colleagueWav = WavFile.Read16k(spkBWav);

        var tempDir = TestEnv.TempDir();
        var profileFile = Path.Combine(tempDir, "speaker_profile.json");
        try
        {
            using var denoiser = SpeechDenoiser.TryCreate(TestEnv.ModelsDir, 1);
            using var guard = new SpeakerGuard(ModelCatalog.SpeakerModelPath(TestEnv.ModelsDir), profileFile);
            using var rec = RecognizerFactory.Create(sv, TestEnv.ModelsDir, Hardware.DefaultThreads, "zh");
            var vad = new VadSegmenter(ModelCatalog.VadPath(TestEnv.ModelsDir));
            var post = new TextPostProcessor(Lexicon.Empty, new PostProcessOptions());
            var pipe = new RecognitionPipeline(rec, vad, post)
            {
                AudioPreprocessEnabled = true,
                NoiseSuppression = NoiseSuppressionProfile.Office,
            };
            pipe.UpdateDenoiser(denoiser);

            // 1) 模拟 5 秒建档：机主朗读两句（取 ownerWav0 前 2.6s 与后 2.6s 建档，用完全未见过的 ownerWav1 做跨句真实验证！）
            int split = ownerWav0.Length / 2;
            var enrollRes = guard.Enroll(new[] { ownerWav0[..split], ownerWav0[split..] }, vad, denoiser);
            Console.WriteLine($"      [v2.2 CAM++ 5秒建档] ok={enrollRes.Ok} sec={enrollRes.ActiveSeconds:F2}s selfSim={enrollRes.SelfConsistency:F2} rms={enrollRes.CalibratedSpeechRms:F4} msg={enrollRes.Message}");
            Assert.True(enrollRes.Ok, enrollRes.Message);
            Assert.True(guard.IsActive);
            Assert.True(File.Exists(profileFile));
            // 严守 HC-4：目录下绝不允许出现任何 .wav 原始录音文件
            Assert.Equal(0, Directory.GetFiles(tempDir, "*.wav").Length);
            Assert.Equal(192, guard.ProfileSnapshot!.Embedding.Length);

            pipe.UpdateSpeakerGuard(guard, SpeakerGuard.DefaultThreshold);

            // 2) 本人说另一句全新句子（ownerWav1，完全未参与建档）→ 相似度高，100% 放行识别！
            var ownerCheck = guard.Verify(ownerWav1, SpeakerGuard.DefaultThreshold);
            var rOwner = pipe.Process(ownerWav1);
            Console.WriteLine($"      [v2.2 本人跨句核验] accepted={ownerCheck.Accepted} sim={ownerCheck.Similarity:F3} status={rOwner.Status} -> {rOwner.FinalText}");
            Assert.True(ownerCheck.Accepted, $"本人跨句被误拒: sim={ownerCheck.Similarity:F3}");
            Assert.Equal(RecognitionStatus.Ok, rOwner.Status);
            Assert.True(rOwner.FinalText.Length >= 6, rOwner.FinalText);

            // 3) 邻座同事 B 满音量清晰说话（colleagueWav）→ 声纹不匹配，100% 拦截且标记 RejectedBySpeaker！
            var colCheck = guard.Verify(colleagueWav, SpeakerGuard.DefaultThreshold);
            var rColleague = pipe.Process(colleagueWav);
            Console.WriteLine($"      [v2.2 邻座同事大声说话拦截] accepted={colCheck.Accepted} sim={colCheck.Similarity:F3} status={rColleague.Status} rejectedBySpeaker={rColleague.RejectedBySpeaker}");
            Assert.False(colCheck.Accepted, $"邻座同事未被拦截: sim={colCheck.Similarity:F3}");
            Assert.Equal(RecognitionStatus.NoSpeech, rColleague.Status);
            Assert.True(rColleague.RejectedBySpeaker, "应明确标记 RejectedBySpeaker 供浮窗提示");

            // 4) 开启声纹锁时，若用户同时选了双轨流式，自动降级为方案一防未核验第一轨泄漏同事说话
            var dummySink = new FakeZeroSink();
            using (var live = new StreamingLiveSession(pipe, null, dummySink, _ => Array.Empty<float>(),
                dummySink.GetCurrentTarget(), EffectiveStreamingTrack.DualTrack, PunctuationMode.Full, InputScene.Document))
            {
                Assert.Equal(EffectiveStreamingTrack.SegmentDirect, live.Track);
            }

            // 5) 隐私红线 HC-4：关闭开关即刻物理删除 speaker_profile.json
            guard.SetEnabled(false);
            Assert.False(guard.IsActive);
            Assert.False(File.Exists(profileFile));
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    private sealed class FakeZeroSink : IStreamingInputSink
    {
        public bool UserIntervened => false;
        public void ResetUserIntervention() { }
        public StreamingTargetSnapshot GetCurrentTarget() => new((nint)0x1001, 100, "WINWORD.EXE", true, false, false);
        public (bool Readable, string Text) ReadCaretBefore(int maxChars, int timeoutMs) => (true, "");
        public bool EmitDelta(string text, StreamingTargetSnapshot target) => true;
        public bool ApplyCorrection(int backspaceCount, string appendText, StreamingTargetSnapshot target) => true;
    }
}

public class V230Phase1Tests
{
    [Trait("Category", "SlowModel")]
    [Fact] // v2.3.0 解耦润色线程、SIMD ArgMax 逐位等价、旧版 dual 配置迁移、会话实体池隔离与非阻塞剪贴板
    public void V230_Threads_SimdArgMax_ConfigMigration_EntityPool_AndNonBlockingInserter()
    {
        // 1) 解耦线程：默认润色线程 >= 默认 ASR 线程且受限 ≤ 8（4C8T 本机取 6 线程）
        Assert.True(Hardware.DefaultPolishThreads >= Hardware.DefaultThreads);
        Assert.True(Hardware.DefaultPolishThreads <= 8);
        var defCfg = new AppConfig();
        Assert.Equal(Hardware.DefaultPolishThreads, defCfg.EffectivePolishThreads);
        var manualCfg = new AppConfig { NumThreads = 2 };
        Assert.Equal(2, manualCfg.EffectivePolishThreads);

        // 2) SIMD ArgMax 与标量版 100% 逐位一致（含 151,936 大词表、平局最小下标、全负数、未对齐长度与 NaN 防御）
        var rnd = new Random(2302);
        var big = new float[151936];
        for (int i = 0; i < big.Length; i++) big[i] = (float)(rnd.NextDouble() * 40.0 - 20.0);
        big[77777] = 99.5f;
        big[123456] = 99.5f; // 平局必须取较小下标 77777
        Assert.Equal(77777, LlamaTextPolisher.ArgMaxSpan(big));

        var negOnly = new float[] { -9.5f, -3.2f, -3.2f, -100f, -4.1f, -3.2f, -8f, -9f, -1f, -1f };
        Assert.Equal(8, LlamaTextPolisher.ArgMaxSpan(negOnly));

        var withNan = new float[64];
        Array.Fill(withNan, -5f);
        withNan[17] = float.NaN;
        withNan[43] = 2.5f;
        Assert.Equal(43, LlamaTextPolisher.ArgMaxSpan(withNan));

        // 3) 旧版升级配置迁移：老用户（wizardCompleted=true, 无 configSchemaVersion）残留 dual → 自动迁回 off；
        //    v2.3.0 显式重选或企业 policy 强制设置均完整保留
        var legacyNode = (System.Text.Json.Nodes.JsonObject)System.Text.Json.Nodes.JsonNode.Parse(
            """{ "wizardCompleted": true, "streamingInputMode": "dual" }""")!;
        var migrated = ConfigService.FromJsonLenient(legacyNode);
        Assert.Equal("off", migrated.StreamingInputMode);
        Assert.Equal(AppConfig.CurrentConfigSchemaVersion, migrated.ConfigSchemaVersion);

        var explicitV23 = ConfigService.FromJsonLenient((System.Text.Json.Nodes.JsonObject)System.Text.Json.Nodes.JsonNode.Parse(
            """{ "configSchemaVersion": 230, "wizardCompleted": true, "streamingInputMode": "dual" }""")!);
        Assert.Equal("dual", explicitV23.StreamingInputMode);

        var policy = new PolicyConfig
        {
            Values = (System.Text.Json.Nodes.JsonObject)System.Text.Json.Nodes.JsonNode.Parse("""{ "streamingInputMode": "dual" }""")!,
        };
        var merged = ConfigService.Merge(migrated, policy);
        Assert.Equal("dual", merged.StreamingInputMode);

        // 4) 纯内存会话实体池：按进程严格隔离，切应用/清空即刻清零（严守 HC-4）
        var mem = new SessionContextMemory();
        mem.Record("winword.exe", "请核对司库国资监管平台的银企直联台账。");
        var entWord = mem.GetSessionEntities("winword.exe");
        Assert.NotEmpty(entWord);
        Assert.True(entWord.Any(e => e.Contains("司库") || e.Contains("银企直联")), string.Join(",", entWord));
        Assert.Empty(mem.GetSessionEntities("wechat.exe"));
        mem.Clear();
        Assert.Empty(mem.GetSessionEntities("winword.exe"));

        // 5) TextInserter 非阻塞异步剪贴板恢复接口健壮性
        using var ins = new VoiceInput.Platform.TextInserter();
        Assert.False(ins.HasPendingClipboardRestore);
        ins.FlushPendingClipboardRestore();
    }

    [Trait("Category", "SlowModel")]
    [Fact] // v2.3.0 VadSegmenter 会话复用池：连续复用零漂移 + 显著提速
    public void V230_VadSegmenter_PooledReuseZeroDriftAndFast()
    {
        if (!TestEnv.HasVad || !TestEnv.TestWavs().Any()) { Console.WriteLine("      未执行：缺少 VAD 或测试音频"); return; }
        using var vad = new VadSegmenter(ModelCatalog.VadPath(TestEnv.ModelsDir!));
        var speech = WavFile.Read16k(TestEnv.TestWavs().First().Wav);
        var audio = AudioUtil.Concat(new[] { AudioUtil.Silence(1.0), speech, AudioUtil.Silence(1.0) });

        var first = vad.Detect(audio, 0.55f);
        Assert.NotEmpty(first);
        // 交替不同阈值调用再切回，确认状态与采样计数 100% 归零无串扰
        _ = vad.Detect(audio, 0.65f);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 4; i++)
        {
            var again = vad.Detect(audio, 0.55f);
            Assert.Equal(first.Count, again.Count);
            for (int k = 0; k < first.Count; k++)
                Assert.Equal(first[k], again[k]);
        }
        sw.Stop();
        double avgMs = sw.Elapsed.TotalMilliseconds / 4.0;
        Console.WriteLine($"      [v2.3 VAD 复用池] {audio.Length / 16000.0:F1}s 音频热检测均值={avgMs:F1}ms (旧版新建约 59ms)");
        Assert.True(avgMs < 80.0, $"VAD 复用池耗时异常: {avgMs:F1}ms");
    }

    [Trait("Category", "SlowModel")]
    [Fact] // v2.3.0 录音期全时在线 GTCRN + 流式 VAD + 动态 0ms 尾静音 + 静息抗噪波形 + 停顿投机预识别端到端实测
    public void V230_LiveFrontEnd_OnlineGtcrn_SpeculativePauseAsr_AndEndToEndSpeedBenchmark()
    {
        if (TestEnv.ModelsDir == null || !TestEnv.HasVad || !ModelCatalog.HasDenoiser(TestEnv.ModelsDir))
        {
            Console.WriteLine("      未执行：缺少 VAD 或 GTCRN 模型");
            return;
        }
        var sv = ModelCatalog.SenseVoice;
        if (!sv.IsInstalled(TestEnv.ModelsDir)) { Console.WriteLine("      未执行：缺少 SenseVoice"); return; }
        var zhWavPath = Path.Combine(TestEnv.ModelsDir, sv.DirName, "test_wavs", "zh.wav");
        if (!File.Exists(zhWavPath)) { Console.WriteLine("      未执行：缺少 zh.wav"); return; }

        var cleanSpeech = WavFile.Read16k(zhWavPath);
        var polishModel = PolishModelCatalog.Resolve(TestEnv.ModelsDir, "auto");

        using var denoiser = SpeechDenoiser.TryCreate(TestEnv.ModelsDir, 1);
        using var vad = new VadSegmenter(ModelCatalog.VadPath(TestEnv.ModelsDir));
        using var rec = RecognizerFactory.Create(sv, TestEnv.ModelsDir, Hardware.DefaultThreads, "zh");
        using var polisher = polishModel != null ? new LlamaTextPolisher(polishModel, TestEnv.ModelsDir, Hardware.DefaultPolishThreads) : null;
        using var host = new LiveAudioFrontEndHost();
        var post = new TextPostProcessor(Lexicon.Empty, new PostProcessOptions());
        var pipe = new RecognitionPipeline(rec, vad, post, polisher, new PipelinePolishConfig { Enabled = polisher != null })
        {
            AudioPreprocessEnabled = true,
            NoiseSuppression = NoiseSuppressionProfile.Office,
        };
        pipe.UpdateDenoiser(denoiser);

        // 预热模型（模拟常驻程序真实稳态）
        _ = pipe.Process(cleanSpeech);

        // 场景 1：清洁语音 + 300ms 末尾静音 → 录音期实时流式 GTCRN + 动态 TailMs=0 + 识别出“开放时间”！
        var cleanWithTail = AudioUtil.Concat(new[] { cleanSpeech, AudioUtil.Silence(0.35) });
        float maxDisplayDuringSpeech = 0f;
        var liveBuf = new AudioBuffer();
        using (var live = host.StartSession(NoiseSuppressionProfile.Office, true, denoiser, vad, 0f,
            lvl => { if (lvl > maxDisplayDuringSpeech) maxDisplayDuringSpeech = lvl; },
            from => liveBuf.CopyFrom(from)))
        {
            const int chunk = 640; // 40ms
            for (int off = 0; off < cleanWithTail.Length; off += chunk)
            {
                int len = Math.Min(chunk, cleanWithTail.Length - off);
                liveBuf.Append(cleanWithTail[off..(off + len)]);
                live.SignalDataAvailable();
                Thread.Sleep(4);
            }
            // 等待后台处理到最新采样
            var waitSw = System.Diagnostics.Stopwatch.StartNew();
            while (live.ProcessedRawSamples < cleanWithTail.Length && waitSw.ElapsedMilliseconds < 4000)
                Thread.Sleep(10);

            Assert.True(live.IsOnlineDenoising);
            Assert.True(live.HasAnySpeech, "应检测到有效人声");
            Assert.True(maxDisplayDuringSpeech > 0.01f, "本人说话时浮窗干净波形应明显起伏");
            Assert.Equal(0, live.SuggestedTailMs); // 末尾 350ms 静音 → 0ms 立即收口！

            var swRel = System.Diagnostics.Stopwatch.StartNew();
            var liveRes = live.Finish(cleanWithTail);
            var rClean = pipe.Process(liveRes.Audio, alreadyOnlineDenoised: liveRes.AlreadyOnlineDenoised, preDenoiseFloorRms: liveRes.RawFloorRms);
            swRel.Stop();

            Console.WriteLine($"      [v2.3 清洁句全时在线GTCRN] finish={liveRes.FinishMs:F1}ms VAD={rClean.VadMs:F0}ms ASR={rClean.AsrMs:F0}ms Polish={rClean.PolishMs:F0}ms totalRel={swRel.ElapsedMilliseconds}ms -> {rClean.FinalText}");
            Assert.True(liveRes.AlreadyOnlineDenoised);
            Assert.True(liveRes.FinishMs < 200, $"在线 GTCRN 收口过慢: {liveRes.FinishMs:F1}ms");
            Assert.Equal(RecognitionStatus.Ok, rClean.Status);
            Assert.Contains("开放时间", rClean.FinalText); // v2.3.0 彻底根治 SenseVoice“开饭时间”误识！
        }

        // 场景 2：35% 强办公噪声 + 50Hz 工频 → 全时在线 GTCRN 在说话期算完，松手不再暴涨 2 秒！
        var rnd = new Random(2309);
        float cRms = AudioUtil.Rms(cleanSpeech);
        var noisySpeech = new float[cleanSpeech.Length + 16000];
        float nAmp = cRms * 0.35f;
        for (int i = 0; i < noisySpeech.Length; i++)
            noisySpeech[i] = (float)(rnd.NextDouble() - 0.5) * 2f * nAmp + 0.03f * MathF.Sin(2f * MathF.PI * 50f * i / 16000f);
        for (int i = 0; i < cleanSpeech.Length; i++) noisySpeech[8000 + i] += cleanSpeech[i];

        var noisyBuf = new AudioBuffer();
        using (var liveNoisy = host.StartSession(NoiseSuppressionProfile.Office, true, denoiser, vad, 0f, null, from => noisyBuf.CopyFrom(from)))
        {
            const int chunk = 1600; // 100ms
            for (int off = 0; off < noisySpeech.Length; off += chunk)
            {
                int len = Math.Min(chunk, noisySpeech.Length - off);
                noisyBuf.Append(noisySpeech[off..(off + len)]);
                liveNoisy.SignalDataAvailable();
                Thread.Sleep(8);
            }
            var waitSw = System.Diagnostics.Stopwatch.StartNew();
            while (liveNoisy.ProcessedRawSamples < noisySpeech.Length && waitSw.ElapsedMilliseconds < 5000)
                Thread.Sleep(10);

            var swRel = System.Diagnostics.Stopwatch.StartNew();
            var liveRes = liveNoisy.Finish(noisySpeech);
            var rNoisy = pipe.Process(liveRes.Audio, alreadyOnlineDenoised: liveRes.AlreadyOnlineDenoised, preDenoiseFloorRms: liveRes.RawFloorRms);
            swRel.Stop();

            double noisyCer = ErrorRate.Compute("开放时间早上9点至下午5点", rNoisy.FinalText).Rate;
            Console.WriteLine($"      [v2.3 35%强噪在线GTCRN] finish={liveRes.FinishMs:F1}ms VAD={rNoisy.VadMs:F0}ms ASR={rNoisy.AsrMs:F0}ms Polish={rNoisy.PolishMs:F0}ms totalRel={swRel.ElapsedMilliseconds}ms CER={noisyCer:P1} -> {rNoisy.FinalText}");
            Assert.True(liveRes.AlreadyOnlineDenoised);
            Assert.Equal(RecognitionStatus.Ok, rNoisy.Status);
            Assert.True(noisyCer <= 0.25, $"35% 强噪在线 GTCRN 识别退化 CER={noisyCer:P1}: {rNoisy.FinalText}");
            Assert.True(liveRes.FinishMs < 100, $"强噪在线收口不应回退到 1.8s 离线阻塞: {liveRes.FinishMs:F1}ms");
        }

        // 场景 3：办公室静默 3 秒 + 键盘敲击 + 远场微弱杂音 → 浮窗静息波形为 0 且 0 误出字
        var silentOffice = new float[16000 * 3];
        for (int i = 0; i < silentOffice.Length; i++)
            silentOffice[i] = (float)(rnd.NextDouble() - 0.5) * 0.016f + 0.02f * MathF.Sin(2f * MathF.PI * 50f * i / 16000f);
        var silBuf = new AudioBuffer();
        int nonZeroTicks = 0;
        using (var liveSil = host.StartSession(NoiseSuppressionProfile.Office, true, denoiser, vad, 0f,
            lvl => { if (lvl > 0.001f) nonZeroTicks++; },
            from => silBuf.CopyFrom(from)))
        {
            for (int off = 0; off < silentOffice.Length; off += 1600)
            {
                silBuf.Append(silentOffice[off..Math.Min(silentOffice.Length, off + 1600)]);
                liveSil.SignalDataAvailable();
            }
            var waitSw = System.Diagnostics.Stopwatch.StartNew();
            while (liveSil.ProcessedRawSamples < silentOffice.Length && waitSw.ElapsedMilliseconds < 4000)
                Thread.Sleep(10);

            var liveRes = liveSil.Finish(silentOffice);
            var rSil = pipe.Process(liveRes.Audio, alreadyOnlineDenoised: liveRes.AlreadyOnlineDenoised, preDenoiseFloorRms: liveRes.RawFloorRms);
            Console.WriteLine($"      [v2.3 办公静默抗噪波形] nonZeroDisplayTicks={nonZeroTicks} status={rSil.Status}");
            Assert.Equal(0, nonZeroTicks);
            Assert.Equal(RecognitionStatus.NoSpeech, rSil.Status);
        }

        // 场景 4：整段无损停顿投机预识别命中（松手前停顿 400ms → 松手后 ASR 几乎 0ms）+ 继续说话无损作废验证
        var specAudio = AudioUtil.Concat(new[] { cleanSpeech, AudioUtil.Silence(0.45) });
        var specBuf = new AudioBuffer();
        specBuf.Append(specAudio);
        using (var inc = new IncrementalSession(pipe, from => specBuf.CopyFrom(from))
        {
            PollMs = 30,
            EnableSpeculativeTail = true,
            SpeculativeSilenceSeconds = 0.28,
        })
        {
            inc.Start();
            // 确定性等待后台投机 ASR 完成（避免机器降频时固定 Sleep 造成抖动）
            var specWait = System.Diagnostics.Stopwatch.StartNew();
            while (!inc.HasSpeculativeCache && specWait.ElapsedMilliseconds < 5000)
                Thread.Sleep(25);
            var swSpec = System.Diagnostics.Stopwatch.StartNew();
            var rSpec = inc.Finish(specAudio);
            swSpec.Stop();
            Console.WriteLine($"      [v2.3 停顿投机命中] specHit={inc.SpeculativeAsrHit} postReleaseAsr={rSpec.AsrMs:F0}ms Polish={rSpec.PolishMs:F0}ms totalRel={swSpec.ElapsedMilliseconds}ms -> {rSpec.FinalText}");
            Assert.True(inc.SpeculativeAsrHit, "停顿 450ms 后应命中投机预识别缓存");
            Assert.True(rSpec.AsrMs < 80.0, $"命中投机缓存后松手 ASR 耗时应接近 0ms: {rSpec.AsrMs:F0}ms");
            Assert.Equal(RecognitionStatus.Ok, rSpec.Status);
            Assert.Contains("开放时间", rSpec.FinalText);
        }

        // 场景 5：投机触发后用户继续说话且松手前无新尾静音 → 旧投机缓存必须立即作废，前后两句 100% 完整无碎句无丢字
        var resumedBuf = new AudioBuffer();
        var part1 = AudioUtil.Concat(new[] { cleanSpeech, AudioUtil.Silence(0.45) });
        resumedBuf.Append(part1);
        using (var inc2 = new IncrementalSession(pipe, from => resumedBuf.CopyFrom(from))
        {
            PollMs = 30,
            MinSegmentSeconds = 12.0, // 确保不永久切段，专测投机作废
            EnableSpeculativeTail = true,
            SpeculativeSilenceSeconds = 0.28,
        })
        {
            inc2.Start();
            var specWait2 = System.Diagnostics.Stopwatch.StartNew();
            while (!inc2.HasSpeculativeCache && specWait2.ElapsedMilliseconds < 5000)
                Thread.Sleep(25);
            // 追加正在说话中的第 2 句（裁去尾部静音，模拟用户说完立刻松手）
            var activeSecond = cleanSpeech[..Math.Max(16000, cleanSpeech.Length - 8000)];
            resumedBuf.Append(activeSecond);
            var fullResumed = resumedBuf.ToArray();
            var rResumed = inc2.Finish(fullResumed);
            Console.WriteLine($"      [v2.3 投机后继续说话无损作废] specHit={inc2.SpeculativeAsrHit} len={rResumed.FinalText.Length} -> {rResumed.FinalText}");
            Assert.False(inc2.SpeculativeAsrHit, "用户继续说话且未再停顿时不得误用旧投机缓存");
            Assert.Equal(RecognitionStatus.Ok, rResumed.Status);
            int firstIdx = rResumed.FinalText.IndexOf("开放时间", StringComparison.Ordinal);
            int secondIdx = firstIdx >= 0 ? rResumed.FinalText.IndexOf("开放时间", firstIdx + 4, StringComparison.Ordinal) : -1;
            Assert.True(firstIdx >= 0 && secondIdx > firstIdx, $"继续说话后丢失内容: {rResumed.FinalText}");
        }
    }
}

public class V240Phase2CoreTests
{
    [Trait("Category", "SlowModel")]
    [Fact] // v2.4.0 Direct ONNX SenseVoice CTC 引擎：与 sherpa-onnx 输出 100% 对齐 + 真实 MeanLogProb/NoSpeechProb + Top-3 声学候选与管线救回
    public void V240_DirectSenseVoiceRecognizer_BitExact_Confidence_NoSpeech_AndTop3Rescue()
    {
        if (TestEnv.ModelsDir == null || !TestEnv.HasVad) { Console.WriteLine("      未执行：缺少模型或 VAD"); return; }
        var svModel = ModelCatalog.Find("sensevoice-small");
        if (svModel == null || !svModel.IsInstalled(TestEnv.ModelsDir)) { Console.WriteLine("      未执行：未安装 SenseVoice"); return; }

        int threads = Hardware.DefaultThreads;
        using var direct = new DirectSenseVoiceRecognizer(TestEnv.ModelsDir, threads, svModel, "zh");
        using var sherpa = new SenseVoiceRecognizer(TestEnv.ModelsDir, threads, svModel, "zh");

        // 1) zh.wav 对比：字面 100% 一致 + 真实置信度 + Top-3 捕捉“饭(0.705) | 放(0.289)”
        var svDir = svModel.DirIn(TestEnv.ModelsDir);
        var zhWavPath = Path.Combine(svDir, "test_wavs", "zh.wav");
        var enWavPath = Path.Combine(svDir, "test_wavs", "en.wav");
        if (!File.Exists(zhWavPath)) { Console.WriteLine("      未执行：缺少 zh.wav"); return; }

        var zhAudio = WavFile.Read16k(zhWavPath);
        // 预热一次
        _ = direct.RecognizeDetailed(zhAudio, Array.Empty<string>());
        _ = sherpa.RecognizeDetailed(zhAudio, Array.Empty<string>());

        var swDirect = System.Diagnostics.Stopwatch.StartNew();
        var dZh = direct.RecognizeDetailed(zhAudio, Array.Empty<string>());
        swDirect.Stop();

        var swSherpa = System.Diagnostics.Stopwatch.StartNew();
        var sZh = sherpa.RecognizeDetailed(zhAudio, Array.Empty<string>());
        swSherpa.Stop();

        Console.WriteLine($"      [v2.4 DirectONNX zh.wav] direct={swDirect.Elapsed.TotalMilliseconds:F1}ms sherpa={swSherpa.Elapsed.TotalMilliseconds:F1}ms MeanLogProb={dZh.MeanLogProb:F3} NoSpeechProb={dZh.NoSpeechProb:F3} hesitant={dZh.HesitantTokens?.Count ?? 0} text={dZh.Text}");
        Assert.Equal(sZh.Text, dZh.Text);
        Assert.NotNull(dZh.MeanLogProb);
        Assert.InRange(dZh.MeanLogProb!.Value, -3.0f, 0.0f);
        Assert.True(dZh.NoSpeechProb < 0.15f, $"正常人声 NoSpeechProb 过高: {dZh.NoSpeechProb:F3}");
        Assert.NotNull(dZh.HesitantTokens);
        Assert.True(dZh.HesitantTokens!.Any(h => h.BestText == "饭" && (h.RunnerUpText == "放" || h.ThirdText == "放")),
            $"未捕获 zh.wav 声学 Top-3 犹豫字 饭|放: {string.Join(", ", dZh.HesitantTokens!.Select(h => $"{h.BestText}({h.BestProb:F2})->{h.RunnerUpText}({h.RunnerUpProb:F2})/{h.ThirdText}"))}");

        // 2) en.wav 对比（auto 模式）：字面一致 + 捕获“code | gold”
        if (File.Exists(enWavPath))
        {
            using var directAuto = new DirectSenseVoiceRecognizer(TestEnv.ModelsDir, threads, svModel, "auto");
            using var sherpaAuto = new SenseVoiceRecognizer(TestEnv.ModelsDir, threads, svModel, "auto");
            var enAudio = WavFile.Read16k(enWavPath);
            var dEn = directAuto.RecognizeDetailed(enAudio, Array.Empty<string>());
            var sEn = sherpaAuto.RecognizeDetailed(enAudio, Array.Empty<string>());
            Console.WriteLine($"      [v2.4 DirectONNX en.wav] direct='{dEn.Text}' sherpa='{sEn.Text}' MeanLogProb={dEn.MeanLogProb:F3} hesitant={dEn.HesitantTokens?.Count ?? 0}");
            Assert.Equal(sEn.Text, dEn.Text);
            Assert.NotNull(dEn.HesitantTokens);
            Assert.True(dEn.HesitantTokens!.Any(h => h.BestText.Equals("code", StringComparison.OrdinalIgnoreCase) &&
                (h.RunnerUpText.Equals("gold", StringComparison.OrdinalIgnoreCase) || h.ThirdText.Equals("gold", StringComparison.OrdinalIgnoreCase))),
                $"未捕获 en.wav 声学 Top-3 犹豫词 code|gold");
        }

        // 3) 静音/低幅白噪：NoSpeechProb 显著升高或直接输出空文本，SenseVoiceRejectionFilter 可拦截短幻觉
        var rnd = new Random(2401);
        var ambientNoise = new float[16000 * 2];
        for (int i = 0; i < ambientNoise.Length; i++)
            ambientNoise[i] = (float)(rnd.NextDouble() - 0.5) * 0.015f;
        var dNoise = direct.RecognizeDetailed(ambientNoise, Array.Empty<string>());
        Console.WriteLine($"      [v2.4 DirectONNX 噪声] text='{dNoise.Text}' NoSpeechProb={dNoise.NoSpeechProb:F3} MeanLogProb={dNoise.MeanLogProb:F3}");
        Assert.True(string.IsNullOrWhiteSpace(dNoise.Text) || dNoise.NoSpeechProb >= 0.35f || SenseVoiceRejectionFilter.ShouldReject(dNoise, out _));

        // 显式校验 SenseVoiceRejectionFilter.ShouldReject 对高 NoSpeechProb 短幻觉的拦截
        var fakeHalluc = new RecognitionOutput("嗯。", MeanLogProb: -0.4f, NoSpeechProb: 0.55f);
        Assert.True(SenseVoiceRejectionFilter.ShouldReject(fakeHalluc, out var rejectReason));
        Assert.Contains("prob_nospeech", rejectReason);
        Assert.False(SenseVoiceRejectionFilter.ShouldReject(dZh, out _));

        // 4) RecognizerFactory 默认优先创建 DirectSenseVoiceRecognizer
        using var fromFactory = RecognizerFactory.Create(svModel, TestEnv.ModelsDir, threads, "zh");
        Assert.True(fromFactory is DirectSenseVoiceRecognizer, $"期望 DirectSenseVoiceRecognizer，实际 {fromFactory.GetType().Name}");

        // 5) 端到端管线：热词“开放时间”通过 Direct ONNX 声学 Top-3 直接救回（即使关闭 LLM 润色）
        using var vad = new VadSegmenter(ModelCatalog.VadPath(TestEnv.ModelsDir));
        var post = new TextPostProcessor(new Lexicon(new[] { "开放时间" }, Array.Empty<ReplaceRule>()), new PostProcessOptions());
        var pipe = new RecognitionPipeline(direct, vad, post) { AudioPreprocessEnabled = false };
        var res = pipe.Process(zhAudio);
        Assert.Equal(RecognitionStatus.Ok, res.Status);
        Assert.Contains("开放时间", res.FinalText);
        Console.WriteLine($"      [v2.4 管线声学 Top-3 热词救回] -> {res.FinalText}");

        // 6) 零热词端到端声学→语义桥接：即使词库完全为空，Direct ONNX 仍从“饭(0.705)|放(0.289)”自动提炼合法词“开放”注入 1.5B CandidateHotwords！
        IReadOnlyList<string>? capturedCandidates = null;
        var probePol = new FakePolisher
        {
            Impl = (raw, opts, _) =>
            {
                capturedCandidates = opts.CandidateHotwords;
                return new PolishCallResult { Text = raw.Replace("开饭", "开放"), ElapsedMs = 10 };
            },
        };
        var emptyPost = new TextPostProcessor(Lexicon.Empty, new PostProcessOptions());
        var pipeBridge = new RecognitionPipeline(direct, vad, emptyPost, probePol, new PipelinePolishConfig { Enabled = true, DynamicCandidateInjection = true })
        {
            AudioPreprocessEnabled = false,
        };
        var bridgeRes = pipeBridge.Process(zhAudio);
        Console.WriteLine($"      [v2.4 零热词声学→1.5B <ctx> 桥接] raw='{bridgeRes.RawText}' candidates=[{(capturedCandidates == null ? "null" : string.Join("、", capturedCandidates))}] -> {bridgeRes.FinalText}");
        Assert.Equal(RecognitionStatus.Ok, bridgeRes.Status);
        Assert.NotNull(capturedCandidates);
        Assert.True(capturedCandidates!.Contains("开放") || capturedCandidates!.Contains("开饭"),
            $"预期包含声学次优词 开放/开饭，实际=[{string.Join("、", capturedCandidates!)}]");
        Assert.Contains("开放时间", bridgeRes.FinalText);
    }

    [Trait("Category", "SlowModel")]
    [Fact] // v2.4.0 Vulkan 核显/独显原生加速探测、安全 CPU 回退与真实 1.5B 端到端延迟/内存基准对比
    public void V240_VulkanGpuOffload_Probe_Fallback_AndRealBenchmark()
    {
        // 1) 配置校验：默认 auto，支持 auto/on/off，非法值回退 auto
        var defCfg = new AppConfig();
        Assert.Equal("auto", defCfg.GpuAcceleration);
        Assert.Equal(GpuAccelerationPreference.Auto, LlamaTextPolisher.ParseGpuPreference("auto"));
        Assert.Equal(GpuAccelerationPreference.On, LlamaTextPolisher.ParseGpuPreference("on"));
        Assert.Equal(GpuAccelerationPreference.Off, LlamaTextPolisher.ParseGpuPreference("off"));
        defCfg.GpuAcceleration = "invalid_gpu_mode";
        ConfigService.Validate(defCfg);
        Assert.Equal("auto", defCfg.GpuAcceleration);

        if (TestEnv.ModelsDir == null) { Console.WriteLine("      未执行：无模型目录"); return; }
        var model = PolishModelCatalog.Resolve(TestEnv.ModelsDir, PolishModelCatalog.AsrCorrector_15B.Id)
                 ?? PolishModelCatalog.Installed(TestEnv.ModelsDir).FirstOrDefault();
        if (model == null) { Console.WriteLine("      未执行：未安装润色模型"); return; }

        bool vkAvail = LlamaTextPolisher.IsVulkanGpuAvailable(out var vkDesc, out bool isIgpu);
        Console.WriteLine($"      [v2.4 Vulkan 探测] available={vkAvail} isIntegrated={isIgpu} device={vkDesc ?? "(none)"}");

        string[] prompts =
        {
            "就是说请把开饭时间早上9点至下午5点发到群里",
            "那个关于三季度信息科技重点工作推进会，请资产财务部在周五前把两金压降台账核对完发给我一下",
            "接下来是用我自己的产品在进行语音输入我们首先显示的这个字就不够丝滑第二点就是我们的语义理解和纠正跟豆包有非常大的差距第三点就是我们要在嘈杂环境下也能保持非常高的识别准确度和极速的响应体验",
        };
        var opts = new PolishOptions { LookupDecoding = true, TimeoutMs = 15000 };

        // 2) Auto 模式验证：在独立显卡上自动启用 Vulkan，在共享内存核显上智能跳过核显走 CPU FlashAttn 防降速
        int polishThreads = Hardware.DefaultPolishThreads;
        var cpuOutputs = new string[prompts.Length];
        var cpuTimes = new double[prompts.Length];
        double cpuLoadMs, cpuMemMb;
        var swLoadCpu = System.Diagnostics.Stopwatch.StartNew();
        using (var autoPol = new LlamaTextPolisher(model, TestEnv.ModelsDir, polishThreads, GpuAccelerationPreference.Auto))
        {
            cpuLoadMs = swLoadCpu.Elapsed.TotalMilliseconds;
            if (vkAvail && isIgpu)
            {
                Assert.False(autoPol.UsingGpu);
                Assert.NotNull(autoPol.SkippedIntegratedGpu);
                Assert.Contains("FlashAttn", autoPol.ComputeBackend);
                Console.WriteLine($"      [Auto 策略] 检测到共享内存核显 {autoPol.SkippedIntegratedGpu} → 智能保持 {autoPol.ComputeBackend}（防核显降速并省 ~1GB 内存）");
            }
            var warm = autoPol.Polish(prompts[0], opts);
            Assert.True(warm.Ok, warm.Error ?? "auto warm failed");
            for (int i = 0; i < prompts.Length; i++)
            {
                var r = autoPol.Polish(prompts[i], opts);
                Assert.True(r.Ok, r.Error ?? $"auto prompt {i} failed");
                cpuOutputs[i] = r.Text;
                cpuTimes[i] = r.ElapsedMs;
                Console.WriteLine($"      [{autoPol.ComputeBackend} #{i} ({prompts[i].Length}字)] total={r.ElapsedMs:F0}ms (prefill={r.PrefillMs:F0}ms decode={r.DecodeMs:F0}ms steps={r.ForwardPasses} acc={r.DraftAcceptedTokens}/{r.DraftProposedTokens}) -> {r.Text}");
            }
            cpuMemMb = Hardware.PrivateBytes() / 1048576.0;
        }
        GC.Collect();
        GC.WaitForPendingFinalizers();

        // 3) Off 模式验证：强制纯 CPU，永不启用 GPU
        using (var offPol = new LlamaTextPolisher(model, TestEnv.ModelsDir, polishThreads, GpuAccelerationPreference.Off))
        {
            Assert.False(offPol.UsingGpu);
            Assert.Null(offPol.GpuDeviceDescription);
            Assert.Contains("CPU", offPol.ComputeBackend);
        }
        GC.Collect();
        GC.WaitForPendingFinalizers();

        // 4) On 模式验证：优先启用 Vulkan GPU（无 Vulkan 设备时静默回退 CPU）；核显上自动切换单 token mmv 通路确保稳定无超时且输出语义一致
        var swLoadGpu = System.Diagnostics.Stopwatch.StartNew();
        using (var gpuPol = new LlamaTextPolisher(model, TestEnv.ModelsDir, polishThreads, GpuAccelerationPreference.On))
        {
            double gpuLoadMs = swLoadGpu.Elapsed.TotalMilliseconds;
            Assert.Equal(vkAvail, gpuPol.UsingGpu);
            var warm = gpuPol.Polish(prompts[0], new PolishOptions { LookupDecoding = true, TimeoutMs = 45000 });
            Assert.True(warm.Ok, $"gpu warm failed: timedOut={warm.TimedOut} elapsed={warm.ElapsedMs:F0}ms err={warm.Error}");
            var r0 = gpuPol.Polish(prompts[0], opts);
            Assert.True(r0.Ok, $"gpu prompt 0 failed: timedOut={r0.TimedOut} elapsed={r0.ElapsedMs:F0}ms err={r0.Error}");
            double gpuMemMb = Hardware.PrivateBytes() / 1048576.0;
            double cer0 = ErrorRate.Compute(cpuOutputs[0], r0.Text).Rate;
            Console.WriteLine($"      [Vulkan On] backend={gpuPol.ComputeBackend} load={gpuLoadMs:F0}ms mem={gpuMemMb:F0}MB #0={r0.ElapsedMs:F0}ms CER={cer0:P1} | vs Auto(CPU FlashAttn) load={cpuLoadMs:F0}ms mem={cpuMemMb:F0}MB #0={cpuTimes[0]:F0}ms avg={cpuTimes.Average():F0}ms");
            Assert.True(cer0 <= 0.10, $"Vulkan 与 CPU 输出不一致 CER={cer0:P1}: cpu='{cpuOutputs[0]}' gpu='{r0.Text}'");
        }
    }

    [Fact] // v2.4.0 整洁安装目录结构：AppPaths/NativeLibraryLoader 自动从 bin\ 还原根目录 + 发布目录根目录零散落 DLL 强校验
    public void V240_CleanInstallLayout_AppPathsNativeLoaderAndPublishedTree()
    {
        // 1) 单元测试：模拟整洁安装树（root\bin\ 作为 BaseDirectory，root\native\ 放原生库，root\portable.txt 开启便携模式）
        var root = TestEnv.TempDir();
        var binDir = Path.Combine(root, "bin");
        var nativeDir = Path.Combine(root, "native");
        var assetsDir = Path.Combine(root, "assets");
        Directory.CreateDirectory(binDir);
        Directory.CreateDirectory(nativeDir);
        Directory.CreateDirectory(assetsDir);
        File.WriteAllText(Path.Combine(root, "typeoffline.exe"), "");
        File.WriteAllText(Path.Combine(root, "portable.txt"), "portable");
        File.WriteAllText(Path.Combine(nativeDir, "llama.dll"), "");
        File.WriteAllText(Path.Combine(assetsDir, "selftest_10s.wav"), "");

        var resolvedRoot = AppPaths.ResolveDefaultAppDir(binDir);
        Assert.Equal(root, resolvedRoot);
        Assert.Equal(nativeDir, NativeLibraryLoader.ResolveNativeDir(resolvedRoot, binDir));

        var prevData = Environment.GetEnvironmentVariable("OVI_DATA_ROOT");
        var prevModels = Environment.GetEnvironmentVariable("OVI_MODELS_DIR");
        try
        {
            Environment.SetEnvironmentVariable("OVI_DATA_ROOT", null);
            Environment.SetEnvironmentVariable("OVI_MODELS_DIR", null);
            var paths = new AppPaths(appDir: resolvedRoot);
            Assert.Equal(Path.Combine(root, "models"), paths.ModelsDir);
            Assert.Equal(Path.Combine(root, "lexicon", "default_hotwords.txt"), paths.BuiltinHotwordsFile);
            Assert.Equal(Path.Combine(root, "assets", "selftest_10s.wav"), paths.SelfTestWavPath);
            Assert.Equal(Path.Combine(root, "data", "Roaming", AppPaths.AppName), paths.RoamingDir);
            Assert.Equal(Path.Combine(root, "data", "Local", AppPaths.AppName), paths.LocalDir);
            Assert.Equal(nativeDir, paths.NativeDir);
        }
        finally
        {
            Environment.SetEnvironmentVariable("OVI_DATA_ROOT", prevData);
            Environment.SetEnvironmentVariable("OVI_MODELS_DIR", prevModels);
        }

        // 扁平开发/旧版目录无上级整洁标记时保持原目录不误判
        var flatBin = Path.Combine(TestEnv.TempDir(), "bin");
        Directory.CreateDirectory(flatBin);
        Assert.Equal(flatBin, AppPaths.ResolveDefaultAppDir(flatBin));
        Assert.Equal(flatBin, NativeLibraryLoader.ResolveNativeDir(flatBin, flatBin));

        // 2) 发布目录强校验（build-release.ps1 设置 OVI_PUBLISH_DIR 时自动执行）
        var pub = Environment.GetEnvironmentVariable("OVI_PUBLISH_DIR");
        if (!string.IsNullOrEmpty(pub) && Directory.Exists(pub))
        {
            var rootFiles = Directory.GetFiles(pub).Select(Path.GetFileName).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
            Console.WriteLine($"      [发布根目录文件 ({rootFiles.Count})] {string.Join(", ", rootFiles)}");
            Assert.Empty(rootFiles.Where(f => f!.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)));
            Assert.Empty(rootFiles.Where(f => f!.EndsWith(".json", StringComparison.OrdinalIgnoreCase)));
            Assert.True(File.Exists(Path.Combine(pub, "typeoffline.exe")), "根目录缺少 typeoffline.exe");
            Assert.True(File.Exists(Path.Combine(pub, "bin", "typeoffline.dll")), "bin\\ 缺少 typeoffline.dll");
            Assert.True(File.Exists(Path.Combine(pub, "bin", "hostfxr.dll")), "bin\\ 缺少 hostfxr.dll");
            Assert.True(File.Exists(Path.Combine(pub, "bin", "coreclr.dll")), "bin\\ 缺少 coreclr.dll");
            Assert.True(File.Exists(Path.Combine(pub, "native", "llama.dll")), "native\\ 缺少 llama.dll");
            Assert.True(File.Exists(Path.Combine(pub, "native", "ggml-vulkan.dll")), "native\\ 缺少 ggml-vulkan.dll");
            Assert.True(File.Exists(Path.Combine(pub, "native", "onnxruntime.dll")), "native\\ 缺少 onnxruntime.dll");
            Assert.True(File.Exists(Path.Combine(pub, "native", "sherpa-onnx-c-api.dll")), "native\\ 缺少 sherpa-onnx-c-api.dll");
            Assert.False(File.Exists(Path.Combine(pub, "native", "ggml-rpc.dll")), "HC-1 禁止包含 ggml-rpc.dll");
            Assert.True(File.Exists(Path.Combine(pub, "assets", "selftest_10s.wav")), "assets\\ 缺少 selftest_10s.wav");
            Assert.True(File.Exists(Path.Combine(pub, "tools", "VoiceInput.Bench.exe")), "tools\\ 缺少 VoiceInput.Bench.exe");
            Assert.True(File.Exists(Path.Combine(pub, "tools", "download-models.ps1")), "tools\\ 缺少 download-models.ps1");
            Assert.True(File.Exists(Path.Combine(pub, "docs", "THIRD_PARTY_NOTICES.md")), "docs\\ 缺少 THIRD_PARTY_NOTICES.md");
        }
    }
}

public class P0P1EngineeringGuardTests
{
    private sealed class TrackedNativeResource
    {
        public int DisposeCount;
        public int ActiveUsers;
        public int UseAfterFreeHits;

        public void Use()
        {
            if (Volatile.Read(ref DisposeCount) > 0)
                Interlocked.Increment(ref UseAfterFreeHits);
            Interlocked.Increment(ref ActiveUsers);
            Thread.SpinWait(50);
            if (Volatile.Read(ref DisposeCount) > 0)
                Interlocked.Increment(ref UseAfterFreeHits);
            Interlocked.Decrement(ref ActiveUsers);
        }

        public void Dispose()
        {
            if (Volatile.Read(ref ActiveUsers) > 0)
                Interlocked.Increment(ref UseAfterFreeHits);
            Interlocked.Increment(ref DisposeCount);
        }
    }

    [Fact] // P0-1 并发压力测试：RefCounted<T> 在 8 线程高频租借与热重载释放并发下，0 UAF、恰好释放 1 次
    public void RefCounted_ConcurrentAcquireReloadAndDispose_ZeroUseAfterFreeAndSingleDispose()
    {
        var tracked = new TrackedNativeResource();
        var rc = new RefCounted<TrackedNativeResource>(tracked, r => r.Dispose());
        int acquiredTotal = 0;

        var workers = Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            for (int i = 0; i < 250; i++)
            {
                if (!rc.TryAcquire(out var lease)) break;
                using (lease)
                {
                    Interlocked.Increment(ref acquiredTotal);
                    lease.Value.Use();
                }
            }
        })).ToArray();

        Thread.Sleep(5);
        // 模拟 ReloadModels()：先释放宿主所有权，再幂等二次释放
        rc.ReleaseOwner();
        rc.ReleaseOwner();
        Task.WaitAll(workers);

        Assert.True(acquiredTotal > 0, "应至少完成一次业务租借");
        Assert.True(rc.IsDisposed, "所有租借归还且宿主释放后必须完成销毁");
        Assert.Equal(0, rc.ActiveLeases);
        Assert.Equal(1, tracked.DisposeCount);
        Assert.Equal(0, tracked.UseAfterFreeHits);
        Assert.False(rc.TryAcquire(out var after));
        Assert.False(after.IsValid);
    }

    [Fact] // P0-1 重叠会话与退出释放：LiveAudioFrontEndHost 无并发 Reset 竞态，Dispose 延迟安全收口
    public void LiveAudioFrontEndHost_OverlappingSessionsAndDispose_SafeFallbackAndLeaseRelease()
    {
        var host = new LiveAudioFrontEndHost();
        using var s1 = host.StartSession(NoiseSuppressionProfile.Office, preprocessEnabled: true, denoiser: null, vad: null);
        using var s2 = host.StartSession(NoiseSuppressionProfile.Office, preprocessEnabled: true, denoiser: null, vad: null);

        var samples = new float[1600];
        s1.Enqueue(samples);
        s2.Enqueue(samples);
        host.Dispose();

        var r1 = s1.Finish(samples);
        var r2 = s2.Finish(samples);
        Assert.Equal(samples.Length, r1.Audio.Length);
        Assert.Equal(samples.Length, r2.Audio.Length);
        Assert.False(host.IsLeased);
    }

    [Fact] // P0-3 单源录音状态机：长按/免按/取消/会话回滚及多线程并发读取一致性
    public void RecordingStateMachine_TransitionsRollbackAndConcurrency_ThreadSafe()
    {
        var sm = new RecordingStateMachine();
        Assert.Equal(RecordingPhase.Idle, sm.Phase);
        Assert.False(sm.IsRecording);
        Assert.False(sm.TryEnd(out _));

        int s1 = sm.Begin(continuous: false);
        Assert.Equal(RecordingPhase.HoldRecording, sm.Phase);
        Assert.True(sm.IsRecording);
        Assert.False(sm.IsContinuous);
        Assert.True(sm.IsActiveSession(s1));

        // 错误 sessionId 回滚必须被忽略
        Assert.False(sm.TryRollback(s1 + 99));
        Assert.True(sm.IsRecording);

        // 正确 sessionId 回滚回到 Idle
        Assert.True(sm.TryRollback(s1));
        Assert.False(sm.IsRecording);
        Assert.False(sm.TryRollback(s1));

        int s2 = sm.Begin(continuous: true);
        Assert.True(sm.IsContinuous);
        Assert.True(sm.TryEnd(out bool wasContinuous));
        Assert.True(wasContinuous);
        Assert.False(sm.IsRecording);

        int s3 = sm.Begin(continuous: true);
        Assert.True(s3 > s2);
        Assert.True(sm.Cancel());
        Assert.False(sm.Cancel());

        // 多线程并发读写无异常
        var tasks = Enumerable.Range(0, 4).Select(id => Task.Run(() =>
        {
            for (int i = 0; i < 500; i++)
            {
                if (id == 0)
                {
                    int sid = sm.Begin((i & 1) == 0);
                    if ((i & 3) == 0) sm.TryRollback(sid);
                    else sm.TryEnd(out _);
                }
                else
                {
                    _ = sm.Phase;
                    _ = sm.IsRecording;
                    _ = sm.IsContinuous;
                    _ = sm.SessionId;
                }
            }
        })).ToArray();
        Task.WaitAll(tasks);
        sm.Cancel();
        Assert.Equal(RecordingPhase.Idle, sm.Phase);
    }

    [Fact] // P0-3 剪贴板取消挂起恢复与退出清理健壮性
    public void TextInserter_CancelPendingClipboardRestore_IdempotentAndCleanDispose()
    {
        using var ins = new VoiceInput.Platform.TextInserter();
        Assert.False(ins.HasPendingClipboardRestore);
        ins.CancelPendingClipboardRestore();
        ins.CancelPendingClipboardRestore();
        Assert.False(ins.HasPendingClipboardRestore);
    }

    [Fact] // P1-5 策略配置键名校验：精准发现 locked 与 values 中的拼写错误且对合法策略 0 误报
    public void PolicyConfig_ValidatePolicy_DetectsUnknownKeysAndAcceptsValidPolicy()
    {
        Assert.Contains("hotkey", ConfigService.KnownConfigKeys);
        Assert.Contains("noiseSuppressionMode", ConfigService.KnownConfigKeys);
        Assert.Contains("gpuAcceleration", ConfigService.KnownConfigKeys);

        var valid = new PolicyConfig
        {
            Locked = new List<string> { "historyEnabled", "localLearningEnabled" },
            Values = new System.Text.Json.Nodes.JsonObject
            {
                ["historyEnabled"] = false,
                ["noiseSuppressionMode"] = "strong",
            },
        };
        Assert.Empty(ConfigService.ValidatePolicy(valid));

        var typo = new PolicyConfig
        {
            Locked = new List<string> { "historyEnabld" },
            Values = new System.Text.Json.Nodes.JsonObject
            {
                ["gpuAcceleraton"] = "off",
            },
        };
        var warns = ConfigService.ValidatePolicy(typo);
        Assert.Equal(2, warns.Count);
        Assert.Contains("historyEnabld", warns[0]);
        Assert.Contains("gpuAcceleraton", warns[1]);
    }

    private sealed class DummyNativeHandle : NativeSafeHandle
    {
        public int ReleaseCalls;
        public DummyNativeHandle(IntPtr h) : base(h) { }
        protected override bool ReleaseHandle()
        {
            Interlocked.Increment(ref ReleaseCalls);
            return true;
        }
    }

    [Fact] // P2-8 原生安全句柄：有效句柄恰好释放一次、幂等防双重释放、释放后访问 RawHandle 抛 ObjectDisposedException、零句柄不误释放
    public void NativeSafeHandle_DeterministicSingleRelease_DoubleDisposeSafe_AndInvalidGuard()
    {
        var valid = new DummyNativeHandle(new IntPtr(0x1234));
        Assert.False(valid.IsInvalid);
        Assert.Equal(new IntPtr(0x1234), valid.RawHandle);
        valid.Dispose();
        valid.Dispose();
        Assert.Equal(1, valid.ReleaseCalls);
        Assert.True(valid.IsClosed);
        Assert.Throws<ObjectDisposedException>(() => _ = valid.RawHandle);

        var zero = new DummyNativeHandle(IntPtr.Zero);
        Assert.True(zero.IsInvalid);
        Assert.Throws<InvalidOperationException>(() => _ = zero.RawHandle);
        zero.Dispose();
        Assert.Equal(0, zero.ReleaseCalls);
    }

    [Fact] // Round 3 配置单遍宽容反序列化与单点旧字段迁移诊断
    public void ConfigService_FromJsonLenientDetailed_DiagnosticsAndSinglePointMigration()
    {
        var raw = new System.Text.Json.Nodes.JsonObject
        {
            ["hotkey"] = "InvalidKey999",
            ["cleanupLevel"] = "turbo",
            ["numThreads"] = "not-a-number",
            ["removeTrailingPeriod"] = true,
            ["fuzzyThreshold"] = 0.9,
        };
        var res = ConfigService.FromJsonLenientDetailed(raw);
        Assert.Equal("F1", res.Config.Hotkey);
        Assert.Equal("standard", res.Config.CleanupLevel);
        Assert.Equal(0, res.Config.NumThreads);
        Assert.Equal("no_trailing", res.Config.PunctuationMode);
        Assert.True(res.Config.RemoveTrailingPeriod);
        Assert.Equal(0.9, res.Config.FuzzyThreshold);
        Assert.Contains("hotkey", res.CorrectedFields);
        Assert.Contains("cleanupLevel", res.CorrectedFields);
        Assert.Contains("numThreads", res.CorrectedFields);

        // 策略仅设置 removeTrailingPeriod=false 不得破坏用户已选的 space_instead
        var userSpace = new AppConfig { PunctuationMode = "space_instead" };
        var policyFalse = new PolicyConfig
        {
            Values = new System.Text.Json.Nodes.JsonObject { ["removeTrailingPeriod"] = false },
        };
        var merged = ConfigService.Merge(userSpace, policyFalse);
        Assert.Equal("space_instead", merged.PunctuationMode);
        Assert.False(merged.RemoveTrailingPeriod);
    }
}







