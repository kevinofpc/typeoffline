namespace VoiceInput.Core;

/// <summary>录音会话阶段。</summary>
public enum RecordingPhase
{
    Idle = 0,
    HoldRecording = 1,
    ContinuousRecording = 2,
}

/// <summary>
/// 线程安全单源录音状态机：统一控制线程状态转移与音频回调/识别/UI 跨线程可见性，
/// 彻底避免非 volatile 标志漂移及启动失败时未回滚导致的假录音卡死。
/// </summary>
public sealed class RecordingStateMachine
{
    private readonly object _gate = new();
    private int _phase; // RecordingPhase
    private int _sessionId;

    public RecordingPhase Phase => (RecordingPhase)Volatile.Read(ref _phase);
    public bool IsRecording => Volatile.Read(ref _phase) != (int)RecordingPhase.Idle;
    public bool IsContinuous => Volatile.Read(ref _phase) == (int)RecordingPhase.ContinuousRecording;
    public int SessionId => Volatile.Read(ref _sessionId);

    /// <summary>进入录音态并分配单调递增会话编号；若已在录音中则覆盖为新会话并返回新编号。</summary>
    public int Begin(bool continuous)
    {
        lock (_gate)
        {
            int next = ++_sessionId;
            Volatile.Write(ref _phase, (int)(continuous ? RecordingPhase.ContinuousRecording : RecordingPhase.HoldRecording));
            return next;
        }
    }

    /// <summary>正常结束录音：若当前处于录音态则返回 true 并带出是否为连续模式；否则返回 false。</summary>
    public bool TryEnd(out bool wasContinuous)
    {
        lock (_gate)
        {
            var cur = (RecordingPhase)_phase;
            if (cur == RecordingPhase.Idle)
            {
                wasContinuous = false;
                return false;
            }
            wasContinuous = cur == RecordingPhase.ContinuousRecording;
            Volatile.Write(ref _phase, (int)RecordingPhase.Idle);
            return true;
        }
    }

    /// <summary>取消录音并回到空闲态；返回取消前是否处于录音中。</summary>
    public bool Cancel()
    {
        lock (_gate)
        {
            bool was = _phase != (int)RecordingPhase.Idle;
            Volatile.Write(ref _phase, (int)RecordingPhase.Idle);
            return was;
        }
    }

    /// <summary>若当前会话编号仍等于 expectedSessionId，则回滚为空闲态（用于定时器超时或启动中途失败回滚）。</summary>
    public bool TryRollback(int expectedSessionId)
    {
        lock (_gate)
        {
            if (_sessionId != expectedSessionId || _phase == (int)RecordingPhase.Idle)
                return false;
            Volatile.Write(ref _phase, (int)RecordingPhase.Idle);
            return true;
        }
    }

    /// <summary>判断某会话编号是否仍为当前活跃录音会话。</summary>
    public bool IsActiveSession(int sessionId)
    {
        lock (_gate)
            return _phase != (int)RecordingPhase.Idle && _sessionId == sessionId;
    }
}
