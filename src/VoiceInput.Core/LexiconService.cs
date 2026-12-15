using System.Text;
using VoiceInput.Text;

namespace VoiceInput.Core;

/// <summary>
/// 词库管理：
/// <list type="bullet">
/// <item>FR-20 企业词库（只读，本地缓存）+ 个人词库 + 替换规则，合并时企业优先；</item>
/// <item>FR-25 文件变化后 5 秒内自动重新加载（FileSystemWatcher + 2 秒轮询兜底，网络盘上 watcher 不可靠）；</item>
/// <item>FR-39 企业词库同步：启动时和每 N 分钟检查共享路径的修改时间，有变化就复制到本地缓存；路径不可达时继续用缓存，不弹窗。</item>
/// </list>
/// 只读本地或 UNC 路径上的文件，没有任何网络请求代码（硬约束 1）。
/// </summary>
public sealed class LexiconService : IDisposable
{
    private readonly AppPaths _paths;
    private readonly Func<PolicyConfig> _policy;
    private readonly Func<bool> _builtinEnabled;
    private readonly Func<IReadOnlyList<string>> _learnedHotwords;
    private readonly object _gate = new();
    private readonly List<FileSystemWatcher> _watchers = new();
    private Timer? _pollTimer;
    private Timer? _syncTimer;
    private Dictionary<string, (DateTime, long)> _stamps = new();
    private DateTime _lastSyncCheck = DateTime.MinValue;

    public Lexicon Current { get; private set; } = Lexicon.Empty;
    public IReadOnlyList<string> EnterpriseHotwords { get; private set; } = Array.Empty<string>();
    public IReadOnlyList<ReplaceRule> EnterpriseRules { get; private set; } = Array.Empty<ReplaceRule>();
    public IReadOnlyList<string> BuiltinHotwords { get; private set; } = Array.Empty<string>();
    public IReadOnlyList<ReplaceRule> BuiltinRules { get; private set; } = Array.Empty<ReplaceRule>();
    public DateTime? LastEnterpriseSync { get; private set; }
    public string? EnterpriseSyncStatus { get; private set; }

    /// <summary>词库内容变化（已重新加载）。</summary>
    public event Action<Lexicon>? Changed;

    /// <summary>轮询间隔（毫秒），测试可调小。</summary>
    public int PollIntervalMs { get; init; } = 2000;

    public LexiconService(AppPaths paths, Func<PolicyConfig> policy,
                          Func<bool>? builtinEnabled = null,
                          Func<IReadOnlyList<string>>? learnedHotwords = null)
    {
        _paths = paths;
        _policy = policy;
        _builtinEnabled = builtinEnabled ?? (() => true);
        _learnedHotwords = learnedHotwords ?? (() => Array.Empty<string>());
    }

    public void Start()
    {
        _paths.EnsureUserDirs();
        EnsurePersonalFilesExist();
        SyncEnterprise(force: true);
        Reload();
        foreach (var dir in new[] { _paths.RoamingDir, _paths.EnterpriseCacheDir })
        {
            try
            {
                var w = new FileSystemWatcher(dir) { NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size, IncludeSubdirectories = false };
                w.Changed += (_, _) => CheckAndReload();
                w.Created += (_, _) => CheckAndReload();
                w.Renamed += (_, _) => CheckAndReload();
                w.Deleted += (_, _) => CheckAndReload();
                w.EnableRaisingEvents = true;
                _watchers.Add(w);
            }
            catch (Exception e) { Log.Warn($"无法监视目录变化，改用轮询: {e.GetType().Name}"); }
        }
        _pollTimer = new Timer(_ => CheckAndReload(), null, PollIntervalMs, PollIntervalMs);
        int minutes = Math.Max(1, _policy().LexiconSyncMinutes);
        _syncTimer = new Timer(_ => { if (SyncEnterprise(force: false)) CheckAndReload(); }, null,
            TimeSpan.FromMinutes(minutes), TimeSpan.FromMinutes(minutes));
    }

    private void EnsurePersonalFilesExist()
    {
        try
        {
            if (!File.Exists(_paths.PersonalHotwordsFile))
                File.WriteAllText(_paths.PersonalHotwordsFile, "# 个人热词：一行一个，# 开头为注释，空行忽略\n", new UTF8Encoding(false));
            if (!File.Exists(_paths.PersonalRulesFile))
                File.WriteAllText(_paths.PersonalRulesFile, "# 替换规则：原词 = 目标词\n# 例如：毫安时 = mAh\n", new UTF8Encoding(false));
        }
        catch (Exception e) { Log.Warn($"创建个人词库失败: {e.GetType().Name}"); }
    }

    private IEnumerable<string> WatchedFiles => new[]
    {
        _paths.PersonalHotwordsFile, _paths.PersonalRulesFile, _paths.EnterpriseHotwordsCache, _paths.EnterpriseRulesCache,
        _paths.BuiltinHotwordsFile, _paths.BuiltinRulesFile,
    };

    private Dictionary<string, (DateTime, long)> Stamp()
    {
        var d = new Dictionary<string, (DateTime, long)>();
        foreach (var f in WatchedFiles)
        {
            try
            {
                var fi = new FileInfo(f);
                d[f] = fi.Exists ? (fi.LastWriteTimeUtc, fi.Length) : (DateTime.MinValue, -1);
            }
            catch { d[f] = (DateTime.MinValue, -1); }
        }
        return d;
    }

    private void CheckAndReload()
    {
        lock (_gate)
        {
            var now = Stamp();
            bool changed = now.Count != _stamps.Count || now.Any(kv => !_stamps.TryGetValue(kv.Key, out var v) || v != kv.Value);
            if (!changed) return;
        }
        // 文件可能还在写入，稍等再读
        Thread.Sleep(150);
        Reload();
    }

