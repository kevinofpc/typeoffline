using System.Text.Json;
using VoiceInput.Text;

namespace VoiceInput.Core;

/// <summary>R-04 本机学到的一条个人专词记录（只存词与频次，不存整句与音频）。</summary>
public sealed class LearnedTerm
{
    public string Word { get; set; } = "";
    public int Count { get; set; }
    /// <summary>来源：auto（高频自动沉淀）或 correction（用户改错/手动添加）。</summary>
    public string Source { get; set; } = "auto";
    public DateTime LastUsedUtc { get; set; }
    /// <summary>是否已立即晋升为活跃记忆词（改错来源默认立即生效）。</summary>
    public bool Pinned { get; set; }
}

/// <summary>
/// R-04 纯本地个人专词记忆服务（100% 离线，数据仅存于本机 %LocalAppData%\typeoffline\learned_lexicon.json）：
/// <list type="bullet">
/// <item>仅保存低频专词词条与出现频次，绝不保存原始句子或录音；</item>
/// <item>自动沉淀的专词累计出现 ≥ 2 次晋升为活跃记忆词；用户改错产生的专词 1 次立即晋升；</item>
/// <item>3 字及以上活跃词同步参与热词纠偏，全部活跃词（含 2 字专词如“司库”）参与 R-05 音韵候选召回注入本地 1.5B 模型；</item>
/// <item>关闭开关或点击清空时立即物理删除本地学习文件（遵守 HC-4 隐私可控原则）。</item>
/// </list>
/// </summary>
public sealed class LearnedLexiconService
{
    public const int MaxEntries = 500;
    public const int AutoPromoteMinCount = 2;

    private readonly string _file;
    private readonly object _gate = new();
    private readonly Dictionary<string, LearnedTerm> _terms = new(StringComparer.Ordinal);
    private bool _enabled;

    public event Action? Changed;

    public LearnedLexiconService(string file) => _file = file;

    public bool Enabled => _enabled;

    public void SetEnabled(bool enabled)
    {
        bool changed;
        lock (_gate)
        {
            changed = _enabled != enabled;
            _enabled = enabled;
            if (enabled) LoadUnlocked();
            else
            {
                changed |= _terms.Count > 0 || File.Exists(_file);
                _terms.Clear();
                DeleteFile();
            }
        }
        if (changed) Changed?.Invoke();
    }

    /// <summary>返回所有已记录词条（按活跃度降序，用于设置页展示管理）。</summary>
    public IReadOnlyList<LearnedTerm> AllTerms
    {
        get
        {
            lock (_gate)
            {
                return _terms.Values
                    .OrderByDescending(t => t.Pinned)
                    .ThenByDescending(t => t.Count)
                    .ThenByDescending(t => t.LastUsedUtc)
                    .Select(t => new LearnedTerm
                    {
                        Word = t.Word, Count = t.Count, Source = t.Source,
                        LastUsedUtc = t.LastUsedUtc, Pinned = t.Pinned,
                    })
                    .ToList();
            }
        }
    }

    /// <summary>已晋升为活跃状态的全部本地记忆词（含 2 字词，用于 R-05 动态候选召回）。</summary>
    public IReadOnlyList<string> ActiveTerms
    {
        get
        {
            lock (_gate)
            {
                if (!_enabled) return Array.Empty<string>();
                return _terms.Values
                    .Where(t => t.Pinned || t.Count >= AutoPromoteMinCount)
                    .OrderByDescending(t => t.Pinned)
                    .ThenByDescending(t => t.Count)
                    .ThenByDescending(t => t.LastUsedUtc)
                    .Select(t => t.Word)
                    .ToList();
            }
        }
    }

    /// <summary>≥3 字的活跃记忆词（可安全进入无上下文拼音热词表，避免 2 字词误替换日常口语）。</summary>
    public IReadOnlyList<string> ActiveSafeHotwords =>
        ActiveTerms.Where(w => w.Length >= 3).ToList();

