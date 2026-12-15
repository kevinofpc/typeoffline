using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using VoiceInput.Core;

namespace VoiceInput.Platform;

/// <summary>剪贴板快照：按原顺序保存的各格式原始数据。</summary>
public sealed class ClipboardSnapshot
{
    public List<(uint Format, string Name, byte[] Data)> Items { get; } = new();
    public bool IsEmpty => Items.Count == 0;
    public long TotalBytes => Items.Sum(i => (long)i.Data.Length);
}

/// <summary>
/// 剪贴板操作（FR-26、PRD 6.5）。所有操作在专用 STA 线程上执行，使用一个隐藏的消息窗口作为剪贴板所有者；
/// 剪贴板被占用时重试 5 次，每次间隔 50ms。
/// 保存/恢复：枚举全部格式，保存所有 HGLOBAL 型数据（Unicode 文本、RTF、HTML、DIB 图片、文件列表 CF_HDROP 等），
/// GDI 句柄型格式（CF_BITMAP、CF_ENHMETAFILE 等）由系统从 DIB 等格式自动合成，无需单独保存。
/// </summary>
public sealed class ClipboardService : IDisposable
{
    public const int Retries = 5;
    public const int RetryDelayMs = 50;
    public const long MaxSnapshotBytes = 128L * 1024 * 1024;

    private readonly Thread _thread;
    private readonly BlockingCollection<Action> _queue = new();
    private IntPtr _hwnd;
    private readonly uint _cfExclude, _cfHistory, _cfCloud;

