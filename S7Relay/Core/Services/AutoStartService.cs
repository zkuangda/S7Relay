using Microsoft.Win32;

namespace S7Relay.Core.Services;

/// <summary>
/// Windows 开机自启注册表管理（HKCU\Software\Microsoft\Windows\CurrentVersion\Run）。
/// </summary>
public static class AutoStartService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AppName = "S7Relay";

    public static bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            var value = key?.GetValue(AppName) as string;
            if (string.IsNullOrWhiteSpace(value)) return false;

            var currentExe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(currentExe)) return true;

            var registeredExe = ExtractExePath(value);
            return string.Equals(registeredExe, currentExe, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 若用户开启了开机自启但移动了单文件 exe 所在目录，启动时自动修正注册表路径。
    /// </summary>
    public static void SyncPathIfEnabled(bool configEnabled)
    {
        if (!configEnabled) return;
        if (!IsEnabled())
        {
            SetEnabled(true, out _);
        }
    }

    private static string ExtractExePath(string commandLine)
    {
        var trimmed = commandLine.Trim();
        if (trimmed.StartsWith('"'))
        {
            int closing = trimmed.IndexOf('"', 1);
            if (closing > 1) return trimmed[1..closing];
        }
        int space = trimmed.IndexOf(' ');
        return space > 0 ? trimmed[..space] : trimmed;
    }

    public static bool SetEnabled(bool enable, out string? error)
    {
        error = null;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true)
                ?? Registry.CurrentUser.CreateSubKey(RunKeyPath);

            if (enable)
            {
                var exePath = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(exePath))
                {
                    error = "无法获取当前程序路径";
                    return false;
                }
                key.SetValue(AppName, $"\"{exePath}\" --minimized");
            }
            else
            {
                key.DeleteValue(AppName, throwOnMissingValue: false);
            }

            return true;
        }
        catch (Exception ex)
        {
            error = $"设置开机自启失败：{ex.Message}";
            return false;
        }
    }
}
