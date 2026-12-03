using Microsoft.Win32;

namespace BatteryDock.Services;

internal static class StartupService
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "Xingmai";
    private const string LegacyValueName = "BatteryDock";

    public static string ExecutablePath
    {
        get
        {
            var processPath = Environment.ProcessPath;
            return string.IsNullOrWhiteSpace(processPath)
                ? Path.Combine(AppContext.BaseDirectory, "Xingmai.exe")
                : processPath;
        }
    }

    private static string DesiredCommand => $"\"{ExecutablePath}\" --tray";

    /// <summary>
    /// 1.1.7 renamed the app. If the old BatteryDock Run value exists, remove
    /// it and recreate the entry with the current executable so users keep
    /// auto-start after the rename.
    /// </summary>
    public static void MigrateLegacy()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, true);
            if (key?.GetValue(LegacyValueName) is not string legacy ||
                string.IsNullOrWhiteSpace(legacy))
            {
                return;
            }

            key.DeleteValue(LegacyValueName, false);
            if (key.GetValue(ValueName) is not string)
            {
                key.SetValue(ValueName, DesiredCommand, RegistryValueKind.String);
            }
        }
        catch (Exception ex)
        {
            Logger.Error("迁移开机启动", ex);
        }
    }

    public static bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, false);
            var command = key?.GetValue(ValueName) as string;
            return string.Equals(command, DesiredCommand, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            Logger.Error("读取开机启动设置", ex);
            return false;
        }
    }

    public static bool SetEnabled(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey, true);
            if (enabled)
            {
                key.SetValue(ValueName, DesiredCommand, RegistryValueKind.String);
            }
            else
            {
                key.DeleteValue(ValueName, false);
            }
            return true;
        }
        catch (Exception ex)
        {
            Logger.Error("修改开机启动设置", ex);
            return false;
        }
    }
}
