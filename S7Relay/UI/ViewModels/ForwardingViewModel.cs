using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using S7Relay.Core;
using S7Relay.Core.Models;
using S7Relay.Forwarding;

namespace S7Relay.UI.ViewModels;

public sealed partial class ForwardingViewModel : ObservableObject
{
    private readonly GatewayHost _host;
    private readonly Dictionary<IForwarder, SemaphoreSlim> _toggleLocks = new();
    private bool _suppressToggleCallback;

    // Modbus TCP
    [ObservableProperty] private bool _modbusEnabled;
    [ObservableProperty] private string _modbusPortText = "502";
    [ObservableProperty] private ModbusByteOrder _modbusByteOrder;
    [ObservableProperty] private string _modbusRefreshMsText = "200";
    [ObservableProperty] private bool _modbusClearOnDisconnect;
    [ObservableProperty] private ForwarderStatus _modbusStatus;
    [ObservableProperty] private string _modbusStatusText = "已停止";
    [ObservableProperty] private string _modbusMessage = "已停止";

    // HTTP API
    [ObservableProperty] private bool _httpEnabled;
    [ObservableProperty] private string _httpPortText = "8080";
    [ObservableProperty] private ForwarderStatus _httpStatus;
    [ObservableProperty] private string _httpStatusText = "已停止";
    [ObservableProperty] private string _httpMessage = "已停止";
    public string HttpEndpointPreview => $"http://localhost:{ParseClampedInt(HttpPortText, _host.Config.HttpApi.Port, 1, 65535)}/api/tags";

    // MySQL
    [ObservableProperty] private bool _mysqlEnabled;
    [ObservableProperty] private string _mysqlHost = "127.0.0.1";
    [ObservableProperty] private string _mysqlPortText = "3306";
    [ObservableProperty] private string _mysqlDatabase = "s7relay";
    [ObservableProperty] private string _mysqlUsername = "root";
    [ObservableProperty] private string _mysqlPassword = string.Empty;
    [ObservableProperty] private string _mysqlTableName = "plc_realtime_data";
    [ObservableProperty] private string _mysqlSyncIntervalMsText = "1000";
    [ObservableProperty] private ForwarderStatus _mysqlStatus;
    [ObservableProperty] private string _mysqlStatusText = "已停止";
    [ObservableProperty] private string _mysqlMessage = "已停止";
    [ObservableProperty] private bool _isTestingMySql;

    // OPC UA Server
    [ObservableProperty] private bool _opcUaEnabled;
    [ObservableProperty] private string _opcUaPortText = "4841";
    [ObservableProperty] private string _opcUaEndpointPath = "S7Relay";
    [ObservableProperty] private bool _opcUaAllowAnonymous = true;
    [ObservableProperty] private string _opcUaRefreshMsText = "500";
    [ObservableProperty] private ForwarderStatus _opcUaStatus;
    [ObservableProperty] private string _opcUaStatusText = "已停止";
    [ObservableProperty] private string _opcUaMessage = "已停止";
    public string OpcUaEndpointPreview => $"opc.tcp://{Opc.Ua.Utils.GetHostName()}:{ParseClampedInt(OpcUaPortText, _host.Config.OpcUa.Port, 1, 65535)}/{(string.IsNullOrWhiteSpace(OpcUaEndpointPath) ? "S7Relay" : OpcUaEndpointPath.Trim().Trim('/'))}";

    [ObservableProperty] private string _feedbackMessage = string.Empty;

    public Array ByteOrderOptions => Enum.GetValues(typeof(ModbusByteOrder));

    public ForwardingViewModel(GatewayHost host)
    {
        _host = host;
        LoadFromConfig();
    }

    private static int ParseClampedInt(string? text, int fallback, int min, int max) =>
        int.TryParse(text?.Trim(), out int parsed) ? Math.Clamp(parsed, min, max) : Math.Clamp(fallback, min, max);

