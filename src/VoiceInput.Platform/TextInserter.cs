using System.Runtime.InteropServices;
using VoiceInput.Core;

namespace VoiceInput.Platform;

public enum InsertOutcome
{
    /// <summary>已输入到焦点位置。</summary>
    Inserted,
    /// <summary>没有可输入的焦点：文字已放入剪贴板（主流程第 5 步）。</summary>
    CopiedNoFocus,
    /// <summary>目标程序以管理员身份运行：文字已放入剪贴板（FR-29）。</summary>
    CopiedElevated,
    /// <summary>输入失败（SendInput 被拦截等）：文字已放入剪贴板。</summary>
    CopiedFailed,
    Failed,
}

/// <summary>
/// 上屏（FR-26–FR-29）。
/// <list type="bullet">
/// <item>剪贴板粘贴（默认）：保存当前剪贴板 → 写入文字 → SendInput 发送 Ctrl+V → 等 300ms → 恢复原剪贴板。</item>
/// <item>逐字输入：SendInput + KEYEVENTF_UNICODE 逐字发送，换行发回车键。</item>
/// </list>
/// </summary>
public sealed class TextInserter : ITextOutputSink, IDisposable
{
    public const int PasteRestoreDelayMs = 300;
    public const int MaxPasteRestoreDelayMs = 600;
    private readonly ClipboardService _clipboard = new();
    private readonly object _injectGate = new();
    private readonly object _restoreGate = new();
    private ClipboardSnapshot? _pendingRestoreSnap;
    private uint _pendingRestoreSeq;
    private int _restoreGen;
    private Timer? _restoreTimer;
    private volatile bool _isInjecting;
    private volatile bool _disposed;
    private long _lastInjectEndTickMs;
    private static readonly int InputSize = Marshal.SizeOf<Native.INPUT>();

    public ClipboardService Clipboard => _clipboard;
    /// <summary>当前是否有尚未执行的异步剪贴板恢复任务（用于测试与退出兜底）。</summary>
    public bool HasPendingClipboardRestore { get { lock (_restoreGate) return _pendingRestoreSnap != null; } }

    /// <summary>当前是否处于本程序主动 SendInput 注入窗口（含 40ms 冷却，防干预监测误报自身按键）。</summary>
    public bool IsSelfInjecting => _isInjecting || (Environment.TickCount64 - Volatile.Read(ref _lastInjectEndTickMs)) < 40;

    /// <summary>检测用户是否正按住任意修饰键（Ctrl / Alt / Win），用于五重安全锁防热键冲突。</summary>
    public static bool IsAnyModifierHeld()
    {
        foreach (var vk in new[] { Native.VK_CONTROL, Native.VK_LCONTROL, Native.VK_RCONTROL, Native.VK_MENU, Native.VK_LMENU, Native.VK_RMENU, Native.VK_LWIN, Native.VK_RWIN })
        {
            if ((Native.GetAsyncKeyState(vk) & 0x8000) != 0) return true;
        }
        return false;
    }

    /// <summary>
    /// v2.1.0 流式实时增量写入（纯 KEYEVENTF_UNICODE，不碰剪贴板、不污染 Win+V 历史）：
    /// 若无输入焦点、目标提权或用户正按住修饰键则返回 false。
    /// </summary>
    public bool TypeStreamingDelta(string text, ForegroundInfo target)
    {
        if (string.IsNullOrEmpty(text)) return true;
        if (!target.HasInputFocus || target.IsElevated || IsAnyModifierHeld()) return false;
        lock (_injectGate)
        {
            _isInjecting = true;
            try { return TypeText(text); }
            finally
            {
                Volatile.Write(ref _lastInjectEndTickMs, Environment.TickCount64);
                _isInjecting = false;
            }
        }
    }

    /// <summary>
    /// v2.1.0 第二轨句末静默差量校准：在单次原子锁内连续发送指定数量退格键与差量替换文本（纯 SendInput，零剪贴板操作）。
    /// </summary>
    public bool ApplyStreamingCorrection(int backspaceCount, string appendText, ForegroundInfo target)
    {
        if (backspaceCount <= 0 && string.IsNullOrEmpty(appendText)) return true;
        if (!target.HasInputFocus || target.IsElevated || IsAnyModifierHeld()) return false;

        var list = new List<Native.INPUT>(Math.Max(0, backspaceCount) * 2 + (appendText?.Length ?? 0) * 2);
        for (int i = 0; i < backspaceCount; i++)
        {
            list.Add(Native.Key(Native.VK_BACK, false));
            list.Add(Native.Key(Native.VK_BACK, true));
        }
        if (!string.IsNullOrEmpty(appendText))
        {
            var normalized = appendText.Replace("\r\n", "\n").Replace('\r', '\n');
            foreach (char c in normalized)
            {
                if (c == '\n')
                {
                    list.Add(Native.Key(Native.VK_RETURN, false));
                    list.Add(Native.Key(Native.VK_RETURN, true));
                }
                else
                {
                    list.Add(Native.Unicode(c, false));
                    list.Add(Native.Unicode(c, true));
                }
            }
        }
        if (list.Count == 0) return true;

        lock (_injectGate)
        {
            _isInjecting = true;
            try { return SendBatched(list); }
            finally
            {
                Volatile.Write(ref _lastInjectEndTickMs, Environment.TickCount64);
                _isInjecting = false;
            }
        }
    }

