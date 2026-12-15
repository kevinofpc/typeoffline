using System.Text;
using VoiceInput.Text;

namespace VoiceInput.Core;

/// <summary>前台应用场景分类器（仅基于进程名，纯内存零隐私外泄）。</summary>
public static class AppSceneClassifier
{
    private static readonly HashSet<string> ChatApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "wechat.exe", "weixin.exe", "wxwork.exe", "dingtalk.exe", "feishu.exe", "lark.exe",
        "qq.exe", "tim.exe", "teams.exe", "ms-teams.exe", "slack.exe", "telegram.exe", "discord.exe",
    };

    private static readonly HashSet<string> DocumentApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "wps.exe", "winword.exe", "wpp.exe", "powerpnt.exe", "notion.exe", "obsidian.exe",
        "typora.exe", "notepad.exe", "notepad++.exe", "wordpad.exe", "onenote.exe", "acrobat.exe",
    };

    private static readonly HashSet<string> MailApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "outlook.exe", "olk.exe", "foxmail.exe", "thunderbird.exe", "mailmaster.exe",
    };

    private static readonly HashSet<string> SpreadsheetApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "et.exe", "excel.exe",
    };

    private static readonly HashSet<string> CodeApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "code.exe", "devenv.exe", "rider64.exe", "idea64.exe", "pycharm64.exe",
        "windowsterminal.exe", "powershell.exe", "pwsh.exe", "cmd.exe", "wt.exe",
    };

    public static InputScene Classify(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName)) return InputScene.General;
        var norm = processName.Trim();
        if (!norm.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) norm += ".exe";
        if (ChatApps.Contains(norm)) return InputScene.Chat;
        if (DocumentApps.Contains(norm)) return InputScene.Document;
        if (MailApps.Contains(norm)) return InputScene.Mail;
        if (SpreadsheetApps.Contains(norm)) return InputScene.Spreadsheet;
        if (CodeApps.Contains(norm)) return InputScene.Code;
        return InputScene.General;
    }
}

/// <summary>
/// v2.0.0 纯内存跨句滑动会话记忆（严守 HC-4 绝不落盘、退出即清零）：
/// 按目标进程名隔离，保留最近 5 分钟内最多 5 句（≤150 字）已上屏文本；
/// 即使微信/网页/远程桌面无法通过 UIA 读取光标前文，连续口述依然拥有完整语境消歧能力，且切换软件绝不串文泄密。
/// </summary>
public sealed class SessionContextMemory
{
    public const int MaxEntries = 5;
    public const int MaxChars = 150;
    public const int MaxSessionEntities = 24;
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromMinutes(5);

    private sealed record Entry(string Text, DateTime UtcTime);

    private readonly object _gate = new();
    private readonly List<Entry> _entries = new();
    private readonly List<string> _entities = new();
    private readonly TimeSpan _ttl;
    private string _activeProcess = "";

    public SessionContextMemory(TimeSpan? ttl = null)
    {
        _ttl = ttl ?? DefaultTtl;
    }

    public int Count { get { lock (_gate) return _entries.Count; } }

    /// <summary>记录刚上屏的一句文本并同步提取纯内存会话实体池；若目标软件已切换，自动清空旧软件的记忆，防止跨应用串文。</summary>
    public void Record(string? processName, string? finalText, DateTime? utcNow = null)
    {
        var text = (finalText ?? "").Trim();
        if (text.Length == 0) return;
        var proc = NormalizeProc(processName);
        var now = utcNow ?? DateTime.UtcNow;
        var extracted = TermExtractor.Extract(text);

        lock (_gate)
        {
            PruneUnlocked(now);
            if (!string.Equals(_activeProcess, proc, StringComparison.OrdinalIgnoreCase))
            {
                _entries.Clear();
                _entities.Clear();
                _activeProcess = proc;
            }
            _entries.Add(new Entry(text, now));
            while (_entries.Count > MaxEntries) _entries.RemoveAt(0);
            TrimTotalCharsUnlocked();

            // v2.3.0 会话实体池（纯内存、随进程切换/过期/退出立即清零，保证第 10 句沿用第 1 句已定型的专词写法）
            foreach (var term in extracted)
            {
                int existing = _entities.FindIndex(x => string.Equals(x, term, StringComparison.Ordinal));
                if (existing >= 0) _entities.RemoveAt(existing);
                _entities.Insert(0, term); // 最近出现的专词优先级最高
            }
            if (_entities.Count > MaxSessionEntities)
                _entities.RemoveRange(MaxSessionEntities, _entities.Count - MaxSessionEntities);
        }
    }

