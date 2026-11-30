using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using S7Relay.Core;
using S7Relay.Core.Models;
using S7Relay.Forwarding;

namespace S7Relay.UI.ViewModels;

public sealed partial class ForwardingViewModel : ObservableObject
{
    private readonly GatewayHost _host;
    private bool _suppressToggleCallback;

    // Modbus TCP
    [ObservableProperty] private bool _modbusEnabled;
    [ObservableProperty] private int _modbusPort;
    [ObservableProperty] private ModbusByteOrder _modbusByteOrder;
    [ObservableProperty] private int _modbusRefreshMs;
    [ObservableProperty] private bool _modbusClearOnDisconnect;
    [ObservableProperty] private ForwarderStatus _modbusStatus;
    [ObservableProperty] private string _modbusStatusText = "已停止";
    [ObservableProperty] private string _modbusMessage = "已停止";

    // HTTP API
    [ObservableProperty] private bool _httpEnabled;
    [ObservableProperty] private int _httpPort;
    [ObservableProperty] private ForwarderStatus _httpStatus;
    [ObservableProperty] private string _httpStatusText = "已停止";
    [ObservableProperty] private string _httpMessage = "已停止";
    public string HttpEndpointPreview => $"http://localhost:{HttpPort}/api/tags";

    // MySQL
    [ObservableProperty] private bool _mysqlEnabled;
    [ObservableProperty] private string _mysqlHost = "127.0.0.1";
    [ObservableProperty] private int _mysqlPort = 3306;
    [ObservableProperty] private string _mysqlDatabase = "s7relay";
    [ObservableProperty] private string _mysqlUsername = "root";
    [ObservableProperty] private string _mysqlPassword = string.Empty;
    [ObservableProperty] private string _mysqlTableName = "plc_realtime_data";
    [ObservableProperty] private int _mysqlSyncIntervalMs = 1000;
    [ObservableProperty] private ForwarderStatus _mysqlStatus;
    [ObservableProperty] private string _mysqlStatusText = "已停止";
    [ObservableProperty] private string _mysqlMessage = "已停止";
    [ObservableProperty] private bool _isTestingMySql;

    // OPC UA Server
    [ObservableProperty] private bool _opcUaEnabled;
    [ObservableProperty] private int _opcUaPort = 4841;
    [ObservableProperty] private string _opcUaEndpointPath = "S7Relay";
    [ObservableProperty] private bool _opcUaAllowAnonymous = true;
    [ObservableProperty] private int _opcUaRefreshMs = 500;
    [ObservableProperty] private ForwarderStatus _opcUaStatus;
    [ObservableProperty] private string _opcUaStatusText = "已停止";
    [ObservableProperty] private string _opcUaMessage = "已停止";
    public string OpcUaEndpointPreview => $"opc.tcp://{Opc.Ua.Utils.GetHostName()}:{OpcUaPort}/{(string.IsNullOrWhiteSpace(OpcUaEndpointPath) ? "S7Relay" : OpcUaEndpointPath.Trim().Trim('/'))}";

    [ObservableProperty] private string _feedbackMessage = string.Empty;

    public Array ByteOrderOptions => Enum.GetValues(typeof(ModbusByteOrder));

    public ForwardingViewModel(GatewayHost host)
    {
        _host = host;
        LoadFromConfig();
    }