    /// <summary>
    /// v1.6.0 T1-4 按待粘贴文本长度自适应计算剪贴板恢复延时（300–600ms）：
    /// 基础 300ms，每增加 200 字符增加 50ms，上限 600ms，避免大段文本粘贴进慢速 OA/办公控件时剪贴板被过早恢复。
    /// </summary>
    public static int ComputePasteRestoreDelayMs(int textLength)
    {
        if (textLength <= 0) return PasteRestoreDelayMs;
        long extra = ((long)textLength / 200) * 50;
        long total = PasteRestoreDelayMs + extra;
        return total >= MaxPasteRestoreDelayMs ? MaxPasteRestoreDelayMs : (int)total;
    }

    public InsertOutcome Insert(string text, string method, ForegroundInfo target)
    {
        if (string.IsNullOrEmpty(text)) return InsertOutcome.Inserted;
        if (!target.HasInputFocus)
        {
            return _clipboard.SetText(text, excludeFromHistory: false) ? InsertOutcome.CopiedNoFocus : InsertOutcome.Failed;
        }
        if (target.IsElevated)
        {
            Log.Info("目标程序权限更高，改为放入剪贴板");
            return _clipboard.SetText(text, excludeFromHistory: false) ? InsertOutcome.CopiedElevated : InsertOutcome.Failed;
        }
        ReleaseStuckModifiers();
        bool ok = method == "typing" ? TypeText(text) : PasteText(text);
        if (ok) return InsertOutcome.Inserted;
        Log.Warn("输入失败，改为放入剪贴板");
        return _clipboard.SetText(text, excludeFromHistory: false) ? InsertOutcome.CopiedFailed : InsertOutcome.Failed;
    }

    /// <summary>
    /// FR-26 / v2.3.0 非阻塞剪贴板粘贴：
    /// 写入文字并发送 Ctrl+V 后立即返回（~2–5ms，不再阻塞识别线程 300–600ms）；
    /// 原剪贴板快照由后台异步定时器在目标程序读完粘贴内容后自动恢复，且连续快速上屏时始终保留用户最初的剪贴板快照。
    /// </summary>
    private bool PasteText(string text)
    {
        ClipboardSnapshot? snap;
        uint seqAfterSet;
        int gen;
        lock (_restoreGate)
        {
            _restoreTimer?.Dispose();
            _restoreTimer = null;
            gen = ++_restoreGen;

            // 若上一次粘贴尚未恢复且期间用户未复制新内容，继续沿用用户最初的剪贴板快照，避免连续上屏丢原剪贴板
            if (_pendingRestoreSnap != null && _clipboard.SequenceNumber == _pendingRestoreSeq)
            {
                snap = _pendingRestoreSnap;
            }
            else
            {
                _pendingRestoreSnap = null;
                snap = _clipboard.Save();
            }

            if (!_clipboard.SetText(text, excludeFromHistory: true))
            {
                _pendingRestoreSnap = null;
                Log.Warn("写入剪贴板失败，改用逐字输入");
                return TypeText(text);
            }
            seqAfterSet = _clipboard.SequenceNumber;
            _pendingRestoreSnap = snap;
            _pendingRestoreSeq = seqAfterSet;
        }

        var inputs = new[]
        {
            Native.Key(Native.VK_CONTROL, false), Native.Key(Native.VK_V, false),
            Native.Key(Native.VK_V, true), Native.Key(Native.VK_CONTROL, true),
        };
        uint sent = Native.SendInput((uint)inputs.Length, inputs, InputSize);
        if (sent != inputs.Length)
        {
            // SendInput 失败时外层会把文字兜底留在剪贴板供用户手动粘贴，此处直接作废挂起恢复快照而不调度无用定时器
            CancelPendingClipboardRestore();
            Log.Warn($"SendInput 只发送了 {sent}/{inputs.Length} 个事件, err={Marshal.GetLastWin32Error()}");
            return false;
        }

        int restoreDelay = ComputePasteRestoreDelayMs(text.Length);
        lock (_restoreGate)
        {
            if (!_disposed && _restoreGen == gen)
            {
                if (snap == null)
                {
                    Log.Warn("粘贴前未能保存剪贴板，无法恢复");
                    _pendingRestoreSnap = null;
                }
                else
                {
                    _restoreTimer = new Timer(_ => ExecuteScheduledRestore(gen), null, restoreDelay, Timeout.Infinite);
                }
            }
        }
        return true;
    }

