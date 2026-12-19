using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using VoiceInput.App;
using VoiceInput.Core;

namespace VerifyUi;

/// <summary>
/// 离线无头 WPF 设置中心 4 页渲染截图验证器：
/// 使用独立临时数据目录实例化 SettingsWindow（不启动模型/热键/托盘），
/// 在屏外渲染并导出 4 个标签页高清 PNG 到指定目录，供自动化验收与视觉自证。
/// </summary>
internal static class Program
{
    private static readonly (int Index, string FileName)[] Tabs =
    {
        (0, "settings_tab0_voice.png"),
        (1, "settings_tab1_lexicon.png"),
        (2, "settings_tab2_advanced.png"),
        (3, "settings_tab3_about.png"),
    };

    [STAThread]
    private static int Main(string[] args)
    {
        string outDir = args.Length > 0 && !string.IsNullOrWhiteSpace(args[0])
            ? Path.GetFullPath(args[0])
            : Path.GetFullPath(Path.Combine("artifacts", "verify"));
        Directory.CreateDirectory(outDir);

        string tempData = Path.Combine(Path.GetTempPath(), $"typeoffline_verify_ui_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempData);
        int exitCode = 0;

        try
        {
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var paths = new AppPaths(AppContext.BaseDirectory, tempData);
            using var controller = new AppController(app, paths, autostart: false);

            var win = new SettingsWindow(controller, initialTab: 0)
            {
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -20000,
                Top = -20000,
                ShowActivated = false,
                ShowInTaskbar = false,
            };

            win.Show();
            FlushDispatcher();

            foreach (var (index, fileName) in Tabs)
            {
                win.SelectTab(index);
                FlushDispatcher();
                win.UpdateLayout();
                FlushDispatcher();

                int width = Math.Max(1, (int)Math.Ceiling(win.ActualWidth));
                int height = Math.Max(1, (int)Math.Ceiling(win.ActualHeight));
                var rtb = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
                rtb.Render(win);

                var outPath = Path.Combine(outDir, fileName);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(rtb));
                using (var fs = File.Create(outPath))
                    encoder.Save(fs);

                var len = new FileInfo(outPath).Length;
                Console.WriteLine($"[VerifyUi] {fileName} ({width}x{height}, {len} bytes)");
                if (width < 700 || height < 500 || len < 8192)
                {
                    Console.Error.WriteLine($"[VerifyUi] FAIL: {fileName} 尺寸或大小异常 ({width}x{height}, {len} bytes)");
                    exitCode = 2;
                }
            }

            win.Close();
            app.Shutdown();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[VerifyUi] ERROR: {ex.GetType().Name}: {ex.Message}");
            exitCode = 1;
        }
        finally
        {
            try { if (Directory.Exists(tempData)) Directory.Delete(tempData, recursive: true); }
            catch (IOException) { /* 临时目录清理失败不影响验证结果 */ }
            catch (UnauthorizedAccessException) { /* 临时目录清理失败不影响验证结果 */ }
        }

        return exitCode;
    }

    private static void FlushDispatcher()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(
            DispatcherPriority.ApplicationIdle,
            new DispatcherOperationCallback(_ => { frame.Continue = false; return null; }),
            null);
        Dispatcher.PushFrame(frame);
    }
}
