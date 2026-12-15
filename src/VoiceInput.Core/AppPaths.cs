namespace VoiceInput.Core;

/// <summary>
/// 文件存放位置（PRD 附录 B.1）。设置环境变量 OVI_DATA_ROOT 时，所有目录都放到该目录下（用于测试和免安装版便携模式）。
/// </summary>
public sealed class AppPaths
{
    public const string AppName = "typeoffline";
    /// <summary>1.0.1 及以前的目录名。首次以新名称运行时，把旧目录里的设置、词库、历史复制过来。</summary>
    public const string LegacyAppName = "OfflineVoiceInput";

    public string RoamingDir { get; }   // %AppData%\typeoffline
    public string LocalDir { get; }     // %LocalAppData%\typeoffline
    public string MachineDir { get; }   // %ProgramData%\typeoffline
    public string AppDir { get; }       // 程序所在目录

    public string ConfigFile => Path.Combine(RoamingDir, "config.json");
    public string PersonalHotwordsFile => Path.Combine(RoamingDir, "hotwords.txt");
    public string PersonalRulesFile => Path.Combine(RoamingDir, "rules.txt");
    /// <summary>随安装包内置的默认行业热词与替换规则（只读，位于程序目录 lexicon\ 下，优先级低于企业与个人词库）。</summary>
    public string BuiltinHotwordsFile => Path.Combine(AppDir, "lexicon", "default_hotwords.txt");
    public string BuiltinRulesFile => Path.Combine(AppDir, "lexicon", "default_rules.txt");
    /// <summary>策略文件。新目录没有而旧目录（OfflineVoiceInput）有时用旧的：ProgramData 需要管理员权限，程序自己没法搬。</summary>
    public string PolicyFile
    {
        get
        {
            var p = Path.Combine(MachineDir, "policy.json");
            if (File.Exists(p)) return p;
            var legacy = Path.Combine(Legacy(MachineDir), "policy.json");
            return File.Exists(legacy) ? legacy : p;
        }
    }
    public string EnterpriseCacheDir => Path.Combine(LocalDir, "cache");
    public string EnterpriseHotwordsCache => Path.Combine(EnterpriseCacheDir, "enterprise-hotwords.txt");
    public string EnterpriseRulesCache => Path.Combine(EnterpriseCacheDir, "enterprise-rules.txt");
    public string HistoryFile => Path.Combine(LocalDir, "history.json");
    /// <summary>R-04 本地个人专词记忆文件（只存低频专词词频，不存整句与音频）。</summary>
    public string LearnedLexiconFile => Path.Combine(LocalDir, "learned_lexicon.json");
    /// <summary>v2.2.0 本地主说话人声纹特征文件（仅存 192 维不可逆浮点向量与音量基线，不存原始录音；关闭即物理删除）。</summary>
    public string SpeakerProfileFile => Path.Combine(LocalDir, "speaker_profile.json");
    public string LogDir => Path.Combine(LocalDir, "logs");

    /// <summary>模型目录：优先程序目录下的 models\，其次环境变量 OVI_MODELS_DIR。</summary>
    public string ModelsDir { get; }

    /// <summary>内置静态资源目录（发布版为 &lt;root&gt;\assets，兼容开发版 Assets\）。</summary>
    public string AssetsDir { get; }

    /// <summary>内置 10 秒离线性能自检音频路径。</summary>
    public string SelfTestWavPath => Path.Combine(AssetsDir, "selftest_10s.wav");

    /// <summary>AI 推理原生动态库目录（发布版为 &lt;root&gt;\native，开发/测试版回落为运行目录）。</summary>
    public string NativeDir => NativeLibraryLoader.ResolveNativeDir(AppDir);