    private void LoadFromConfig()
    {
        _suppressToggleCallback = true;
        try
        {
            var m = _host.Config.ModbusTcp;
            ModbusEnabled = m.IsEnabled;
            ModbusPort = m.Port;
            ModbusByteOrder = m.ByteOrder;
            ModbusRefreshMs = m.RefreshIntervalMs;
            ModbusClearOnDisconnect = m.ClearRegistersOnDisconnect;

            var h = _host.Config.HttpApi;
            HttpEnabled = h.IsEnabled;
            HttpPort = h.Port;

            var db = _host.Config.MySql;
            MysqlEnabled = db.IsEnabled;
            MysqlHost = db.Host;
            MysqlPort = db.Port;
            MysqlDatabase = db.Database;
            MysqlUsername = db.Username;
            MysqlPassword = db.Password;
            MysqlTableName = db.TableName;
            MysqlSyncIntervalMs = db.SyncIntervalMs;

            var opc = _host.Config.OpcUa;
            OpcUaEnabled = opc.IsEnabled;
            OpcUaPort = opc.Port;
            OpcUaEndpointPath = opc.EndpointPath;
            OpcUaAllowAnonymous = opc.AllowAnonymous;
            OpcUaRefreshMs = opc.RefreshIntervalMs;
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
        m.Port = Math.Clamp(ModbusPort, 1, 65535);
        m.ByteOrder = ModbusByteOrder;
        m.RefreshIntervalMs = Math.Clamp(ModbusRefreshMs, 50, 5000);
        m.ClearRegistersOnDisconnect = ModbusClearOnDisconnect;

        var h = _host.Config.HttpApi;
        h.IsEnabled = HttpEnabled;
        h.Port = Math.Clamp(HttpPort, 1, 65535);

        var db = _host.Config.MySql;
        db.IsEnabled = MysqlEnabled;
        db.Host = MysqlHost?.Trim() ?? "127.0.0.1";
        db.Port = Math.Clamp(MysqlPort, 1, 65535);
        db.Database = MysqlDatabase?.Trim() ?? "s7relay";
        db.Username = MysqlUsername?.Trim() ?? "root";
        db.Password = MysqlPassword ?? string.Empty;
        db.TableName = MySqlForwarder.SanitizeTableName(MysqlTableName);
        db.SyncIntervalMs = Math.Clamp(MysqlSyncIntervalMs, 200, 60000);

        var opc = _host.Config.OpcUa;
        opc.IsEnabled = OpcUaEnabled;
        opc.Port = Math.Clamp(OpcUaPort, 1, 65535);
        opc.EndpointPath = string.IsNullOrWhiteSpace(OpcUaEndpointPath) ? "S7Relay" : OpcUaEndpointPath.Trim().Trim('/');
        opc.AllowAnonymous = OpcUaAllowAnonymous;
        opc.RefreshIntervalMs = Math.Clamp(OpcUaRefreshMs, 100, 10000);

        _host.SaveConfig();
    }

    partial void OnHttpPortChanged(int value) => OnPropertyChanged(nameof(HttpEndpointPreview));
    partial void OnOpcUaPortChanged(int value) => OnPropertyChanged(nameof(OpcUaEndpointPreview));
    partial void OnOpcUaEndpointPathChanged(string value) => OnPropertyChanged(nameof(OpcUaEndpointPreview));

    partial void OnModbusEnabledChanged(bool value)
    {
        if (_suppressToggleCallback) return;
        _ = ToggleForwarderAsync(_host.ModbusForwarder, value);
    }

    partial void OnHttpEnabledChanged(bool value)
    {
        if (_suppressToggleCallback) return;
        _ = ToggleForwarderAsync(_host.HttpForwarder, value);
    }

    partial void OnMysqlEnabledChanged(bool value)
    {
        if (_suppressToggleCallback) return;
        _ = ToggleForwarderAsync(_host.MySqlForwarder, value);
    }

    partial void OnOpcUaEnabledChanged(bool value)
    {
        if (_suppressToggleCallback) return;
        _ = ToggleForwarderAsync(_host.OpcUaForwarder, value);
    }

    private async Task ToggleForwarderAsync(IForwarder forwarder, bool enable)
    {
        SaveSettingsToConfig();
        if (enable)
        {
            await forwarder.StartAsync();
        }
        else
        {
            await forwarder.StopAsync();
        }
        RefreshStatuses();
    }

    [RelayCommand]
    private async Task SaveAndApplyAsync()
    {
        SaveSettingsToConfig();
        // Restart enabled forwarders that are currently Running OR in Error state (e.g. after fixing a port conflict)
        foreach (var f in _host.Forwarding.Forwarders)
        {
            if (f.IsEnabled && f.Status is ForwarderStatus.Running or ForwarderStatus.Error)
            {
                await f.StopAsync();
                await f.StartAsync();
            }
        }
        RefreshStatuses();
        FeedbackMessage = "转发服务配置已保存并应用。";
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
