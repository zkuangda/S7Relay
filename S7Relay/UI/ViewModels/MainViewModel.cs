using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using S7Relay.Core;
using S7Relay.Core.Models;
using S7Relay.UI.Converters;
using Wpf.Ui.Appearance;

namespace S7Relay.UI.ViewModels;

public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly GatewayHost _host;
    private readonly DispatcherTimer _uiTimer;

    public MonitorViewModel MonitorVm { get; }
    public DevicesAndTagsViewModel DevicesVm { get; }
    public ForwardingViewModel ForwardingVm { get; }
    public LogsViewModel LogsVm { get; }

    [ObservableProperty] private int _selectedNavIndex;
    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _masterButtonText = "启动服务";
    [ObservableProperty] private string _plcSummaryText = "PLC 未运行 (0/0)";
    [ObservableProperty] private StatusPillLevel _plcPillLevel = StatusPillLevel.Idle;
    [ObservableProperty] private string _forwarderSummaryText = "转发服务未运行";
    [ObservableProperty] private StatusPillLevel _forwarderPillLevel = StatusPillLevel.Idle;
    [ObservableProperty] private string _uptimeText = "00:00:00";
    [ObservableProperty] private bool _isDarkTheme;

    public MainViewModel(GatewayHost host)
    {
        _host = host;
        MonitorVm = new MonitorViewModel(host);
        DevicesVm = new DevicesAndTagsViewModel(host);
        ForwardingVm = new ForwardingViewModel(host);
        LogsVm = new LogsViewModel(host);

        _isDarkTheme = host.Config.IsDarkTheme;

        _uiTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(Math.Clamp(host.Config.UiRefreshIntervalMs, 200, 2000))
        };
        _uiTimer.Tick += (_, _) => OnUiTick();
        _uiTimer.Start();

        OnUiTick();
    }

    partial void OnIsDarkThemeChanged(bool value)
    {
        _host.Config.IsDarkTheme = value;
        _host.SaveConfig();
        ApplicationThemeManager.Apply(value ? ApplicationTheme.Dark : ApplicationTheme.Light);
    }

    [RelayCommand]
    private async Task ToggleMasterServiceAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            if (_host.IsRunning)
            {
                await _host.StopAllAsync();
            }
            else
            {
                ForwardingVm.SaveSettingsToConfig();
                await _host.StartAllAsync();
            }
            SyncMasterState();
            OnUiTick();
        }
        catch (Exception ex)
        {
            _host.Logger.Error("系统", $"切换主服务状态失败：{ex.Message}", ex);
            SyncMasterState();
            OnUiTick();
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task AutoStartIfConfiguredAsync()
    {
        if (_host.Config.AutoStartOnLaunch && !_host.IsRunning)
        {
            await ToggleMasterServiceAsync();
        }
    }

    private void SyncMasterState()
    {
        IsRunning = _host.IsRunning;
        MasterButtonText = IsRunning ? "停止服务" : "启动服务";
    }

    private void OnUiTick()
    {
        SyncMasterState();

        var (online, total) = _host.Acquisition.GetOnlineSummary();
        int configuredEnabled = _host.Config.Plcs.Count(p => p.IsEnabled);
        int effectiveTotal = _host.Acquisition.IsRunning ? total : configuredEnabled;
        if (!_host.Acquisition.IsRunning)
        {
            PlcSummaryText = $"PLC 未运行 (0/{effectiveTotal})";
            PlcPillLevel = StatusPillLevel.Idle;
        }
        else if (effectiveTotal == 0)
        {
            PlcSummaryText = "PLC 在线 (0/0)";
            PlcPillLevel = StatusPillLevel.Idle;
        }
        else if (online == effectiveTotal)
        {
            PlcSummaryText = $"PLC 在线 ({online}/{effectiveTotal})";
            PlcPillLevel = StatusPillLevel.Running;
        }
        else
        {
            PlcSummaryText = $"PLC 故障 ({online}/{effectiveTotal} 在线)";
            PlcPillLevel = StatusPillLevel.Error;
        }

        int runningFwd = _host.Forwarding.RunningCount;
        int errorFwd = _host.Forwarding.Forwarders.Count(f => f.Status == ForwarderStatus.Error);
        if (errorFwd > 0)
        {
            ForwarderSummaryText = runningFwd > 0
                ? $"转发服务异常 ({runningFwd} 运行 / {errorFwd} 故障)"
                : $"转发服务故障 ({errorFwd} 项异常)";
            ForwarderPillLevel = StatusPillLevel.Error;
        }
        else if (runningFwd > 0)
        {
            ForwarderSummaryText = $"转发服务运行中 ({runningFwd})";
            ForwarderPillLevel = StatusPillLevel.Running;
        }
        else
        {
            ForwarderSummaryText = "转发服务未运行";
            ForwarderPillLevel = StatusPillLevel.Idle;
        }

        if (_host.StartedAt is DateTime started)
        {
            var elapsed = DateTime.Now - started;
            UptimeText = $"{(int)elapsed.TotalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}";
        }
        else
        {
            UptimeText = "00:00:00";
        }

        // Refresh only what is visible (plus light status updates)
        switch (SelectedNavIndex)
        {
            case 0:
                MonitorVm.RefreshFromHub();
                break;
            case 1:
                DevicesVm.RefreshPlcStatuses();
                break;
            case 2:
                ForwardingVm.RefreshStatuses();
                break;
            case 3:
                LogsVm.RefreshLogs();
                break;
        }
    }

    public void SetUiRefreshActive(bool active)
    {
        if (active)
        {
            if (!_uiTimer.IsEnabled)
            {
                _uiTimer.Start();
            }
            OnUiTick();
        }
        else
        {
            if (_uiTimer.IsEnabled)
            {
                _uiTimer.Stop();
            }
        }
    }

    public void Dispose()
    {
        _uiTimer.Stop();
    }
}
