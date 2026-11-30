using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using S7Relay.Core.Models;

namespace S7Relay.Core;

public sealed class ConfigManager
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly object _fileLock = new();
    public string ConfigPath { get; }

    public ConfigManager(string? configPath = null)
    {
        ConfigPath = string.IsNullOrWhiteSpace(configPath)
            ? Path.Combine(AppContext.BaseDirectory, "config.json")
            : configPath;
    }

    public AppConfig Load()
    {
        lock (_fileLock)
        {
            if (!File.Exists(ConfigPath))
            {
                var defaultConfig = CreateDefaultConfig();
                Save(defaultConfig);
                return defaultConfig;
            }

            try
            {
                var json = File.ReadAllText(ConfigPath);
                var config = JsonSerializer.Deserialize<AppConfig>(json, JsonOptions);
                if (config is null) return CreateDefaultConfig();
                config.MySql.Password = Services.SecretProtector.Unprotect(config.MySql.Password);
                foreach (var plc in config.Plcs)
                {
                    plc.PlcPassword = Services.SecretProtector.Unprotect(plc.PlcPassword);
                    plc.Protocol = plc.Model.NormalizeProtocol(plc.Protocol);
                }
                return config;
            }
            catch
            {
                // Backup corrupted config and return fresh defaults
                try
                {
                    var backup = $"{ConfigPath}.bak.{DateTime.Now:yyyyMMddHHmmss}";
                    File.Copy(ConfigPath, backup, true);
                }
                catch
                {
                    // ignore backup error
                }
                return CreateDefaultConfig();
            }
        }
    }

    public void Save(AppConfig config)
    {
        lock (_fileLock)
        {
            var dir = Path.GetDirectoryName(ConfigPath);
            if (!string.IsNullOrWhiteSpace(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var plainMySqlPwd = config.MySql.Password;
            var plainPlcPwds = config.Plcs.Select(p => p.PlcPassword).ToList();
            try
            {
                config.MySql.Password = Services.SecretProtector.Protect(plainMySqlPwd);
                for (int i = 0; i < config.Plcs.Count; i++)
                {
                    config.Plcs[i].PlcPassword = Services.SecretProtector.Protect(plainPlcPwds[i]);
                }

                var json = JsonSerializer.Serialize(config, JsonOptions);
                var tempPath = ConfigPath + ".tmp";
                File.WriteAllText(tempPath, json);
                File.Move(tempPath, ConfigPath, overwrite: true);
            }
            finally
            {
                config.MySql.Password = plainMySqlPwd;
                for (int i = 0; i < config.Plcs.Count && i < plainPlcPwds.Count; i++)
                {
                    config.Plcs[i].PlcPassword = plainPlcPwds[i];
                }
            }
        }
    }

    public static AppConfig CreateDefaultConfig()
    {
        return new AppConfig
        {
            Plcs = new List<PlcConfig>
            {
                new()
                {
                    Name = "PLC_1",
                    IpAddress = "192.168.0.1",
                    Model = PlcModel.S71200,
                    Rack = 0,
                    Slot = 1,
                    PollIntervalMs = 500,
                    ReadTimeoutMs = 3000,
                    IsEnabled = true
                }
            },
            Tags = new List<TagConfig>(),
            HttpApi = new HttpApiConfig { IsEnabled = true, Port = 8080 },
            ModbusTcp = new ModbusTcpConfig { IsEnabled = false, Port = 502, ByteOrder = ModbusByteOrder.ABCD },
            MySql = new MySqlConfig { IsEnabled = false, Host = "127.0.0.1", Port = 3306, Database = "s7relay", Username = "root", TableName = "plc_realtime_data", SyncIntervalMs = 1000 },
            OpcUa = new OpcUaConfig { IsEnabled = false, Port = 4841 },
            UiRefreshIntervalMs = 500,
            MinimizeToTrayOnClose = true,
            IsDarkTheme = true
        };
    }
}
