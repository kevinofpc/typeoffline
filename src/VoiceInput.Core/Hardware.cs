using System.Diagnostics;
using System.Runtime.InteropServices;

namespace VoiceInput.Core;

/// <summary>硬件信息（FR-12 线程数、M0 hwinfo、关于页）。</summary>
public static class Hardware
{
    private static readonly Lazy<int> _physical = new(GetPhysicalCores);

    public static int PhysicalCores => _physical.Value;

    /// <summary>FR-12 默认识别线程数 = min(物理核心数, 4)（SenseVoice 在 4 线程最快，过多超线程反降速）。</summary>
    public static int DefaultThreads => Math.Max(1, Math.Min(PhysicalCores, 4));

    /// <summary>
    /// v2.3.0 离线 1.5B 轻度润色默认线程数（与 ASR 线程解耦）：
    /// 实测在 4 核 8 线程办公本上，llama.cpp 6 线程比 4 线程快 22%（833ms → 647ms），同时预留 2 个逻辑线程保 UI 与录音丝滑。
    /// </summary>
    public static int DefaultPolishThreads
    {
        get
        {
            int logical = Environment.ProcessorCount;
            int phys = Math.Max(1, PhysicalCores);
            if (logical > phys)
                return Math.Clamp(logical - 2, DefaultThreads, 8);
            return Math.Clamp(phys, 1, 8);
        }
    }

    private static int GetPhysicalCores()
    {
        try
        {
            if (OperatingSystem.IsWindows()) return WindowsPhysicalCores();
            if (File.Exists("/proc/cpuinfo"))
            {
                var ids = new HashSet<string>();
                string phys = "0";
                foreach (var line in File.ReadLines("/proc/cpuinfo"))
                {
                    if (line.StartsWith("physical id")) phys = line.Split(':')[1].Trim();
                    else if (line.StartsWith("core id")) ids.Add(phys + ":" + line.Split(':')[1].Trim());
                }
                if (ids.Count > 0) return ids.Count;
            }
        }
        catch (Exception ex) { Log.Debug($"Hardware probe fallback: {ex.GetType().Name}"); }
        return Environment.ProcessorCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_LOGICAL_PROCESSOR_INFORMATION
    {
        public UIntPtr ProcessorMask;
        public int Relationship;
        public long Reserved1;
        public long Reserved2;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetLogicalProcessorInformation(IntPtr buffer, ref uint returnLength);

    private static int WindowsPhysicalCores()
    {
        uint len = 0;
        GetLogicalProcessorInformation(IntPtr.Zero, ref len);
        if (len == 0) return Environment.ProcessorCount;
        IntPtr buf = Marshal.AllocHGlobal((int)len);
        try
        {
            if (!GetLogicalProcessorInformation(buf, ref len)) return Environment.ProcessorCount;
            int size = Marshal.SizeOf<SYSTEM_LOGICAL_PROCESSOR_INFORMATION>();
            int count = 0;
            for (int off = 0; off + size <= len; off += size)
            {
                var info = Marshal.PtrToStructure<SYSTEM_LOGICAL_PROCESSOR_INFORMATION>(buf + off);
                if (info.Relationship == 0) count++; // RelationProcessorCore
            }
            return count > 0 ? count : Environment.ProcessorCount;
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    public static string CpuName()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
                return (k?.GetValue("ProcessorNameString") as string)?.Trim() ?? "unknown";
            }
            if (File.Exists("/proc/cpuinfo"))
                return File.ReadLines("/proc/cpuinfo").FirstOrDefault(l => l.StartsWith("model name"))?.Split(':')[1].Trim() ?? "unknown";
        }
        catch (Exception ex) { Log.Debug($"Hardware probe fallback: {ex.GetType().Name}"); }
        return "unknown";
    }

    public static double TotalMemoryGb()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var ms = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
                if (GlobalMemoryStatusEx(ref ms)) return ms.ullTotalPhys / 1024.0 / 1024 / 1024;
            }
            if (File.Exists("/proc/meminfo"))
            {
                var l = File.ReadLines("/proc/meminfo").First(x => x.StartsWith("MemTotal"));
                return long.Parse(l.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1]) / 1024.0 / 1024;
            }
        }
        catch (Exception ex) { Log.Debug($"Hardware probe fallback: {ex.GetType().Name}"); }
        return GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 1024.0 / 1024 / 1024;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength, dwMemoryLoad;
        public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    public static string OsDescription()
    {
        var s = RuntimeInformation.OSDescription;
        if (OperatingSystem.IsWindows())
        {
            try
            {
                using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
                var name = k?.GetValue("ProductName") as string;
                var disp = k?.GetValue("DisplayVersion") as string ?? k?.GetValue("ReleaseId") as string;
                var build = k?.GetValue("CurrentBuild") as string;
                if (int.TryParse(build, out var b) && b >= 22000 && name != null) name = name.Replace("Windows 10", "Windows 11");
                s = $"{name} {disp} (build {build})";
            }
            catch (Exception ex) { Log.Debug($"Hardware probe fallback: {ex.GetType().Name}"); }
        }
        return s;
    }

    /// <summary>进程 Private Bytes（PRD 6.5 内存指标）。</summary>
    public static long PrivateBytes()
    {
        using var p = Process.GetCurrentProcess();
        p.Refresh();
        return p.PrivateMemorySize64;
    }
}

/// <summary>后台采样 Private Bytes 峰值。</summary>
public sealed class PeakMemorySampler : IDisposable
{
    private readonly Thread _thread;
    private volatile bool _stop;
    private long _peak;

    public PeakMemorySampler(int intervalMs = 50)
    {
        _peak = Hardware.PrivateBytes();
        _thread = new Thread(() =>
        {
            while (!_stop)
            {
                var v = Hardware.PrivateBytes();
                if (v > Interlocked.Read(ref _peak)) Interlocked.Exchange(ref _peak, v);
                Thread.Sleep(intervalMs);
            }
        }) { IsBackground = true, Name = "PeakMemorySampler" };
        _thread.Start();
    }

    public long PeakBytes => Math.Max(Interlocked.Read(ref _peak), Hardware.PrivateBytes());

    public void Reset() => Interlocked.Exchange(ref _peak, Hardware.PrivateBytes());

    public void Dispose() { _stop = true; _thread.Join(500); }
}