    /// <summary>取消挂起的异步剪贴板恢复任务（避免覆盖用户主动复制的新内容或兜底文本）。</summary>
    /// <summary>最小边界接口实现：向当前前台焦点窗口采用默认剪贴板方式上屏。</summary>
    bool ITextOutputSink.Insert(string text) =>
        Insert(text, "clipboard", ForegroundWindow.Get()) == InsertOutcome.Inserted;

    public void CancelPendingClipboardRestore()
    {
        lock (_restoreGate)
        {
            _restoreGen++;
            _pendingRestoreSnap = null;
            _restoreTimer?.Dispose();
            _restoreTimer = null;
        }
    }

    /// <summary>主动写入文本到剪贴板并显式取消挂起的上屏恢复定时器，消除并发覆盖竞态。</summary>
    public bool CopyTextAndCancelRestore(string text, bool excludeFromHistory = true)
    {
        CancelPendingClipboardRestore();
        return _clipboard.SetText(text, excludeFromHistory);
    }

    private void ExecuteScheduledRestore(int expectedGen)
    {
        ClipboardSnapshot? snap;
        uint seq;
        lock (_restoreGate)
        {
            if (_restoreGen != expectedGen || _pendingRestoreSnap == null) return;
            snap = _pendingRestoreSnap;
            seq = _pendingRestoreSeq;
            _pendingRestoreSnap = null;
            _restoreTimer?.Dispose();
            _restoreTimer = null;
        }
        try
        {
            // 恢复等待期间用户自己又复制了别的内容：不覆盖用户的新内容
            if (_clipboard.SequenceNumber == seq)
            {
                if (!_clipboard.Restore(snap)) Log.Warn("原剪贴板未能完整恢复");
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"异步恢复剪贴板异常: {ex.GetType().Name}");
        }
    }

    /// <summary>立即执行挂起的剪贴板恢复（退出清理或测试收尾调用）。</summary>
    public void FlushPendingClipboardRestore()
    {
        int gen;
        lock (_restoreGate)
        {
            if (_pendingRestoreSnap == null) return;
            gen = _restoreGen;
        }
        ExecuteScheduledRestore(gen);
    }

    /// <summary>FR-27 逐字输入。</summary>
    private static bool TypeText(string text)
    {
        var list = new List<Native.INPUT>(text.Length * 2);
        var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
        foreach (char c in normalized)
        {
            if (c == '\n')
            {
                list.Add(Native.Key(Native.VK_RETURN, false));
                list.Add(Native.Key(Native.VK_RETURN, true));
            }
            else
            {
                list.Add(Native.Unicode(c, false));
                list.Add(Native.Unicode(c, true));
            }
        }
        return SendBatched(list);
    }

    private static bool SendBatched(List<Native.INPUT> list)
    {
        // 分批发送，避免一次注入过多事件被目标程序丢弃
        const int batch = 64;
        for (int i = 0; i < list.Count; i += batch)
        {
            var chunk = list.Skip(i).Take(batch).ToArray();
            uint sent = Native.SendInput((uint)chunk.Length, chunk, InputSize);
            if (sent != chunk.Length)
            {
                Log.Warn($"逐字输入被拦截 {sent}/{chunk.Length}, err={Marshal.GetLastWin32Error()}");
                return false;
            }
            if (list.Count > batch) Thread.Sleep(5);
        }
        return true;
    }

    /// <summary>快捷键是 Ctrl/Alt 时，确保它们已经松开，否则 Ctrl+V 或逐字输入会变成别的组合键。</summary>
    private static void ReleaseStuckModifiers()
    {
        var ups = new List<Native.INPUT>();
        foreach (var vk in new[] { Native.VK_RCONTROL, Native.VK_LCONTROL, Native.VK_RMENU, Native.VK_LMENU, Native.VK_LWIN, Native.VK_RWIN })
            if ((Native.GetAsyncKeyState(vk) & 0x8000) != 0)
                ups.Add(Native.Key((ushort)vk, true, extended: vk is Native.VK_RCONTROL or Native.VK_RMENU or Native.VK_RWIN));
        if (ups.Count > 0) _ = Native.SendInput((uint)ups.Count, ups.ToArray(), InputSize);
    }

    public void Dispose()
    {
        _disposed = true;
        FlushPendingClipboardRestore();
        lock (_restoreGate)
        {
            _restoreTimer?.Dispose();
            _restoreTimer = null;
        }
        _clipboard.Dispose();
    }
}
