using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace VoiceInput.Core;

/// <summary>
/// v2.4.1 整洁安装目录原生库加载器（零网络、零 NuGet）：
/// 当程序部署为整洁目录结构（根目录仅保留 typeoffline.exe，.NET 运行库在 bin\，AI 推理原生 DLL 在 native\）时，
/// 负责将 native\ 纳入安全 DLL 搜索路径并拦截 VoiceInput.Core 与 sherpa-onnx 的 P/Invoke，
/// 确保 sherpa-onnx-c-api.dll、onnxruntime.dll、llama.dll、ggml*.dll、ggml-vulkan.dll、libomp.dll 全部从 native\ 精准加载；
/// 在开发构建与单元测试扁平目录中自动无缝回落到 AppContext.BaseDirectory。
/// </summary>
public static class NativeLibraryLoader
{
    private const uint LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR = 0x00000100;
    private const uint LOAD_LIBRARY_SEARCH_DEFAULT_DIRS = 0x00001000;

    private static readonly object Gate = new();
    private static bool _initialized;
    private static string _nativeDir = AppContext.BaseDirectory;

    /// <summary>当前生效的 AI 原生推理动态库目录（发布版为 &lt;root&gt;\native，开发/测试版回落为 AppContext.BaseDirectory）。</summary>
    public static string NativeDir
    {
        get
        {
            EnsureInitialized();
            return _nativeDir;
        }
    }

    /// <summary>解析指定应用根目录对应的原生引擎库目录。</summary>
    public static string ResolveNativeDir(string? appRootDir = null, string? baseDir = null)
    {
        string b = TrimSep(baseDir ?? AppContext.BaseDirectory);
        string root = TrimSep(appRootDir ?? AppPaths.ResolveDefaultAppDir(b));
        string candidate = Path.Combine(root, "native");
        if (Directory.Exists(candidate) && HasNativeLibraries(candidate))
            return candidate;
        return b;
    }

#pragma warning disable CA2255 // 内部共享基础库有意通过 ModuleInitializer 在首次 P/Invoke 前初始化 native\ 安全加载路径
    [ModuleInitializer]
#pragma warning restore CA2255
    public static void EnsureInitialized()
    {
        if (_initialized) return;
        lock (Gate)
        {
            if (_initialized) return;
            string baseDir = TrimSep(AppContext.BaseDirectory);
            _nativeDir = ResolveNativeDir(AppPaths.ResolveDefaultAppDir(baseDir), baseDir);

            if (OperatingSystem.IsWindows() &&
                !string.Equals(_nativeDir, baseDir, StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    // 保留应用目录、System32 与用户安全搜索目录，并将 native\ 与 bin\ 加入安全搜索目录，
                    // 确保 ggml_backend_load_all_from_path 动态加载的 ggml-cpu-*.dll / ggml-vulkan.dll 能找到同目录 libomp.dll 与 ggml-base.dll。
                    SetDefaultDllDirectories(LOAD_LIBRARY_SEARCH_DEFAULT_DIRS);
                    AddDllDirectory(_nativeDir);
                    AddDllDirectory(baseDir);
                }
                catch
                {
                    // 兼容极老系统或受限宿主，后续 DllImportResolver 仍可通过绝对路径加载
                }
            }

            RegisterResolver(typeof(NativeLibraryLoader).Assembly);
            try
            {
                RegisterResolver(typeof(SherpaOnnx.OfflineRecognizer).Assembly);
            }
            catch
            {
                // 若当前宿主未加载 sherpa-onnx 程序集则忽略
            }

            _initialized = true;
        }
    }

    /// <summary>在调用 ggml_backend_load_all_from_path 前预加载核心依赖，防止二级插件 DLL 寻址失败。</summary>
    internal static void PreloadLlamaDependencies()
    {
        EnsureInitialized();
        if (!OperatingSystem.IsWindows()) return;
        foreach (var dep in new[] { "libomp.dll", "ggml-base.dll", "ggml.dll" })
        {
            var full = Path.Combine(_nativeDir, dep);
            if (File.Exists(full))
                LoadWindowsLibrary(full);
        }
    }

    private static void RegisterResolver(Assembly asm)
    {
        try
        {
            NativeLibrary.SetDllImportResolver(asm, ResolveDllImport);
        }
        catch (InvalidOperationException)
        {
            // 该程序集已注册解析器（重复调用幂等忽略）
        }
    }

    private static IntPtr ResolveDllImport(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (string.IsNullOrWhiteSpace(libraryName)) return IntPtr.Zero;
        if (Path.IsPathRooted(libraryName)) return IntPtr.Zero;

        string ext = OperatingSystem.IsWindows() ? ".dll" : ".so";
        string fileName = libraryName.EndsWith(ext, StringComparison.OrdinalIgnoreCase)
            ? libraryName
            : libraryName + ext;

        string candidate = Path.Combine(_nativeDir, fileName);
        if (!File.Exists(candidate))
        {
            // Linux 上可能带 lib 前缀（如 libonnxruntime.so）
            if (!OperatingSystem.IsWindows() && !fileName.StartsWith("lib", StringComparison.Ordinal))
            {
                string libCand = Path.Combine(_nativeDir, "lib" + fileName);
                if (File.Exists(libCand)) candidate = libCand;
                else return IntPtr.Zero;
            }
            else
            {
                return IntPtr.Zero; // 系统 DLL（如 vulkan-1.dll / kernel32.dll）交由操作系统默认解析
            }
        }

        if (OperatingSystem.IsWindows())
        {
            IntPtr h = LoadWindowsLibrary(candidate);
            if (h != IntPtr.Zero) return h;
        }

        return NativeLibrary.TryLoad(candidate, out var handle) ? handle : IntPtr.Zero;
    }

    private static IntPtr LoadWindowsLibrary(string fullPath)
    {
        IntPtr h = LoadLibraryExW(fullPath, IntPtr.Zero, LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_DEFAULT_DIRS);
        return h != IntPtr.Zero ? h : LoadLibraryExW(fullPath, IntPtr.Zero, 0);
    }

    private static bool HasNativeLibraries(string dir)
    {
        try
        {
            string pattern = OperatingSystem.IsWindows() ? "*.dll" : "*.so*";
            return Directory.EnumerateFiles(dir, pattern, SearchOption.TopDirectoryOnly).Any();
        }
        catch
        {
            return false;
        }
    }

    private static string TrimSep(string path) =>
        path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetDefaultDllDirectories(uint directoryFlags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr AddDllDirectory(string newDirectory);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryExW(string lpLibFileName, IntPtr hFile, uint dwFlags);
}
