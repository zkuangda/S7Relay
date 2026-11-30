namespace S7Relay.Core.Models;

public class ModbusTcpConfig
{
    public bool IsEnabled { get; set; } = false;
    public int Port { get; set; } = 502;
    public ModbusByteOrder ByteOrder { get; set; } = ModbusByteOrder.ABCD;
    public byte UnitId { get; set; } = 1;
    public int RefreshIntervalMs { get; set; } = 200;
    public bool ClearRegistersOnDisconnect { get; set; } = false;
}

public class HttpApiConfig
{
    public bool IsEnabled { get; set; } = true;
    public int Port { get; set; } = 8080;
    public string ListenAddress { get; set; } = "0.0.0.0";
}

public class MySqlConfig
{
    public bool IsEnabled { get; set; } = false;
    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 3306;
    public string Database { get; set; } = "s7relay";
    public string Username { get; set; } = "root";
    public string Password { get; set; } = string.Empty;
    public string TableName { get; set; } = "plc_realtime_data";
    public int SyncIntervalMs { get; set; } = 1000;

    public string BuildConnectionString()
    {
        var builder = new MySqlConnector.MySqlConnectionStringBuilder
        {
            Server = Host,
            Port = (uint)Math.Clamp(Port, 1, 65535),
            Database = Database,
            UserID = Username,
            Password = Password,
            ConnectionTimeout = 5,
            DefaultCommandTimeout = 10,
            CharacterSet = "utf8mb4"
        };
        return builder.ConnectionString;
    }
}

public class OpcUaConfig
{
    public bool IsEnabled { get; set; } = false;
    public int Port { get; set; } = 4841;
    public string EndpointPath { get; set; } = "S7Relay";
    public bool AllowAnonymous { get; set; } = true;
    public int RefreshIntervalMs { get; set; } = 500;
}

public class AppConfig
{
    public List<PlcConfig> Plcs { get; set; } = new();
    public List<TagConfig> Tags { get; set; } = new();
    public ModbusTcpConfig ModbusTcp { get; set; } = new();
    public HttpApiConfig HttpApi { get; set; } = new();
    public MySqlConfig MySql { get; set; } = new();
    public OpcUaConfig OpcUa { get; set; } = new();
    public int UiRefreshIntervalMs { get; set; } = 500;
    public bool AutoStartOnLaunch { get; set; } = false;
    public bool MinimizeToTrayOnClose { get; set; } = true;
    public bool LaunchOnWindowsStartup { get; set; } = false;
    public bool IsDarkTheme { get; set; } = true;
}