    public ClipboardService()
    {
        _cfExclude = Native.RegisterClipboardFormat("ExcludeClipboardContentFromMonitorProcessing");
        _cfHistory = Native.RegisterClipboardFormat("CanIncludeInClipboardHistory");
        _cfCloud = Native.RegisterClipboardFormat("CanUploadToCloudClipboard");
        using var ready = new ManualResetEventSlim();
        _thread = new Thread(() =>
        {
            _hwnd = Native.CreateWindowEx(0, "STATIC", "typeofflineClipboard", 0, 0, 0, 0, 0, Native.HWND_MESSAGE, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            ready.Set();
            foreach (var a in _queue.GetConsumingEnumerable())
            {
                try { a(); } catch (Exception e) { Log.Error("剪贴板操作异常", e); }
            }
            if (_hwnd != IntPtr.Zero) Native.DestroyWindow(_hwnd);
        }) { IsBackground = true, Name = "ClipboardSTA" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        ready.Wait(2000);
    }

    private T Run<T>(Func<T> f)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _queue.Add(() => { try { tcs.SetResult(f()); } catch (Exception e) { tcs.SetException(e); } });
        return tcs.Task.GetAwaiter().GetResult();
    }

    private bool Open()
    {
        for (int i = 0; i < Retries; i++)
        {
            if (Native.OpenClipboard(_hwnd)) return true;
            Thread.Sleep(RetryDelayMs);
        }
        return false;
    }

    public uint SequenceNumber => Native.GetClipboardSequenceNumber();

    private static bool IsHGlobalFormat(uint f, string name)
    {
        if (f is Native.CF_BITMAP or Native.CF_METAFILEPICT or Native.CF_PALETTE or Native.CF_ENHMETAFILE or Native.CF_OWNERDISPLAY
            or Native.CF_DSPBITMAP or Native.CF_DSPMETAFILEPICT or Native.CF_DSPENHMETAFILE) return false;
        if (f >= Native.CF_PRIVATEFIRST && f <= Native.CF_GDIOBJLAST) return false;
        // OLE 剪贴板的私有数据依赖源程序进程，原样恢复没有意义
        if (name is "Ole Private Data" or "DataObject" or "Object Descriptor" or "Link Source Descriptor" or "Embed Source" or "Link Source") return false;
        return true;
    }

    private static readonly HashSet<uint> TextFormats = new() { Native.CF_UNICODETEXT, Native.CF_TEXT, Native.CF_OEMTEXT, Native.CF_LOCALE };

    /// <summary>保存当前剪贴板。返回 null 表示无法打开剪贴板。</summary>
    public ClipboardSnapshot? Save() => Run(() =>
    {
        if (!Open()) { Log.Warn("保存剪贴板失败：剪贴板被占用"); return null; }
        var snap = new ClipboardSnapshot();
        try
        {
            uint f = 0;
            long total = 0;
            bool overflow = false;
            while ((f = Native.EnumClipboardFormats(f)) != 0)
            {
                string name = FormatName(f);
                if (!IsHGlobalFormat(f, name)) continue;
                IntPtr h = Native.GetClipboardData(f);
                if (h == IntPtr.Zero) continue;
                long size = (long)Native.GlobalSize(h);
                if (size <= 0) continue;
                if (total + size > MaxSnapshotBytes) { overflow = true; if (!TextFormats.Contains(f)) continue; }
                IntPtr p = Native.GlobalLock(h);
                if (p == IntPtr.Zero) continue;
                try
                {
                    var data = new byte[size];
                    Marshal.Copy(p, data, 0, (int)size);
                    snap.Items.Add((f, name, data));
                    total += size;
                }
                finally { Native.GlobalUnlock(h); }
            }
            if (overflow) Log.Warn($"剪贴板内容超过 {MaxSnapshotBytes / 1024 / 1024}MB，只保存了文本等部分格式");
        }
        finally { Native.CloseClipboard(); }
        return snap;
    });

    private static string FormatName(uint f)
    {
        if (f < 0xC000) return "";
        var sb = new StringBuilder(256);
        return Native.GetClipboardFormatName(f, sb, sb.Capacity) > 0 ? sb.ToString() : "";
    }

    /// <summary>恢复剪贴板。失败时至少尝试恢复文本，并写日志。</summary>
    public bool Restore(ClipboardSnapshot snap) => Run(() =>
    {
        if (TryRestore(snap.Items)) return true;
        Log.Warn("恢复剪贴板失败，尝试只恢复文本");
        var textOnly = snap.Items.Where(i => TextFormats.Contains(i.Format)).ToList();
        Thread.Sleep(100);
        if (textOnly.Count > 0 && TryRestore(textOnly)) { Log.Warn("剪贴板只恢复了文本格式"); return false; }
        Log.Error("恢复剪贴板失败");
        return false;
    });

    private bool TryRestore(List<(uint Format, string Name, byte[] Data)> items)
    {
        if (!Open()) return false;
        try
        {
            if (!Native.EmptyClipboard()) return false;
            bool ok = true;
            foreach (var (fmt, _, data) in items)
            {
                if (!SetData(fmt, data)) ok = false;
            }
            return ok;
        }
        finally { Native.CloseClipboard(); }
    }

    private static bool SetData(uint fmt, byte[] data)
    {
        IntPtr h = Native.GlobalAlloc(Native.GMEM_MOVEABLE, (UIntPtr)Math.Max(1, data.Length));
        if (h == IntPtr.Zero) return false;
        IntPtr p = Native.GlobalLock(h);
        if (p == IntPtr.Zero) { Native.GlobalFree(h); return false; }
        Marshal.Copy(data, 0, p, data.Length);
        Native.GlobalUnlock(h);
        if (Native.SetClipboardData(fmt, h) == IntPtr.Zero) { Native.GlobalFree(h); return false; }
        return true; // 成功后内存归系统所有
    }

    /// <summary>
    /// 写入文本。excludeFromHistory = true 时标记“不进入 Windows 剪贴板历史/云剪贴板”，
    /// 避免识别文字留在剪贴板历史里（隐私）。
    /// </summary>
    public bool SetText(string text, bool excludeFromHistory) => Run(() =>
    {
        if (!Open()) { Log.Warn("写入剪贴板失败：剪贴板被占用"); return false; }
        try
        {
            if (!Native.EmptyClipboard()) return false;
            var bytes = Encoding.Unicode.GetBytes(text + "\0");
            if (!SetData(Native.CF_UNICODETEXT, bytes)) return false;
            if (excludeFromHistory)
            {
                SetData(_cfExclude, new byte[] { 0, 0, 0, 0 });
                SetData(_cfHistory, BitConverter.GetBytes(0));
                SetData(_cfCloud, BitConverter.GetBytes(0));
            }
            return true;
        }
        finally { Native.CloseClipboard(); }
    });

    public string? GetText() => Run(() =>
    {
        if (!Open()) return null;
        try
        {
            IntPtr h = Native.GetClipboardData(Native.CF_UNICODETEXT);
            if (h == IntPtr.Zero) return null;
            IntPtr p = Native.GlobalLock(h);
            try { return Marshal.PtrToStringUni(p); }
            finally { Native.GlobalUnlock(h); }
        }
        finally { Native.CloseClipboard(); }
    });

    public void Dispose()
    {
        _queue.CompleteAdding();
        _thread.Join(1000);
    }
}
