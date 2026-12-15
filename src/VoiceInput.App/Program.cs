using System.Diagnostics;
using System.Windows;
using VoiceInput.Core;

namespace VoiceInput.App;

public static class Program
{
    private const string MutexName = @"Local\typeoffline.SingleInstance";
    private const string ShowEventName = @"Local\typeoffline.ShowSettings";

    [STAThread]
    public static int Main(string[] args)
    {
        NativeLibraryLoader.EnsureInitialized();
        // 性能自检子进程（FR-14）：只测模型，不启动界面
        if (SelfTestChild.TryRun(args, out int code)) return code;
        // MSI 安装时以系统权限调用（FR-40）：不启动界面
        if (args.Length >= 2 && args[0] == "--install-policy") return InstallPolicy(args[1]);
        if (args.Length >= 2 && args[0] == "--machine-autostart") return MachineAutostart(args[1] == "on");
        // 诊断：检查能否读到光标前的文字（5 秒内把光标点进要测试的输入框）
        if (args.Length >= 1 && args[0] == "--test-caret") return TestCaret();

        var paths = new AppPaths();
        paths.EnsureUserDirs();
        Log.Init(paths.LogDir);

        // 开机自启动（HKLM 或 HKCU Run）时，如果用户在设置里关掉了开机启动，直接退出
        if (args.Contains("--autostart"))
        {
            var probe = new ConfigService(paths);
            probe.Load();
            if (!probe.Effective.StartWithWindows) return 0;
        }

        using var mutex = new Mutex(true, MutexName, out bool first);
        if (!first)
        {
            if (args.Contains("--autostart")) return 0; // 开机自启动重复触发（HKLM 与 HKCU 都有）：静默退出
            // 已经在运行：通知已有实例打开设置页
            try { using var ev = EventWaitHandle.OpenExisting(ShowEventName); ev.Set(); }
            catch { System.Windows.MessageBox.Show(Strings.AlreadyRunning, Strings.AppName); }
            return 0;
        }
        using var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);

        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Error("未处理的异常", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) => { Log.Error("未观察的任务异常", e.Exception); e.SetObserved(); };

        Log.Info($"启动 版本 {Version} 进程 {Environment.ProcessId} 系统 {Hardware.OsDescription()} CPU {Hardware.CpuName()} 物理核心 {Hardware.PhysicalCores}");
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        ModernTheme.ApplyTo(app);
        app.DispatcherUnhandledException += (_, e) =>
        {
            Log.Error("界面线程异常", e.Exception);
            e.Handled = true; // 保持程序运行（稳定性要求）
        };
        AppController? controller = null;
        app.Startup += (_, _) =>
        {
            controller = new AppController(app, paths, autostart: args.Contains("--autostart"));
            controller.Start();
            var t = new Thread(() =>
            {
                while (true)
                {
                    showEvent.WaitOne();
                    app.Dispatcher.BeginInvoke(() => controller?.ShowSettings());
                }
            }) { IsBackground = true, Name = "SingleInstanceSignal" };
            t.Start();
        };
        app.Exit += (_, _) => controller?.Dispose();
        int rc = app.Run();
        Log.Info("退出");
        return rc;
    }

    /// <summary>把安装属性 POLICYFILE 指定的策略文件复制为 %ProgramData%\typeoffline\policy.json。</summary>
    private static int InstallPolicy(string source)
    {
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), AppPaths.AppName);
            Directory.CreateDirectory(dir);
            // 先校验是合法的 JSON，避免把错误的文件装上
            System.Text.Json.JsonDocument.Parse(File.ReadAllText(source), new System.Text.Json.JsonDocumentOptions { CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true }).Dispose();
            File.Copy(source, Path.Combine(dir, "policy.json"), overwrite: true);
            return 0;
        }
        catch { return 1603; }
    }

    private static int TestCaret()
    {
        Thread.Sleep(5000);
        var sw = Stopwatch.StartNew();
        var text = CaretContext.ReadAsync(Qwen3AsrRecognizer.MaxContextChars, 1000).GetAwaiter().GetResult();
        long ms = sw.ElapsedMilliseconds;
        var msg = text.Length == 0
            ? $"没有读到光标前的文字（用时 {ms}ms）。\n可能原因：该软件不支持 Windows 无障碍接口、光标不在输入框里、或是密码框。"
            : $"读到 {text.Length} 个字（用时 {ms}ms）：\n\n{text}\n\n传给模型的上下文：\n{Qwen3AsrRecognizer.TrimContext(text)}";
        System.Windows.MessageBox.Show(msg, Strings.AppName + " 光标上下文诊断");
        return 0;
    }

    private static int MachineAutostart(bool on)
    {
        try
        {
            using var k = Microsoft.Win32.Registry.LocalMachine.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true);
            // 旧名称（1.0.1 及以前叫 OfflineVoiceInput）的开机启动项一律清掉
            if (k.GetValue(VoiceInput.Platform.StartupRegistration.LegacyValueName) != null) k.DeleteValue(VoiceInput.Platform.StartupRegistration.LegacyValueName, false);
            if (on) k.SetValue(VoiceInput.Platform.StartupRegistration.ValueName, $"\"{ExePath}\" --autostart");
            else if (k.GetValue(VoiceInput.Platform.StartupRegistration.ValueName) != null) k.DeleteValue(VoiceInput.Platform.StartupRegistration.ValueName, false);
            return 0;
        }
        catch { return 1; }
    }

    public static string Version =>
        ((System.Reflection.AssemblyInformationalVersionAttribute?)Attribute.GetCustomAttribute(
            typeof(Program).Assembly, typeof(System.Reflection.AssemblyInformationalVersionAttribute)))
            ?.InformationalVersion?.Split('+')[0]
        ?? typeof(Program).Assembly.GetName().Version?.ToString(3)
        ?? "1.8.0";

    public static string ExePath => Environment.ProcessPath ?? Path.Combine(AppPaths.ResolveDefaultAppDir(), "typeoffline.exe");
}
