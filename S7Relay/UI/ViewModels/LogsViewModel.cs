using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using S7Relay.Core;
using S7Relay.Core.Services;

namespace S7Relay.UI.ViewModels;

public sealed partial class LogsViewModel : ObservableObject
{
    private readonly GatewayHost _host;
    private bool _suppressAutoStartCallback;
    private long _lastLogSequence = -1;
    private string _lastAppliedFilter = string.Empty;

    [ObservableProperty] private string _selectedLevelFilter = "全部";
    [ObservableProperty] private bool _minimizeToTrayOnClose;
    [ObservableProperty] private bool _launchOnWindowsStartup;
    [ObservableProperty] private bool _autoStartOnLaunch;
    [ObservableProperty] private string _settingsNotice = string.Empty;

    public string[] LevelFilters { get; } = ["全部", "信息", "警告", "错误"];
    public ObservableCollection<LogEntry> Entries { get; } = new();

    public LogsViewModel(GatewayHost host)
    {
        _host = host;
        _minimizeToTrayOnClose = host.Config.MinimizeToTrayOnClose;
        _launchOnWindowsStartup = AutoStartService.IsEnabled();
        _autoStartOnLaunch = host.Config.AutoStartOnLaunch;
    }

    partial void OnSelectedLevelFilterChanged(string value) => RefreshLogs();

    partial void OnMinimizeToTrayOnCloseChanged(bool value)
    {
        _host.Config.MinimizeToTrayOnClose = value;
        _host.SaveConfig();
    }

    partial void OnAutoStartOnLaunchChanged(bool value)
    {
        _host.Config.AutoStartOnLaunch = value;
        _host.SaveConfig();
    }

    partial void OnLaunchOnWindowsStartupChanged(bool value)
    {
        if (_suppressAutoStartCallback) return;

        if (AutoStartService.SetEnabled(value, out var error))
        {
            _host.Config.LaunchOnWindowsStartup = value;
            _host.SaveConfig();
            SettingsNotice = value ? "已开启开机自启（启动后自动最小化到托盘）" : "已关闭开机自启";
        }
        else
        {
            SettingsNotice = error ?? "设置开机自启失败";
            _suppressAutoStartCallback = true;
            try
            {
                LaunchOnWindowsStartup = !value;
            }
            finally
            {
                _suppressAutoStartCallback = false;
            }
        }
    }

    public void RefreshLogs()
    {
        long currentSeq = _host.Logger.Sequence;
        if (currentSeq == _lastLogSequence && string.Equals(_lastAppliedFilter, SelectedLevelFilter, StringComparison.Ordinal))
        {
            return;
        }
        _lastLogSequence = currentSeq;
        _lastAppliedFilter = SelectedLevelFilter;

        var all = _host.Logger.GetRecentLogs();
        var filtered = SelectedLevelFilter switch
        {
            "信息" => all.Where(l => l.Level == AppLogLevel.Info).ToList(),
            "警告" => all.Where(l => l.Level == AppLogLevel.Warning).ToList(),
            "错误" => all.Where(l => l.Level == AppLogLevel.Error).ToList(),
            _ => all.ToList()
        };

        Entries.Clear();
        foreach (var entry in filtered)
        {
            Entries.Add(entry);
        }
    }

    [RelayCommand]
    private void ClearLogs()
    {
        _host.Logger.ClearMemoryLogs();
        Entries.Clear();
    }

    public int ExportLogsToFile(string filePath)
    {
        var list = Entries.ToList();
        bool isCsv = Path.GetExtension(filePath).Equals(".csv", StringComparison.OrdinalIgnoreCase);

        var sb = new StringBuilder();
        if (isCsv)
        {
            sb.AppendLine("时间,级别,来源,内容");
            foreach (var e in list)
            {
                string msg = e.Message.Replace("\"", "\"\"");
                string src = e.Source.Replace("\"", "\"\"");
                sb.AppendLine($"\"{e.Timestamp:yyyy-MM-dd HH:mm:ss.fff}\",\"{e.LevelText}\",\"{src}\",\"{msg}\"");
            }
        }
        else
        {
            foreach (var e in list)
            {
                sb.AppendLine($"{e.Timestamp:yyyy-MM-dd HH:mm:ss.fff} [{e.LevelText}] [{e.Source}] {e.Message}");
            }
        }

        // Write UTF-8 with BOM so Excel displays Chinese cleanly
        File.WriteAllText(filePath, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        SettingsNotice = $"已导出 {list.Count} 条日志至：{filePath}";
        return list.Count;
    }

    [RelayCommand]
    private void OpenLogFolder()
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = _host.Logger.LogDirectory,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            SettingsNotice = $"无法打开日志目录：{ex.Message}";
        }
    }
}
