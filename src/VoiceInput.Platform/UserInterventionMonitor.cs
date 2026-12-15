namespace VoiceInput.Platform;

/// <summary>
/// v2.1.0 零键盘钩子（HC-3 合规）用户干预监测器：
/// 仅在免按双轨流式会话期间以 25ms 低频轮询鼠标点击与导航/删除键状态；
/// 一旦检测到用户在当前句说话过程中手动点了鼠标或按了方向键/退格/回车，立即置位 <see cref="Intervened"/>，
/// 禁止第二轨发送 Backspace，杜绝误删用户文档正文。
/// </summary>
public sealed class UserInterventionMonitor : IDisposable
{
    private static readonly int[] WatchedKeys =
    {
        Native.VK_LBUTTON, Native.VK_RBUTTON, Native.VK_MBUTTON,
        Native.VK_LEFT, Native.VK_RIGHT, Native.VK_UP, Native.VK_DOWN,
        Native.VK_HOME, Native.VK_END, Native.VK_PRIOR, Native.VK_NEXT,
        Native.VK_TAB, Native.VK_RETURN, Native.VK_BACK, Native.VK_DELETE,
    };

    private readonly Func<bool> _isSelfInjecting;
    private readonly CancellationTokenSource _cts = new();
    private readonly Thread _thread;
    private volatile bool _intervened;
    private volatile bool _disposed;

    public bool Intervened => _intervened;

    public UserInterventionMonitor(Func<bool> isSelfInjecting)
    {
        _isSelfInjecting = isSelfInjecting;
        _thread = new Thread(Loop) { IsBackground = true, Name = "StreamGuardPoll", Priority = ThreadPriority.BelowNormal };
        _thread.Start();
    }

    /// <summary>新一小句开始前复位干预标记（前提是此时未处于按键按住状态）。</summary>
    public void ResetUtterance() => _intervened = false;

    private void Loop()
    {
        var token = _cts.Token;
        // 首次记录已按下的键，避免刚点击按钮进入录音的残留按下瞬间被误判
        var prevDown = new bool[WatchedKeys.Length];
        for (int i = 0; i < WatchedKeys.Length; i++)
            prevDown[i] = (Native.GetAsyncKeyState(WatchedKeys[i]) & 0x8000) != 0;

        while (!token.IsCancellationRequested)
        {
            if (token.WaitHandle.WaitOne(25)) break;
            bool selfInject = _isSelfInjecting();
            for (int i = 0; i < WatchedKeys.Length; i++)
            {
                bool down = (Native.GetAsyncKeyState(WatchedKeys[i]) & 0x8000) != 0;
                if (down && !prevDown[i] && !selfInject)
                {
                    _intervened = true;
                }
                prevDown[i] = down;
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        if (_thread.IsAlive && Thread.CurrentThread != _thread) _thread.Join(500);
        _cts.Dispose();
    }
}