    public void Reload()
    {
        Lexicon lex;
        lock (_gate)
        {
            _stamps = Stamp();
            var eh = ReadOrEmpty(_paths.EnterpriseHotwordsCache);
            var er = ReadOrEmpty(_paths.EnterpriseRulesCache);
            var ph = ReadOrEmpty(_paths.PersonalHotwordsFile);
            var pr = ReadOrEmpty(_paths.PersonalRulesFile);
            var bh = ReadOrEmpty(_paths.BuiltinHotwordsFile);
            var br = ReadOrEmpty(_paths.BuiltinRulesFile);
            EnterpriseHotwords = Lexicon.ParseHotwords(eh);
            EnterpriseRules = Lexicon.ParseRules(er);
            BuiltinHotwords = Lexicon.ParseHotwords(bh);
            BuiltinRules = Lexicon.ParseRules(br);
            bool useBuiltin = _builtinEnabled();
            var learned = _learnedHotwords();
            // 优先级：企业词库 > 个人词库 > 本地学到的安全长词（≥3字） > 随包内置默认词库
            var userAndExtraHw = Lexicon.ParseHotwords(ph)
                .Concat(learned.Where(w => w.Length >= 3))
                .Concat(useBuiltin ? BuiltinHotwords : Array.Empty<string>());
            var userAndExtraRules = (useBuiltin ? BuiltinRules : Array.Empty<ReplaceRule>())
                .Concat(Lexicon.ParseRules(pr));
            lex = Lexicon.Merge(EnterpriseHotwords, EnterpriseRules, userAndExtraHw, userAndExtraRules);
            Current = lex;
        }
        Log.Info($"词库已加载：热词 {lex.Hotwords.Count} 个，规则 {lex.Rules.Count} 条（企业热词 {EnterpriseHotwords.Count} 个，内置默认热词 {BuiltinHotwords.Count} 个）");
        Changed?.Invoke(lex);
    }

    private static string ReadOrEmpty(string path)
    {
        for (int i = 0; i < 3; i++)
        {
            try { return File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8) : ""; }
            catch (IOException) { Thread.Sleep(100); }
            catch (UnauthorizedAccessException) { return ""; }
        }
        return "";
    }

    /// <summary>FR-39 同步企业词库到本地缓存。返回是否有更新。</summary>
    public bool SyncEnterprise(bool force = false)
    {
        var p = _policy();
        bool updated = false;
        updated |= SyncOne(p.EnterpriseLexiconPath, _paths.EnterpriseHotwordsCache, force);
        updated |= SyncOne(p.EnterpriseRulesPath, _paths.EnterpriseRulesCache, force);
        _lastSyncCheck = DateTime.Now;
        return updated;
    }

    private bool SyncOne(string? source, string cache, bool force)
    {
        if (string.IsNullOrWhiteSpace(source)) return false;
        try
        {
            var src = Environment.ExpandEnvironmentVariables(source);
            var fi = new FileInfo(src);
            if (!fi.Exists)
            {
                EnterpriseSyncStatus = "企业词库路径不可达，使用本地缓存";
                Log.Warn("企业词库路径不可达，继续使用缓存");
                return false;
            }
            var ci = new FileInfo(cache);
            if (ci.Exists && ci.Length == fi.Length && ci.LastWriteTimeUtc == fi.LastWriteTimeUtc) return false;
            Directory.CreateDirectory(Path.GetDirectoryName(cache)!);
            var tmp = cache + ".tmp";
            File.Copy(src, tmp, overwrite: true);
            File.SetLastWriteTimeUtc(tmp, fi.LastWriteTimeUtc);
            File.Move(tmp, cache, overwrite: true);
            File.SetLastWriteTimeUtc(cache, fi.LastWriteTimeUtc);
            LastEnterpriseSync = DateTime.Now;
            EnterpriseSyncStatus = "已同步";
            Log.Info("企业词库已更新到本地缓存");
            return true;
        }
        catch (Exception e)
        {
            EnterpriseSyncStatus = "企业词库同步失败，使用本地缓存";
            Log.Warn($"企业词库同步失败，继续使用缓存: {e.GetType().Name}");
            return false;
        }
    }

    /// <summary>FR-24 把词加入个人热词并立即生效。</summary>
    public void AddPersonalHotword(string word)
    {
        word = word.Trim();
        if (word.Length == 0) return;
        lock (_gate)
        {
            var existing = Lexicon.ParseHotwords(ReadOrEmpty(_paths.PersonalHotwordsFile));
            if (existing.Contains(word)) return;
            var content = ReadOrEmpty(_paths.PersonalHotwordsFile);
            if (content.Length > 0 && !content.EndsWith('\n')) content += "\n";
            File.WriteAllText(_paths.PersonalHotwordsFile, content + word + "\n", new UTF8Encoding(false));
        }
        Reload();
    }

    public string ReadPersonalHotwords() => ReadOrEmpty(_paths.PersonalHotwordsFile);
    public string ReadPersonalRules() => ReadOrEmpty(_paths.PersonalRulesFile);

    public void SavePersonal(string hotwords, string rules)
    {
        File.WriteAllText(_paths.PersonalHotwordsFile, hotwords, new UTF8Encoding(false));
        File.WriteAllText(_paths.PersonalRulesFile, rules, new UTF8Encoding(false));
        Reload();
    }

    public void Dispose()
    {
        foreach (var w in _watchers) w.Dispose();
        _watchers.Clear();
        _pollTimer?.Dispose();
        _syncTimer?.Dispose();
    }
}
