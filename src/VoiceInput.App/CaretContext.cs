using System.Windows.Automation;
using System.Windows.Automation.Text;
using VoiceInput.Core;

namespace VoiceInput.App;

/// <summary>
/// 读取光标前已有的文字，作为识别的上下文（帮助模型认对文中已出现的人名、术语）。
/// 用 Windows 无障碍接口（UI Automation）读取当前焦点控件：
///   1) 支持文本模式的控件（记事本、Word、浏览器输入框、WPF 等）：从光标往前取最多 maxChars 个字；
///   2) 只支持值模式的控件：取内容末尾 maxChars 个字（不知道光标位置时的近似）。
/// 密码框和本程序自己的窗口跳过。读到的内容只在内存中用于本次识别，不写日志、不保存。
/// 在专用后台线程中读取并限时：有些程序响应无障碍请求很慢甚至卡住，不能让它拖住快捷键或识别。
/// </summary>
public static class CaretContext
{
    private static int _busy;

    /// <summary>开始读取；超时或出错时结果为空字符串。上一次读取还没结束（目标程序卡住）时直接返回空。</summary>
    public static Task<string> ReadAsync(int maxChars, int timeoutMs) =>
        ReadWithStatusAsync(maxChars, timeoutMs).ContinueWith(t => t.IsCompletedSuccessfully ? t.Result.Text : "", TaskScheduler.Default);

    /// <summary>
    /// v2.1.0 带可读状态的 UIA 光标前文本读取（五重安全锁之锁 2）：
    /// 区分「控件可读但为空 (Readable=true, Text="")」与「控件不支持 UIA / 超时 (Readable=false)」，
    /// 让流式二修精准拦截光标被挪走或内容已被清空的情况。
    /// </summary>
    public static Task<(bool Readable, string Text)> ReadWithStatusAsync(int maxChars, int timeoutMs)
    {
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0) return Task.FromResult((false, ""));
        var tcs = new TaskCompletionSource<(bool, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { tcs.TrySetResult(ReadDetailed(maxChars)); }
            catch (Exception e)
            {
                Log.Info($"读取光标前文字失败: {e.GetType().Name}");   // 只记异常类型，不记内容
                tcs.TrySetResult((false, ""));
            }
            finally { Volatile.Write(ref _busy, 0); }
        })
        { IsBackground = true, Name = "CaretContext" };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
        _ = Task.Delay(timeoutMs).ContinueWith(_ => tcs.TrySetResult((false, "")), TaskScheduler.Default);
        return tcs.Task;
    }

    private static (bool Readable, string Text) ReadDetailed(int maxChars)
    {
        var el = AutomationElement.FocusedElement;
        if (el == null) return (false, "");
        var cur = el.Current;
        if (cur.IsPassword || cur.ProcessId == Environment.ProcessId) return (false, "");

        if (el.TryGetCurrentPattern(TextPattern.Pattern, out var tpObj) && tpObj is TextPattern tp)
        {
            var sel = tp.GetSelection();
            if (sel.Length > 0)
            {
                // 选区（或光标处的空选区）的起点就是光标位置；从这里往前扩 maxChars 个字
                var r = sel[0].Clone();
                r.MoveEndpointByRange(TextPatternRangeEndpoint.End, r, TextPatternRangeEndpoint.Start);
                r.MoveEndpointByUnit(TextPatternRangeEndpoint.Start, TextUnit.Character, -maxChars);
                return (true, Clean(r.GetText(maxChars * 2), maxChars));
            }
        }
        if (el.TryGetCurrentPattern(ValuePattern.Pattern, out var vpObj) && vpObj is ValuePattern vp)
        {
            if (vp.Current.IsReadOnly) return (false, "");
            return (true, Clean(vp.Current.Value, maxChars));
        }
        return (false, "");
    }

    /// <summary>去掉控制字符，只保留最后 maxChars 个字。</summary>
    internal static string Clean(string? s, int maxChars)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var t = new string(s.Select(ch => char.IsControl(ch) ? ' ' : ch).ToArray()).Trim();
        return t.Length > maxChars ? t[^maxChars..] : t;
    }
}