    private void LoadFromConfig()
    {
        _suppressToggleCallback = true;
        try
        {
            var m = _host.Config.ModbusTcp;
            ModbusEnabled = m.IsEnabled;
            ModbusPortText = m.Port.ToString();
            ModbusByteOrder = m.ByteOrder;
            ModbusRefreshMsText = m.RefreshIntervalMs.ToString();
            ModbusClearOnDisconnect = m.ClearRegistersOnDisconnect;

            var h = _host.Config.HttpApi;
            HttpEnabled = h.IsEnabled;
            HttpPortText = h.Port.ToString();

            var db = _host.Config.MySql;
            MysqlEnabled = db.IsEnabled;
            MysqlHost = db.Host;
            MysqlPortText = db.Port.ToString();
            MysqlDatabase = db.Database;
            MysqlUsername = db.Username;
            MysqlPassword = db.Password;
            MysqlTableName = db.TableName;
            MysqlSyncIntervalMsText = db.SyncIntervalMs.ToString();

            var opc = _host.Config.OpcUa;
            OpcUaEnabled = opc.IsEnabled;
            OpcUaPortText = opc.Port.ToString();
            OpcUaEndpointPath = opc.EndpointPath;
            OpcUaAllowAnonymous = opc.AllowAnonymous;
            OpcUaRefreshMsText = opc.RefreshIntervalMs.ToString();
        }
        finally
        {
            _suppressToggleCallback = false;
        }
    }

    public void SaveSettingsToConfig()
    {
        var m = _host.Config.ModbusTcp;
        m.IsEnabled = ModbusEnabled;
        m.Port = ParseClampedInt(ModbusPortText, m.Port, 1, 65535);
        m.ByteOrder = ModbusByteOrder;
        m.RefreshIntervalMs = ParseClampedInt(ModbusRefreshMsText, m.RefreshIntervalMs, 50, 5000);
        m.ClearRegistersOnDisconnect = ModbusClearOnDisconnect;
        ModbusPortText = m.Port.ToString();
        ModbusRefreshMsText = m.RefreshIntervalMs.ToString();

        var h = _host.Config.HttpApi;
        h.IsEnabled = HttpEnabled;
        h.Port = ParseClampedInt(HttpPortText, h.Port, 1, 65535);
        HttpPortText = h.Port.ToString();

        var db = _host.Config.MySql;
        db.IsEnabled = MysqlEnabled;
        db.Host = string.IsNullOrWhiteSpace(MysqlHost) ? "127.0.0.1" : MysqlHost.Trim();
        db.Port = ParseClampedInt(MysqlPortText, db.Port, 1, 65535);
        db.Database = string.IsNullOrWhiteSpace(MysqlDatabase) ? "s7relay" : MysqlDatabase.Trim();
        db.Username = string.IsNullOrWhiteSpace(MysqlUsername) ? "root" : MysqlUsername.Trim();
        db.Password = MysqlPassword ?? string.Empty;
        db.TableName = MySqlForwarder.SanitizeTableName(MysqlTableName);
        db.SyncIntervalMs = ParseClampedInt(MysqlSyncIntervalMsText, db.SyncIntervalMs, 200, 60000);
        MysqlHost = db.Host;
        MysqlPortText = db.Port.ToString();
        MysqlDatabase = db.Database;
        MysqlUsername = db.Username;
        MysqlTableName = db.TableName;
        MysqlSyncIntervalMsText = db.SyncIntervalMs.ToString();

        var opc = _host.Config.OpcUa;
        opc.IsEnabled = OpcUaEnabled;
        opc.Port = ParseClampedInt(OpcUaPortText, opc.Port, 1, 65535);
        opc.EndpointPath = string.IsNullOrWhiteSpace(OpcUaEndpointPath) ? "S7Relay" : OpcUaEndpointPath.Trim().Trim('/');
        opc.AllowAnonymous = OpcUaAllowAnonymous;
        opc.RefreshIntervalMs = ParseClampedInt(OpcUaRefreshMsText, opc.RefreshIntervalMs, 100, 10000);
        OpcUaPortText = opc.Port.ToString();
        OpcUaEndpointPath = opc.EndpointPath;
        OpcUaRefreshMsText = opc.RefreshIntervalMs.ToString();

        _host.SaveConfig();
    }

    partial void OnHttpPortTextChanged(string value) => OnPropertyChanged(nameof(HttpEndpointPreview));
    partial void OnOpcUaPortTextChanged(string value) => OnPropertyChanged(nameof(OpcUaEndpointPreview));
    partial void OnOpcUaEndpointPathChanged(string value) => OnPropertyChanged(nameof(OpcUaEndpointPreview));

