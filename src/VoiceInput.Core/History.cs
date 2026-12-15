using System.Text.Json;

namespace VoiceInput.Core;

public sealed class HistoryEntry
{
    public DateTime Time { get; set; }
    public string RawText { get; set; } = "";
    public string FinalText { get; set; } = "";
}

/// <summary>
/// 历史记录（FR-34）：默认关闭。开启后保存最近 200 条（时间、原始识别文本、最终文本），
/// 存于 %LocalAppData%\typeoffline\history.json；可一键清空；关闭开关时立即删除文件。
/// </summary>
public sealed class HistoryStore
{
    public const int MaxEntries = 200;
    private readonly string _file;
    private readonly object _gate = new();
    private List<HistoryEntry> _items = new();
    private bool _enabled;

    public event Action? Changed;

    public HistoryStore(string file) => _file = file;

    public bool Enabled => _enabled;

    public void SetEnabled(bool enabled)
    {
        lock (_gate)
        {
            _enabled = enabled;
            if (enabled) LoadUnlocked();
            else
            {
                _items.Clear();
                DeleteFile();
            }
        }
        Changed?.Invoke();
    }

    private void LoadUnlocked()
    {
        try
        {
            _items = File.Exists(_file)
                ? JsonSerializer.Deserialize<List<HistoryEntry>>(File.ReadAllText(_file), ConfigService.JsonOptions) ?? new()
                : new();
        }
        catch (Exception e)
        {
            Log.Warn($"历史记录文件损坏，已重置: {e.GetType().Name}");
            _items = new();
        }
        if (_items.Count > MaxEntries) _items = _items.TakeLast(MaxEntries).ToList();
    }

    public IReadOnlyList<HistoryEntry> Items { get { lock (_gate) return _items.ToList(); } }

    public void Add(string raw, string final)
    {
        lock (_gate)
        {
            if (!_enabled) return; // 默认不把识别文字写到磁盘（硬约束 4）
            _items.Add(new HistoryEntry { Time = DateTime.Now, RawText = raw, FinalText = final });
            if (_items.Count > MaxEntries) _items.RemoveRange(0, _items.Count - MaxEntries);
            SaveUnlocked();
        }
        Changed?.Invoke();
    }

    public void Update(int index, string finalText)
    {
        lock (_gate)
        {
            if (!_enabled || index < 0 || index >= _items.Count) return;
            _items[index].FinalText = finalText;
            SaveUnlocked();
        }
        Changed?.Invoke();
    }

    /// <summary>v1.8.0 删除单条历史记录并立即落盘。</summary>
    public bool RemoveAt(int index)
    {
        lock (_gate)
        {
            if (!_enabled || index < 0 || index >= _items.Count) return false;
            _items.RemoveAt(index);
            SaveUnlocked();
        }
        Changed?.Invoke();
        return true;
    }

    public void Clear()
    {
        lock (_gate)
        {
            _items.Clear();
            DeleteFile();
        }
        Changed?.Invoke();
    }

    private void SaveUnlocked()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            var tmp = _file + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_items, ConfigService.JsonOptions));
            File.Move(tmp, _file, overwrite: true);
        }
        catch (Exception e) { Log.Warn($"保存历史记录失败: {e.GetType().Name}"); }
    }

    private void DeleteFile()
    {
        try { if (File.Exists(_file)) File.Delete(_file); } catch (Exception e) { Log.Warn($"删除历史记录失败: {e.GetType().Name}"); }
    }

    /// <summary>
    /// FR-24 根据用户的修改找出“新写法”：返回修改后文本中与原文不同的最长连续片段（≥2 个字），作为建议的热词。
    /// </summary>
    public static string? SuggestHotword(string before, string after)
    {
        if (string.IsNullOrWhiteSpace(after) || before == after) return null;
        int p = 0;
        while (p < before.Length && p < after.Length && before[p] == after[p]) p++;
        int s = 0;
        while (s < before.Length - p && s < after.Length - p && before[^(s + 1)] == after[^(s + 1)]) s++;
        var changed = after.Substring(p, after.Length - p - s).Trim();
        // 扩展到完整的词：向两边扩展连续的汉字/英文，最多到 8 个字
        if (changed.Length == 0) return null;
        int start = p, end = after.Length - s;
        while (start > 0 && end - start < 8 && IsWordChar(after[start - 1]) && changed.Length < 2) { start--; changed = after[start..end]; }
        while (end < after.Length && end - start < 8 && IsWordChar(after[end]) && changed.Length < 2) { end++; changed = after[start..end]; }
        changed = changed.Trim().Trim('，', '。', '、', '！', '？', ',', '.');
        return changed.Length >= 2 && changed.Length <= 20 ? changed : null;
    }

    private static bool IsWordChar(char c) => Text.CharUtil.IsCjk(c) || Text.CharUtil.IsLatinOrDigit(c);
}
