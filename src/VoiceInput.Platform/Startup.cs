using Microsoft.Win32;
using VoiceInput.Core;

namespace VoiceInput.Platform;

/// <summary>FR-33 开机启动：写入当前用户的 Run 注册表项（不需要管理员权限）。</summary>
public static class StartupRegistration
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string ValueName = "typeoffline";
    /// <summary>1.0.1 及以前的名称，启动时清理。</summary>
    public const string LegacyValueName = "OfflineVoiceInput";

    public static void Apply(bool enable, string exePath)
    {
        try
        {
            using var k = Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
            if (k.GetValue(LegacyValueName) != null) k.DeleteValue(LegacyValueName, false);
            if (enable) k.SetValue(ValueName, $"\"{exePath}\" --autostart");
            else if (k.GetValue(ValueName) != null) k.DeleteValue(ValueName, false);
        }
        catch (Exception e) { Log.Warn($"设置开机启动失败: {e.GetType().Name}"); }
    }

    public static bool IsEnabled()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey);
            return k?.GetValue(ValueName) != null;
        }
        catch { return false; }
    }
}