    partial void OnModbusEnabledChanged(bool value)
    {
        if (_suppressToggleCallback) return;
        _ = ToggleForwarderAsync(_host.ModbusForwarder, () => ModbusEnabled);
    }

    partial void OnHttpEnabledChanged(bool value)
    {
        if (_suppressToggleCallback) return;
        _ = ToggleForwarderAsync(_host.HttpForwarder, () => HttpEnabled);
    }

    partial void OnMysqlEnabledChanged(bool value)
    {
        if (_suppressToggleCallback) return;
        _ = ToggleForwarderAsync(_host.MySqlForwarder, () => MysqlEnabled);
    }

    partial void OnOpcUaEnabledChanged(bool value)
    {
        if (_suppressToggleCallback) return;
        _ = ToggleForwarderAsync(_host.OpcUaForwarder, () => OpcUaEnabled);
    }

    private SemaphoreSlim GetToggleLock(IForwarder forwarder)
    {
        if (!_toggleLocks.TryGetValue(forwarder, out var sem))
        {
            sem = new SemaphoreSlim(1, 1);
            _toggleLocks[forwarder] = sem;
        }
        return sem;
    }

    private async Task ToggleForwarderAsync(IForwarder forwarder, Func<bool> getDesiredState)
    {
        var sem = GetToggleLock(forwarder);
        await sem.WaitAsync();
        try
        {
            SaveSettingsToConfig();
            if (getDesiredState())
            {
                await forwarder.StartAsync();
            }
            else
            {
                await forwarder.StopAsync();
            }
            RefreshStatuses();
        }
        catch (Exception ex)
        {
            FeedbackMessage = $"切换 {forwarder.Name} 状态失败：{ex.Message}";
            _host.Logger.Error(forwarder.Name, FeedbackMessage, ex);
        }
        finally
        {
            sem.Release();
        }
    }

    [RelayCommand]
    private async Task SaveAndApplyAsync()
    {
        try
        {
            SaveSettingsToConfig();
            // Restart enabled forwarders that are currently Running OR in Error state (e.g. after fixing a port conflict)
            foreach (var f in _host.Forwarding.Forwarders)
            {
                var sem = GetToggleLock(f);
                await sem.WaitAsync();
                try
                {
                    if (f.IsEnabled && f.Status is ForwarderStatus.Running or ForwarderStatus.Error)
                    {
                        await f.StopAsync();
                        await f.StartAsync();
                    }
                }
                finally
                {
                    sem.Release();
                }
            }
            RefreshStatuses();
            FeedbackMessage = "转发服务配置已保存并应用。";
        }
        catch (Exception ex)
        {
            FeedbackMessage = $"保存或应用转发配置失败：{ex.Message}";
            _host.Logger.Error("转发服务", FeedbackMessage, ex);
        }
    }

    [RelayCommand]
    private async Task TestMySqlAsync()
    {
        if (IsTestingMySql) return;
        IsTestingMySql = true;
        SaveSettingsToConfig();
        FeedbackMessage = "正在测试 MySQL 连接...";
        try
        {
            var (success, message) = await MySqlForwarder.TestConnectionAsync(_host.Config.MySql);
            FeedbackMessage = message;
            if (success) _host.Logger.Info("MySQL 测试", message);
            else _host.Logger.Warn("MySQL 测试", message);
        }
        finally
        {
            IsTestingMySql = false;
        }
    }

    public void RefreshStatuses()
    {
        ModbusStatus = _host.ModbusForwarder.Status;
        ModbusStatusText = ModbusStatus.ToChineseText();
        ModbusMessage = _host.ModbusForwarder.StatusMessage;

        HttpStatus = _host.HttpForwarder.Status;
        HttpStatusText = HttpStatus.ToChineseText();
        HttpMessage = _host.HttpForwarder.StatusMessage;

        MysqlStatus = _host.MySqlForwarder.Status;
        MysqlStatusText = MysqlStatus.ToChineseText();
        MysqlMessage = _host.MySqlForwarder.StatusMessage;

        OpcUaStatus = _host.OpcUaForwarder.Status;
        OpcUaStatusText = OpcUaStatus.ToChineseText();
        OpcUaMessage = _host.OpcUaForwarder.StatusMessage;
    }
}
