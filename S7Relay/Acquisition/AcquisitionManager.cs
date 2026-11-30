using S7Relay.Core;
using S7Relay.Core.Models;
using S7Relay.Core.Services;

namespace S7Relay.Acquisition;

/// <summary>
/// 管理所有 PLC 采集通道的生命周期与在线状态统计。
/// </summary>
public sealed class AcquisitionManager
{
    private readonly TagHub _tagHub;
    private readonly AppLogger _logger;
    private readonly List<S7Poller> _pollers = new();
    private readonly object _lock = new();

    public bool IsRunning { get; private set; }

    public AcquisitionManager(TagHub tagHub, AppLogger logger)
    {
        _tagHub = tagHub;
        _logger = logger;
    }

    public void Start(AppConfig config)
    {
        lock (_lock)
        {
            if (IsRunning) return;

            _tagHub.SyncTags(config.Tags);
            _pollers.Clear();

            var enabledPlcs = config.Plcs.Where(p => p.IsEnabled).ToList();
            foreach (var plc in enabledPlcs)
            {
                var poller = new S7Poller(plc, config.Tags, _tagHub, _logger);
                _pollers.Add(poller);
                poller.Start();
            }

            IsRunning = true;
            _logger.Info("采集引擎", $"已启动 {enabledPlcs.Count} 台 PLC 采集通道，共 {config.Tags.Count} 个点位");
        }
    }

    public async Task StopAsync()
    {
        List<S7Poller> snapshot;
        lock (_lock)
        {
            if (!IsRunning) return;
            snapshot = _pollers.ToList();
            _pollers.Clear();
            IsRunning = false;
        }

        await Task.WhenAll(snapshot.Select(p => p.StopAsync()));
        foreach (var p in snapshot)
        {
            p.Dispose();
        }
        _logger.Info("采集引擎", "已停止所有 PLC 采集通道");
    }

    public async Task HotReloadAsync(AppConfig config)
    {
        if (!IsRunning)
        {
            _tagHub.SyncTags(config.Tags);
            return;
        }

        _logger.Info("采集引擎", "正在热重载 PLC 与点表配置（转发服务保持运行）...");
        await StopAsync();
        Start(config);
    }

    public bool TriggerImmediateReconnect(string plcName)
    {
        lock (_lock)
        {
            var poller = _pollers.FirstOrDefault(p => p.PlcName.Equals(plcName, StringComparison.OrdinalIgnoreCase));
            if (poller is null) return false;
            poller.TriggerImmediateReconnect();
            return true;
        }
    }

    public bool ToggleSimulatorDisconnect(string plcName, out bool isNowDisconnected)
    {
        isNowDisconnected = false;
        lock (_lock)
        {
            var poller = _pollers.FirstOrDefault(p => p.PlcName.Equals(plcName, StringComparison.OrdinalIgnoreCase));
            if (poller is null || !poller.IsSimulator) return false;
            poller.ToggleSimulateDisconnect();
            isNowDisconnected = poller.IsSimulatingDisconnect;
            return true;
        }
    }

    public (int Online, int Total) GetOnlineSummary()
    {
        lock (_lock)
        {
            int total = _pollers.Count;
            int online = _pollers.Count(p => p.State == PlcConnectionState.Connected);
            return (online, total);
        }
    }

    public Dictionary<string, (PlcConnectionState State, string Message, string ActiveProtocol, bool IsSimulatingDisconnect)> GetPlcStatuses()
    {
        lock (_lock)
        {
            var dict = new Dictionary<string, (PlcConnectionState, string, string, bool)>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in _pollers)
            {
                dict[p.PlcName] = (p.State, p.LastMessage, p.ActiveProtocolLabel, p.IsSimulatingDisconnect);
            }
            return dict;
        }
    }
}
