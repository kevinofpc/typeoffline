using System.Text;

namespace VoiceInput.Core;

/// <summary>
/// 日志（FR-42）：写到 %LocalAppData%\typeoffline\logs，按天滚动，保留 7 天。
/// 只记录事件、耗时和错误，不记录识别文字和音频 —— 调用方不得把识别内容传进来。
/// </summary>
public static class Log
{
    private static readonly object Gate = new();
    private static string? _dir;
    private static int _keepDays = 7;

    public static void Init(string dir, int keepDays = 7)
    {
        lock (Gate)
        {
            _dir = dir;
            _keepDays = keepDays;
            try { Directory.CreateDirectory(dir); Cleanup(); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[DEBUG] Log.Init skipped: {ex.GetType().Name}"); }
        }
    }

    public static void Info(string message) => Write("INFO", message);
    public static void Warn(string message) => Write("WARN", message);
    /// <summary>仅输出到调试通道（不落盘、不记录语音原文），用于清理路径等低噪诊断。</summary>
    public static void Debug(string message) =>
        System.Diagnostics.Debug.WriteLine($"[DEBUG] [T{Environment.CurrentManagedThreadId}] {message}");

    public static void Error(string message, Exception? ex = null) =>
        Write("ERROR", ex == null ? message : $"{message}: {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");

    private static void Write(string level, string message)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] [T{Environment.CurrentManagedThreadId}] {message}";
        lock (Gate)
        {
            if (_dir == null) { System.Diagnostics.Debug.WriteLine(line); return; }
            try
            {
                File.AppendAllText(Path.Combine(_dir, $"{DateTime.Now:yyyy-MM-dd}.log"), line + Environment.NewLine, Encoding.UTF8);
            }
            catch { /* 日志失败不影响功能 */ }
        }
    }

    private static void Cleanup()
    {
        if (_dir == null) return;
        var cutoff = DateTime.Now.Date.AddDays(-(_keepDays - 1));
        foreach (var f in Directory.GetFiles(_dir, "*.log"))
        {
            var name = Path.GetFileNameWithoutExtension(f);
            if (DateTime.TryParseExact(name, "yyyy-MM-dd", null, System.Globalization.DateTimeStyles.None, out var d) && d < cutoff)
            {
                try { File.Delete(f); }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[DEBUG] Log.Cleanup delete skipped: {ex.GetType().Name}"); }
            }
        }
    }

    /// <summary>供测试使用：日志目录内的所有文本。</summary>
    public static string ReadAllForTest()
    {
        lock (Gate)
        {
            if (_dir == null || !Directory.Exists(_dir)) return "";
            return string.Join("\n", Directory.GetFiles(_dir, "*.log").Select(File.ReadAllText));
        }
    }
}
