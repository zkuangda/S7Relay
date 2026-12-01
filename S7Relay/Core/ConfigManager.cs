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
    public List<string> LastLoadWarnings { get; } = new();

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
            LastLoadWarnings.Clear();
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
                if (!Services.SecretProtector.TryUnprotect(config.MySql.Password, out var mysqlPwd))
                {
                    LastLoadWarnings.Add("MySQL 密码解密失败（可能因跨机或切换 Windows 账号迁移 config.json），请在「转发设置」重新填写密码");
                }
                config.MySql.Password = mysqlPwd;

                foreach (var plc in config.Plcs)
                {
                    if (!Services.SecretProtector.TryUnprotect(plc.PlcPassword, out var plcPwd))
                    {
                        LastLoadWarnings.Add($"设备 [{plc.Name}] 的访问密码解密失败（可能因跨机或切换 Windows 账号迁移 config.json），请在「编辑 PLC」重新填写密码");
                    }
                    plc.PlcPassword = plcPwd;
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

            // Build a detached copy with DPAPI-encrypted secrets so live in-memory credentials are never mutated
            var snapshot = new AppConfig
            {
                Plcs = config.Plcs.Select(p => new PlcConfig
                {
                    Id = p.Id,
                    Name = p.Name,
                    IpAddress = p.IpAddress,
                    Model = p.Model,
                    Protocol = p.Protocol,
                    SecurityPolicy = p.SecurityPolicy,
                    OpcUaPort = p.OpcUaPort,
                    OpcUaEndpointUrl = p.OpcUaEndpointUrl,
                    OpcUaSecurityMode = p.OpcUaSecurityMode,
                    PlcUsername = p.PlcUsername,
                    PlcPassword = Services.SecretProtector.Protect(p.PlcPassword),
                    Rack = p.Rack,
                    Slot = p.Slot,
                    PollIntervalMs = p.PollIntervalMs,
                    ReadTimeoutMs = p.ReadTimeoutMs,
                    IsEnabled = p.IsEnabled
                }).ToList(),
                Tags = config.Tags.ToList(),
                ModbusTcp = config.ModbusTcp,
                HttpApi = config.HttpApi,
                MySql = new MySqlConfig
                {
                    IsEnabled = config.MySql.IsEnabled,
                    Host = config.MySql.Host,
                    Port = config.MySql.Port,
                    Database = config.MySql.Database,
                    Username = config.MySql.Username,
                    Password = Services.SecretProtector.Protect(config.MySql.Password),
                    TableName = config.MySql.TableName,
                    SyncIntervalMs = config.MySql.SyncIntervalMs
                },
                OpcUa = config.OpcUa,
                UiRefreshIntervalMs = config.UiRefreshIntervalMs,
                AutoStartOnLaunch = config.AutoStartOnLaunch,
                MinimizeToTrayOnClose = config.MinimizeToTrayOnClose,
                LaunchOnWindowsStartup = config.LaunchOnWindowsStartup,
                IsDarkTheme = config.IsDarkTheme
            };

            var json = JsonSerializer.Serialize(snapshot, JsonOptions);
            var tempPath = ConfigPath + ".tmp";
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, ConfigPath, overwrite: true);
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
