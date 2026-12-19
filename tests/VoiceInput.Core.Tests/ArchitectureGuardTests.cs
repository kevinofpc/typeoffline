using System.Diagnostics;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.RegularExpressions;
using VoiceInput.Core;
using Xunit;

namespace VoiceInput.Core.Tests;

/// <summary>
/// 确定性花园 · 架构与工程守卫测试（零模型依赖、毫秒级运行、直接进入 CI 门禁）。
/// 把高频坏模式与分层/隐私/脱敏红线下沉为机器可执行断言。
/// </summary>
public sealed class ArchitectureGuardTests
{
    private static readonly Regex UncommentedEmptyCatchRegex =
        new(@"\bcatch(?:\s*\([^)]*\))?\s*\{\s*\}", RegexOptions.Compiled | RegexOptions.Multiline);

    private static readonly Regex DirectClipboardWriteRegex =
        new(@"\bClipboard\.Set(?:Text|DataObject|Data)\s*\(", RegexOptions.Compiled);

    private static readonly Regex WebsiteExternalLinkRegex =
        new(@"(?:src|href)\s*=\s*[""']https?://|url\(\s*[""']?https?://|@import\s+[""']https?://",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // 动态拼接模式串，避免本测试文件自身字面量触发脱敏扫描
    private static readonly Regex PersonalPathRegex = new(
        @"(?i)[a-z]:[/\\](?:us" + @"ers|work" + @"space)[/\\]",
        RegexOptions.Compiled);

    private static readonly Regex SecretTokenRegex = new(
        @"-----BEGIN (?:RSA |EC |OPENSSH )?PRI" + @"VATE KEY-----" +
        @"|\bgh" + @"p_[A-Za-z0-9]{20,}\b" +
        @"|\bgithub_" + @"pat_[A-Za-z0-9_]{20,}\b",
        RegexOptions.Compiled);

    private static string FindRepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !File.Exists(Path.Combine(d.FullName, "typeoffline.sln")))
            d = d.Parent;
        Assert.NotNull(d);
        return d!.FullName;
    }

    private static IEnumerable<string> EnumerateSrcCSharpFiles(string repoRoot)
    {
        var srcDir = Path.Combine(repoRoot, "src");
        return Directory.EnumerateFiles(srcDir, "*.cs", SearchOption.AllDirectories)
            .Where(p =>
            {
                var rel = Path.GetRelativePath(repoRoot, p);
                var parts = rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                return !parts.Any(x => x.Equals("bin", StringComparison.OrdinalIgnoreCase)
                                    || x.Equals("obj", StringComparison.OrdinalIgnoreCase));
            })
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase);
    }

    internal static List<string> FindLayerViolations(string assemblyPath, string[] forbiddenAssemblyRefs)
    {
        var violations = new List<string>();
        using var stream = File.OpenRead(assemblyPath);
        using var pe = new PEReader(stream);
        if (!pe.HasMetadata) return violations;
        var md = pe.GetMetadataReader();
        var asmName = Path.GetFileName(assemblyPath);
        foreach (var h in md.AssemblyReferences)
        {
            var refName = md.GetString(md.GetAssemblyReference(h).Name);
            if (forbiddenAssemblyRefs.Any(f => refName.Equals(f, StringComparison.OrdinalIgnoreCase)))
                violations.Add($"{asmName} 禁止引用 {refName}");
        }
        return violations;
    }

    internal static List<string> ScanUncommentedEmptyCatches(string fileLabel, string content)
    {
        var hits = new List<string>();
        foreach (Match m in UncommentedEmptyCatchRegex.Matches(content))
        {
            int line = CountLineNumber(content, m.Index);
            hits.Add($"{fileLabel}:{line}: 发现无注释空 catch");
        }
        return hits;
    }

    internal static List<string> ScanDirectClipboardWrites(string fileLabel, string content)
    {
        var hits = new List<string>();
        foreach (Match m in DirectClipboardWriteRegex.Matches(content))
        {
            int line = CountLineNumber(content, m.Index);
            hits.Add($"{fileLabel}:{line}: 绕过 TextInserter.CopyTextAndCancelRestore 直接写剪贴板");
        }
        return hits;
    }

    internal static List<string> ScanWebsiteExternalLinks(string fileLabel, string content)
    {
        var hits = new List<string>();
        foreach (Match m in WebsiteExternalLinkRegex.Matches(content))
        {
            int line = CountLineNumber(content, m.Index);
            hits.Add($"{fileLabel}:{line}: 官网存在外部资源链接 ({m.Value})");
        }
        return hits;
    }

    internal static List<string> ScanSensitiveLeaks(string fileLabel, string content)
    {
        var hits = new List<string>();
        foreach (Match m in PersonalPathRegex.Matches(content))
        {
            int line = CountLineNumber(content, m.Index);
            hits.Add($"{fileLabel}:{line}: 存在个人绝对路径特征");
        }
        foreach (Match m in SecretTokenRegex.Matches(content))
        {
            int line = CountLineNumber(content, m.Index);
            hits.Add($"{fileLabel}:{line}: 存在疑似私钥或 Token 特征");
        }
        return hits;
    }

    private static int CountLineNumber(string text, int index)
    {
        int line = 1;
        for (int i = 0; i < index && i < text.Length; i++)
        {
            if (text[i] == '\n') line++;
        }
        return line;
    }

    [Fact] // 守卫 1：分层依赖方向（Text 纯函数层、Core 无 UI/Platform 依赖）
    public void Arch01_LayeringDependencies()
    {
        var textDll = Path.Combine(AppContext.BaseDirectory, "VoiceInput.Text.dll");
        var coreDll = Path.Combine(AppContext.BaseDirectory, "VoiceInput.Core.dll");
        Assert.True(File.Exists(textDll), $"未找到 {textDll}");
        Assert.True(File.Exists(coreDll), $"未找到 {coreDll}");

        var textForbidden = new[]
        {
            "VoiceInput.Core", "VoiceInput.Platform", "typeoffline",
            "PresentationFramework", "PresentationCore", "WindowsBase", "System.Windows.Forms",
        };
        var coreForbidden = new[]
        {
            "VoiceInput.Platform", "typeoffline",
            "PresentationFramework", "PresentationCore", "WindowsBase", "System.Windows.Forms",
        };

        var violations = new List<string>();
        violations.AddRange(FindLayerViolations(textDll, textForbidden));
        violations.AddRange(FindLayerViolations(coreDll, coreForbidden));
        Assert.True(violations.Count == 0, string.Join("\n", violations));
    }

    [Fact] // 守卫 2：推理主类严禁新增裸 IntPtr 模型/会话/上下文成员（统一使用 NativeSafeHandle）
    public void Arch02_NoRawIntPtrModelHandles()
    {
        var guardedTypes = new[] { typeof(DirectSenseVoiceRecognizer), typeof(LlamaTextPolisher) };
        var violations = new List<string>();
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        foreach (var t in guardedTypes)
        {
            foreach (var f in t.GetFields(flags))
            {
                if (f.FieldType == typeof(IntPtr) || f.FieldType == typeof(UIntPtr))
                    violations.Add($"{t.Name}.{f.Name} 使用裸 {f.FieldType.Name}，请改用 NativeSafeHandle");
            }
        }
        Assert.True(violations.Count == 0, string.Join("\n", violations));
    }

    [Fact] // 守卫 3：除 TextInserter 外禁止直接调用 Clipboard.SetText / SetDataObject
    public void Arch03_ClipboardWritesGoThroughTextInserter()
    {
        var repoRoot = FindRepoRoot();
        var violations = new List<string>();
        foreach (var file in EnumerateSrcCSharpFiles(repoRoot))
        {
            if (Path.GetFileName(file).Equals("TextInserter.cs", StringComparison.OrdinalIgnoreCase))
                continue;
            var rel = Path.GetRelativePath(repoRoot, file).Replace('\\', '/');
            violations.AddRange(ScanDirectClipboardWrites(rel, File.ReadAllText(file)));
        }
        Assert.True(violations.Count == 0, string.Join("\n", violations));
    }

    [Fact] // 守卫 4：src/ 自研代码中无注释裸 catch { } 必须归零
    public void Arch04_NoUncommentedEmptyCatchesInSrc()
    {
        var repoRoot = FindRepoRoot();
        var violations = new List<string>();
        foreach (var file in EnumerateSrcCSharpFiles(repoRoot))
        {
            var rel = Path.GetRelativePath(repoRoot, file).Replace('\\', '/');
            violations.AddRange(ScanUncommentedEmptyCatches(rel, File.ReadAllText(file)));
        }
        Assert.True(violations.Count == 0, string.Join("\n", violations));
    }

    [Fact] // 守卫 5：官网静态资源严禁外部 http(s):// CDN / 字体 / 脚本链接
    public void Arch05_WebsiteHasZeroExternalResourceLinks()
    {
        var repoRoot = FindRepoRoot();
        var webDir = Path.Combine(repoRoot, "website");
        Assert.True(Directory.Exists(webDir), "未找到 website/ 目录");

        var targets = new[] { "index.html", "styles.css" }
            .Select(f => Path.Combine(webDir, f))
            .Where(File.Exists)
            .ToList();
        Assert.True(targets.Count >= 2, "website/index.html 与 website/styles.css 必须存在");

        var violations = new List<string>();
        foreach (var file in targets)
        {
            var rel = Path.GetRelativePath(repoRoot, file).Replace('\\', '/');
            violations.AddRange(ScanWebsiteExternalLinks(rel, File.ReadAllText(file)));
        }
        Assert.True(violations.Count == 0, string.Join("\n", violations));
    }

    [Fact] // 守卫 6：仓库跟踪文件脱敏检查（零个人绝对路径、零私钥/Token）
    public void Arch06_NoPersonalPathsOrSecretsInTrackedFiles()
    {
        var repoRoot = FindRepoRoot();
        var files = GetTrackedTextFiles(repoRoot);
        Assert.True(files.Count >= 50, $"扫描到的文本文件过少: {files.Count}");

        var violations = new List<string>();
        foreach (var rel in files)
        {
            var full = Path.Combine(repoRoot, rel);
            if (!File.Exists(full)) continue;
            string content;
            try { content = File.ReadAllText(full); }
            catch (IOException) { continue; }
            violations.AddRange(ScanSensitiveLeaks(rel.Replace('\\', '/'), content));
        }
        Assert.True(violations.Count == 0, string.Join("\n", violations));
    }

    [Fact] // 守卫自证：正反例单元测试，证明每条扫描规则都能精准拦截违规并给出文件与行号
    public void Arch07_GuardScannersCatchInjectedViolations()
    {
        // 1. 空 catch 拦截正反例
        var badCatch = "void F() {\n  try { X(); } catch { }\n}";
        var goodCatch = "void F() {\n  try { X(); } catch (Exception ex) { Log.Debug(ex.GetType().Name); }\n}";
        var catchHits = ScanUncommentedEmptyCatches("Fake.cs", badCatch);
        Assert.Equal(1, catchHits.Count);
        Assert.Contains("Fake.cs:2:", catchHits[0]);
        Assert.Empty(ScanUncommentedEmptyCatches("Fake.cs", goodCatch));

        // 2. 剪贴板写入拦截正反例
        var badClip = "void Copy() {\n  System.Windows.Clipboard.SetText(\"abc\");\n}";
        var goodClip = "void Copy() {\n  TextInserter.CopyTextAndCancelRestore(\"abc\");\n}";
        var clipHits = ScanDirectClipboardWrites("Ui.cs", badClip);
        Assert.Equal(1, clipHits.Count);
        Assert.Contains("Ui.cs:2:", clipHits[0]);
        Assert.Empty(ScanDirectClipboardWrites("Ui.cs", goodClip));

        // 3. 官网外链拦截正反例
        var badHtml = "<head>\n  <link rel=\"stylesheet\" href=\"https://cdn.example.com/a.css\">\n</head>";
        var goodHtml = "<head>\n  <link rel=\"stylesheet\" href=\"styles.css\">\n</head>";
        var webHits = ScanWebsiteExternalLinks("website/index.html", badHtml);
        Assert.Equal(1, webHits.Count);
        Assert.Contains("website/index.html:2:", webHits[0]);
        Assert.Empty(ScanWebsiteExternalLinks("website/index.html", goodHtml));

        // 4. 个人路径与私钥拦截正反例
        var fakePath = "var p = @\"C:\\Us" + "ers\\alice\\secret.txt\";";
        var fakeKey = "-----BEGIN PRI" + "VATE KEY-----";
        var pathHits = ScanSensitiveLeaks("Doc.md", "line1\n" + fakePath);
        Assert.Equal(1, pathHits.Count);
        Assert.Contains("Doc.md:2:", pathHits[0]);
        var keyHits = ScanSensitiveLeaks("Key.txt", fakeKey);
        Assert.Equal(1, keyHits.Count);
        Assert.Contains("Key.txt:1:", keyHits[0]);
        Assert.Empty(ScanSensitiveLeaks("Clean.md", "relative/path/only.md"));

        // 5. 分层扫描能识别实际存在的引用（VoiceInput.Core 确实引用 VoiceInput.Text）
        var coreDll = Path.Combine(AppContext.BaseDirectory, "VoiceInput.Core.dll");
        var probe = FindLayerViolations(coreDll, new[] { "VoiceInput.Text" });
        Assert.Equal(1, probe.Count);
    }

    private static List<string> GetTrackedTextFiles(string repoRoot)
    {
        var binaryExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".png", ".jpg", ".jpeg", ".gif", ".ico", ".bmp", ".webp",
            ".wav", ".mp3", ".ogg", ".bin", ".dll", ".exe", ".pdb",
            ".zip", ".7z", ".msi", ".cab", ".pptx", ".pdf", ".ttf", ".woff", ".woff2",
        };

        try
        {
            var psi = new ProcessStartInfo("git", "ls-files")
            {
                WorkingDirectory = repoRoot,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var p = Process.Start(psi);
            if (p != null)
            {
                var stdout = p.StandardOutput.ReadToEnd();
                if (p.WaitForExit(5000) && p.ExitCode == 0)
                {
                    return stdout
                        .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                        .Where(f => !binaryExts.Contains(Path.GetExtension(f)))
                        .ToList();
                }
            }
        }
        catch (Exception ex)
        {
            Log.Debug($"ArchitectureGuardTests git ls-files fallback: {ex.GetType().Name}");
        }

        var dirs = new[] { "src", "tests", "scripts", "installer", "training", "docs", "website", ".github" };
        var fallback = new List<string>();
        foreach (var d in dirs)
        {
            var fullDir = Path.Combine(repoRoot, d);
            if (!Directory.Exists(fullDir)) continue;
            foreach (var f in Directory.EnumerateFiles(fullDir, "*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(repoRoot, f);
                if (rel.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
                    || rel.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (binaryExts.Contains(Path.GetExtension(f))) continue;
                fallback.Add(rel);
            }
        }
        return fallback;
    }
}
