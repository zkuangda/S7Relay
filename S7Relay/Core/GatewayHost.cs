using S7Relay.Acquisition;
using S7Relay.Core.Models;
using S7Relay.Core.Services;
using S7Relay.Forwarding;

namespace S7Relay.Core;

/// <summary>
/// 网关核心宿主：统一管理配置、内存总线、采集引擎与转发插件生命周期。
/// </summary>
public sealed class GatewayHost : IAsyncDisposable
{
    public ConfigManager ConfigManager { get; }
    public AppConfig Config { get; private set; }
    public TagHub TagHub { get; }
    public AppLogger Logger { get; }
    public AcquisitionManager Acquisition { get; }
    public ForwardingManager Forwarding { get; }

    public ModbusTcpForwarder ModbusForwarder { get; }
    public HttpApiForwarder HttpForwarder { get; }
    public MySqlForwarder MySqlForwarder { get; }
    public OpcUaForwarder OpcUaForwarder { get; }

    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private volatile IReadOnlyList<TagConfig> _tagsSnapshot = Array.Empty<TagConfig>();

    public bool IsRunning { get; private set; }
    public DateTime? StartedAt { get; private set; }

    public GatewayHost(string? configPath = null, string? logDir = null)
    {
        ConfigManager = new ConfigManager(configPath);
        Config = ConfigManager.Load();
        _tagsSnapshot = Config.Tags.ToList();
        TagHub = new TagHub();
        Logger = new AppLogger(logDir);
        Acquisition = new AcquisitionManager(TagHub, Logger);
        Forwarding = new ForwardingManager();

        ModbusForwarder = new ModbusTcpForwarder(TagHub, () => Config.ModbusTcp, () => _tagsSnapshot, Logger);
        HttpForwarder = new HttpApiForwarder(TagHub, () => Config.HttpApi, Logger);
        MySqlForwarder = new MySqlForwarder(TagHub, () => Config.MySql, Logger);
        OpcUaForwarder = new OpcUaForwarder(TagHub, () => Config.OpcUa, Logger);

        Forwarding.Register(ModbusForwarder);
        Forwarding.Register(HttpForwarder);
        Forwarding.Register(MySqlForwarder);
        Forwarding.Register(OpcUaForwarder);

        TagHub.SyncTags(Config.Tags);
        foreach (var warn in ConfigManager.LastLoadWarnings)
        {
            Logger.Warn("配置安全", warn);
        }
        Logger.Info("系统", $"S7Relay 初始化完成，已加载 {Config.Plcs.Count} 台 PLC、{Config.Tags.Count} 个点位");
    }

    public void SaveConfig()
    {
        _tagsSnapshot = Config.Tags.ToList();
        ConfigManager.Save(Config);
        TagHub.SyncTags(Config.Tags);
    }

    public async Task StartAllAsync(CancellationToken ct = default)
    {
        await _lifecycleLock.WaitAsync(ct);
        try
        {
            if (IsRunning) return;
            SaveConfig();
            Acquisition.Start(Config);
            await Forwarding.StartEnabledAsync(ct);
            IsRunning = true;
            StartedAt = DateTime.Now;
            Logger.Info("系统", "网关主服务已启动");
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task StopAllAsync()
    {
        await _lifecycleLock.WaitAsync();
        try
        {
            bool hasActiveForwarder = Forwarding.Forwarders.Any(f => f.Status != ForwarderStatus.Stopped);
            if (!IsRunning && !Acquisition.IsRunning && !hasActiveForwarder)
                return;

            await Acquisition.StopAsync();
            await Forwarding.StopAllAsync();
            IsRunning = false;
            StartedAt = null;
            Logger.Info("系统", "网关主服务已停止");
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private int _disposed;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        await StopAllAsync();
        _lifecycleLock.Dispose();
        Logger.Dispose();
    }
}