    /// <summary>在成功上屏后提取并累计专词词频（不存原句）。</summary>
    public void ObserveFinalText(string? finalText)
    {
        if (!_enabled || string.IsNullOrWhiteSpace(finalText)) return;
        var extracted = TermExtractor.Extract(finalText);
        if (extracted.Count == 0) return;

        bool activeChanged = false;
        lock (_gate)
        {
            if (!_enabled) return;
            var now = DateTime.UtcNow;
            foreach (var word in extracted)
            {
                if (_terms.TryGetValue(word, out var t))
                {
                    bool wasActive = t.Pinned || t.Count >= AutoPromoteMinCount;
                    t.Count++;
                    t.LastUsedUtc = now;
                    bool isActive = t.Pinned || t.Count >= AutoPromoteMinCount;
                    if (!wasActive && isActive) activeChanged = true;
                }
                else
                {
                    _terms[word] = new LearnedTerm
                    {
                        Word = word, Count = 1, Source = "auto", LastUsedUtc = now, Pinned = false,
                    };
                }
            }
            TrimIfNeededUnlocked();
            SaveUnlocked();
        }
        if (activeChanged) Changed?.Invoke();
    }

    /// <summary>用户改错或主动确认的专词：立即晋升为活跃记忆词（1 次即生效）。</summary>
    public void RecordCorrection(string? word)
    {
        if (!_enabled) return;
        word = (word ?? "").Trim();
        if (word.Length < 2 || word.Length > 20) return;
        lock (_gate)
        {
            if (!_enabled) return;
            var now = DateTime.UtcNow;
            if (_terms.TryGetValue(word, out var t))
            {
                t.Count = Math.Max(t.Count + 1, AutoPromoteMinCount);
                t.Source = "correction";
                t.Pinned = true;
                t.LastUsedUtc = now;
            }
            else
            {
                _terms[word] = new LearnedTerm
                {
                    Word = word, Count = AutoPromoteMinCount, Source = "correction", LastUsedUtc = now, Pinned = true,
                };
            }
            TrimIfNeededUnlocked();
            SaveUnlocked();
        }
        Changed?.Invoke();
    }

    public bool Remove(string word)
    {
        bool removed;
        lock (_gate)
        {
            removed = _terms.Remove(word);
            if (removed && _enabled) SaveUnlocked();
        }
        if (removed) Changed?.Invoke();
        return removed;
    }

    public void Clear()
    {
        lock (_gate)
        {
            _terms.Clear();
            DeleteFile();
        }
        Changed?.Invoke();
    }

    private void TrimIfNeededUnlocked()
    {
        if (_terms.Count <= MaxEntries) return;
        var drop = _terms.Values
            .OrderBy(t => t.Pinned ? 1 : 0)
            .ThenBy(t => t.Count)
            .ThenBy(t => t.LastUsedUtc)
            .Take(_terms.Count - MaxEntries)
            .Select(t => t.Word)
            .ToList();
        foreach (var w in drop) _terms.Remove(w);
    }

    private void LoadUnlocked()
    {
        _terms.Clear();
        try
        {
            if (!File.Exists(_file)) return;
            var list = JsonSerializer.Deserialize<List<LearnedTerm>>(File.ReadAllText(_file), ConfigService.JsonOptions);
            if (list == null) return;
            foreach (var item in list)
            {
                var w = (item.Word ?? "").Trim();
                if (w.Length is < 2 or > 20) continue;
                _terms[w] = new LearnedTerm
                {
                    Word = w,
                    Count = Math.Max(1, item.Count),
                    Source = string.IsNullOrWhiteSpace(item.Source) ? "auto" : item.Source,
                    LastUsedUtc = item.LastUsedUtc == default ? DateTime.UtcNow : item.LastUsedUtc,
                    Pinned = item.Pinned,
                };
            }
            TrimIfNeededUnlocked();
        }
        catch (Exception e)
        {
            Log.Warn($"本地专词记忆文件损坏，已重置: {e.GetType().Name}");
            _terms.Clear();
        }
    }

    private void SaveUnlocked()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            var tmp = _file + ".tmp";
            var list = _terms.Values.OrderByDescending(t => t.Pinned).ThenByDescending(t => t.Count).ToList();
            File.WriteAllText(tmp, JsonSerializer.Serialize(list, ConfigService.JsonOptions));
            File.Move(tmp, _file, overwrite: true);
        }
        catch (Exception e) { Log.Warn($"保存本地专词记忆失败: {e.GetType().Name}"); }
    }

    private void DeleteFile()
    {
        try { if (File.Exists(_file)) File.Delete(_file); }
        catch (Exception e) { Log.Warn($"删除本地专词记忆文件失败: {e.GetType().Name}"); }
    }
}