    /// <summary>获取指定进程在有效期内的纯内存会话实体池（供动态音韵候选索引置顶召回）。</summary>
    public IReadOnlyList<string> GetSessionEntities(string? processName, DateTime? utcNow = null)
    {
        var proc = NormalizeProc(processName);
        var now = utcNow ?? DateTime.UtcNow;
        lock (_gate)
        {
            PruneUnlocked(now);
            if (_entities.Count == 0 || !string.Equals(_activeProcess, proc, StringComparison.OrdinalIgnoreCase))
                return Array.Empty<string>();
            return _entities.ToArray();
        }
    }

    /// <summary>获取指定进程在有效期内的纯内存会话上文（跨进程不共享）。</summary>
    public string GetSessionContext(string? processName, DateTime? utcNow = null)
    {
        var proc = NormalizeProc(processName);
        var now = utcNow ?? DateTime.UtcNow;
        lock (_gate)
        {
            PruneUnlocked(now);
            if (_entries.Count == 0 || !string.Equals(_activeProcess, proc, StringComparison.OrdinalIgnoreCase))
                return "";
            return string.Concat(_entries.Select(e => e.Text));
        }
    }

    /// <summary>
    /// 合并 UIA 光标前文与纯内存会话记忆：
    /// 1) 光标前文为空（如微信/Electron/远程桌面）时无缝回退会话记忆；
    /// 2) 两者均存在时自动去重拼接（避免最后一句重复注入），并按语义预算从句边界截断。
    /// </summary>
    public string ComposeContext(string? uiaCursorContext, string? processName, int maxChars = LlamaTextPolisher.MaxPolisherContextChars, DateTime? utcNow = null)
    {
        var uia = (uiaCursorContext ?? "").Trim();
        var mem = GetSessionContext(processName, utcNow);
        if (uia.Length == 0) return TrimContext(mem, maxChars);
        if (mem.Length == 0) return TrimContext(uia, maxChars);

        // 若 UIA 光标前文已完整包含最近会话尾部（如 Word/记事本里刚刚打上去的字），直接以光标前文为准，不重复拼接
        var tail = mem.Length > 12 ? mem[^12..] : mem;
        if (uia.Contains(tail, StringComparison.Ordinal))
            return TrimContext(uia, maxChars);

        // 若 UIA 极短（例如用户刚换行，光标前仅剩几个字），把会话记忆接在前面补充完整语境
        return TrimContext(mem + " " + uia, maxChars);
    }

    /// <summary>立即清空内存会话记忆与实体池（暂停、关闭上下文读取或程序退出时调用）。</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
            _entities.Clear();
            _activeProcess = "";
        }
    }

    /// <summary>按指定字数上限从完整句子/分句边界截取语境（保留尾部最新内容）。</summary>
    public static string TrimContext(string? context, int maxChars = LlamaTextPolisher.MaxPolisherContextChars)
    {
        if (string.IsNullOrWhiteSpace(context) || maxChars <= 0) return "";
        var t = System.Text.RegularExpressions.Regex.Replace(context, @"\s+", " ").Trim().Replace(",", "，");
        if (t.Length <= maxChars) return t;
        t = t[^maxChars..];
        int cut = t.IndexOfAny("。！？；，、.!?;".ToCharArray());
        if (cut >= 0 && cut < maxChars / 2 && cut + 1 < t.Length) t = t[(cut + 1)..];
        return t.Trim();
    }

    private void PruneUnlocked(DateTime now)
    {
        if (_entries.Count == 0) return;
        var cutoff = now - _ttl;
        _entries.RemoveAll(e => e.UtcTime < cutoff);
        if (_entries.Count == 0)
        {
            _entities.Clear();
            _activeProcess = "";
        }
    }

    private void TrimTotalCharsUnlocked()
    {
        int total = _entries.Sum(e => e.Text.Length);
        while (_entries.Count > 1 && total > MaxChars)
        {
            total -= _entries[0].Text.Length;
            _entries.RemoveAt(0);
        }
        if (_entries.Count == 1 && _entries[0].Text.Length > MaxChars)
            _entries[0] = _entries[0] with { Text = _entries[0].Text[^MaxChars..] };
    }

    private static string NormalizeProc(string? proc)
    {
        if (string.IsNullOrWhiteSpace(proc)) return "__unknown__";
        var s = proc.Trim().ToLowerInvariant();
        return s.EndsWith(".exe", StringComparison.Ordinal) ? s : s + ".exe";
    }
}