    /// <summary>
    /// v2.4.1 解析程序安装根目录：当托管程序集位于整洁布局的 &lt;root&gt;\bin\ 下时自动还原到 &lt;root&gt;；
    /// 否则保持原目录（完全兼容开发构建与旧版扁平目录）。
    /// </summary>
    public static string ResolveDefaultAppDir(string? baseDir = null)
    {
        var raw = (baseDir ?? AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.IsNullOrEmpty(raw)) return AppContext.BaseDirectory;
        var leaf = Path.GetFileName(raw);
        if (string.Equals(leaf, "bin", StringComparison.OrdinalIgnoreCase))
        {
            var parent = Path.GetDirectoryName(raw);
            if (!string.IsNullOrEmpty(parent) &&
                (File.Exists(Path.Combine(parent, "typeoffline.exe")) ||
                 File.Exists(Path.Combine(parent, "portable.txt")) ||
                 Directory.Exists(Path.Combine(parent, "native")) ||
                 Directory.Exists(Path.Combine(parent, "models")) ||
                 Directory.Exists(Path.Combine(parent, "lexicon"))))
            {
                return parent;
            }
        }
        return raw;
    }

    private static string ResolveAssetsDir(string appDir)
    {
        foreach (var cand in new[]
        {
            Path.Combine(appDir, "assets"),
            Path.Combine(appDir, "Assets"),
            Path.Combine(AppContext.BaseDirectory, "assets"),
            Path.Combine(AppContext.BaseDirectory, "Assets"),
        })
        {
            if (Directory.Exists(cand)) return cand;
        }
        return Path.Combine(appDir, "assets");
    }

    public AppPaths(string? dataRoot = null, string? appDir = null, string? modelsDir = null)
    {
        AppDir = string.IsNullOrWhiteSpace(appDir) ? ResolveDefaultAppDir() : appDir;
        AssetsDir = ResolveAssetsDir(AppDir);
        dataRoot ??= Environment.GetEnvironmentVariable("OVI_DATA_ROOT");
        // 免安装版：程序目录下有 portable.txt 时，数据放在程序目录的 data\ 下
        if (string.IsNullOrEmpty(dataRoot) && File.Exists(Path.Combine(AppDir, "portable.txt")))
            dataRoot = Path.Combine(AppDir, "data");
        if (!string.IsNullOrEmpty(dataRoot))
        {
            RoamingDir = Path.Combine(dataRoot, "Roaming", AppName);
            LocalDir = Path.Combine(dataRoot, "Local", AppName);
            MachineDir = Path.Combine(dataRoot, "ProgramData", AppName);
        }
        else
        {
            RoamingDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), AppName);
            LocalDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppName);
            MachineDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), AppName);
        }
        ModelsDir = modelsDir
                    ?? Environment.GetEnvironmentVariable("OVI_MODELS_DIR")
                    ?? Path.Combine(AppDir, "models");
    }

    public void EnsureUserDirs()
    {
        MigrateLegacy(RoamingDir);
        MigrateLegacy(LocalDir);
        Directory.CreateDirectory(RoamingDir);
        Directory.CreateDirectory(LocalDir);
        Directory.CreateDirectory(LogDir);
        Directory.CreateDirectory(EnterpriseCacheDir);
    }

    private static string Legacy(string dir) => Path.Combine(Path.GetDirectoryName(dir)!, LegacyAppName);

    /// <summary>
    /// 新目录还不存在、旧目录存在时，把旧目录内容复制过来（日志除外）。只复制不删除，出错不影响启动。
    /// </summary>
    public static bool MigrateLegacy(string newDir)
    {
        try
        {
            var old = Legacy(newDir);
            if (Directory.Exists(newDir) || !Directory.Exists(old)) return false;
            var tmp = newDir + ".migrating";
            if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
            foreach (var f in Directory.EnumerateFiles(old, "*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(old, f);
                if (rel.StartsWith("logs" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
                var dst = Path.Combine(tmp, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                File.Copy(f, dst);
            }
            Directory.CreateDirectory(tmp);
            Directory.Move(tmp, newDir);   // 复制完整后一次性改名，避免中途失败留下半个目录
            return true;
        }
        catch { return false; }
    }
}
