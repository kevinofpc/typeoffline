namespace VoiceInput.Core;

/// <summary>
/// 线程安全引用计数原生资源包装器：防止模型热重载或退出清理期间释放仍在被识别/预览线程使用的原生句柄（UAF）。
/// 构造时初始引用计数为 1（归宿主所有）；业务线程通过 <see cref="TryAcquire"/> 借用并在 <c>using</c> 结束时自动归还；
/// 当且仅当引用计数归零时恰好调用一次 <c>onDispose</c>。
/// </summary>
public sealed class RefCounted<T> : IDisposable where T : class
{
    private readonly Action<T> _onDispose;
    private readonly ManualResetEventSlim _idleEvent = new(initialState: true);
    private int _refCount = 1;
    private int _activeLeases;
    private int _ownerReleased;

    public T Value { get; }

    /// <summary>当前在途业务租借数量（不含宿主自身持有的初始引用）。</summary>
    public int ActiveLeases => Volatile.Read(ref _activeLeases);

    /// <summary>是否已完成释放（引用计数归零）。</summary>
    public bool IsDisposed => Volatile.Read(ref _refCount) <= 0;

    public RefCounted(T value, Action<T> onDispose)
    {
        Value = value ?? throw new ArgumentNullException(nameof(value));
        _onDispose = onDispose ?? throw new ArgumentNullException(nameof(onDispose));
    }

    public readonly struct Lease : IDisposable
    {
        private readonly RefCounted<T>? _owner;
        public T Value => _owner is not null ? _owner.Value : throw new InvalidOperationException("空的资源租约");
        public bool IsValid => _owner is not null;

        internal Lease(RefCounted<T> owner) => _owner = owner;

        public void Dispose() => _owner?.ReleaseLease();
    }

    /// <summary>尝试增加一次业务租借；若宿主已释放且无活跃引用，返回 false。</summary>
    public bool TryAcquire(out Lease lease)
    {
        while (true)
        {
            int cur = Volatile.Read(ref _refCount);
            if (cur <= 0)
            {
                lease = default;
                return false;
            }
            if (Interlocked.CompareExchange(ref _refCount, cur + 1, cur) == cur)
            {
                if (Interlocked.Increment(ref _activeLeases) == 1)
                    _idleEvent.Reset();
                lease = new Lease(this);
                return true;
            }
        }
    }

    /// <summary>热重载切换前礼貌等待在途业务租借排空，避免两份原生模型同时驻留内存。</summary>
    public bool WaitForZeroActiveLeases(int timeoutMs)
    {
        if (Volatile.Read(ref _activeLeases) == 0) return true;
        try { return _idleEvent.Wait(Math.Max(0, timeoutMs)); }
        catch (ObjectDisposedException) { return true; }
    }

    private void ReleaseLease()
    {
        if (Interlocked.Decrement(ref _activeLeases) == 0)
        {
            try { _idleEvent.Set(); }
            catch (ObjectDisposedException) { /* 释放竞态：空闲事件已销毁 */ }
        }
        DecrementAndMaybeDispose();
    }

    /// <summary>释放宿主自身持有权（幂等，多次调用只扣减一次）。</summary>
    public void ReleaseOwner()
    {
        if (Interlocked.Exchange(ref _ownerReleased, 1) == 0)
            DecrementAndMaybeDispose();
    }

    private void DecrementAndMaybeDispose()
    {
        if (Interlocked.Decrement(ref _refCount) == 0)
        {
            try
            {
                _onDispose(Value);
            }
            catch (Exception ex)
            {
                Log.Warn($"释放引用计数资源 {typeof(T).Name} 异常: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                try { _idleEvent.Set(); }
            catch (ObjectDisposedException) { /* 释放竞态：空闲事件已销毁 */ }
                _idleEvent.Dispose();
            }
        }
    }

    public void Dispose() => ReleaseOwner();
}
