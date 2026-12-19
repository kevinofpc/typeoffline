using Microsoft.Win32.SafeHandles;

namespace VoiceInput.Core;

/// <summary>
/// 基于 <see cref="SafeHandleZeroOrMinusOneIsInvalid"/> 的原生推理句柄安全封装基类：
/// 同时提供确定性释放、防双重释放与 GC 终结兜底，避免漏调 Dispose 时数百 MB 原生模型/显存永久泄漏。
/// </summary>
public abstract class NativeSafeHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    protected NativeSafeHandle(IntPtr handle, bool ownsHandle = true) : base(ownsHandle)
    {
        SetHandle(handle);
    }

    /// <summary>获取内部非托管指针；若句柄已无效或已关闭则抛出 <see cref="ObjectDisposedException"/>。</summary>
    public IntPtr RawHandle
    {
        get
        {
            ObjectDisposedException.ThrowIf(IsClosed, this);
            if (IsInvalid) throw new InvalidOperationException($"{GetType().Name} 句柄无效");
            return handle;
        }
    }
}

/// <summary>非拥有（借用）原生指针视图：生命周期严格依附于父 <see cref="NativeSafeHandle"/>，禁止独立释放。</summary>
internal readonly record struct BorrowedNativeView(IntPtr RawHandle)
{
    public static readonly BorrowedNativeView Zero = default;
    public bool IsZero => RawHandle == IntPtr.Zero;
}

/// <summary>ONNX Runtime <c>OrtSession*</c> 安全句柄。</summary>
internal sealed class SafeOrtSessionHandle : NativeSafeHandle
{
    public SafeOrtSessionHandle(IntPtr handle) : base(handle) { }

    protected override bool ReleaseHandle()
    {
        OnnxRuntimeNative.ReleaseSession(handle);
        return true;
    }
}

/// <summary>ONNX Runtime <c>OrtMemoryInfo*</c> 安全句柄。</summary>
internal sealed class SafeOrtMemoryInfoHandle : NativeSafeHandle
{
    public SafeOrtMemoryInfoHandle(IntPtr handle) : base(handle) { }

    protected override bool ReleaseHandle()
    {
        OnnxRuntimeNative.ReleaseMemoryInfo(handle);
        return true;
    }
}

/// <summary>llama.cpp <c>llama_model*</c> 安全句柄。</summary>
internal sealed class SafeLlamaModelHandle : NativeSafeHandle
{
    public SafeLlamaModelHandle(IntPtr handle) : base(handle) { }

    protected override bool ReleaseHandle()
    {
        LlamaNative.llama_model_free(handle);
        return true;
    }
}

/// <summary>llama.cpp <c>llama_context*</c> 安全句柄。</summary>
internal sealed class SafeLlamaContextHandle : NativeSafeHandle
{
    public SafeLlamaContextHandle(IntPtr handle) : base(handle) { }

    protected override bool ReleaseHandle()
    {
        LlamaNative.llama_free(handle);
        return true;
    }
}

/// <summary>llama.cpp 扩展 batch 安全句柄。</summary>
internal sealed class SafeLlamaBatchExtHandle : NativeSafeHandle
{
    public SafeLlamaBatchExtHandle(IntPtr handle) : base(handle) { }

    protected override bool ReleaseHandle()
    {
        LlamaNative.llama_batch_ext_free(handle);
        return true;
    }
}
