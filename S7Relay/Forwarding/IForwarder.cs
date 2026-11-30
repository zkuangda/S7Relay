using S7Relay.Core.Models;

namespace S7Relay.Forwarding;

/// <summary>
/// 统一转发插件接口：新增协议只需实现此接口并注册到 ForwardingManager，无需改动采集层和总线。
/// </summary>
public interface IForwarder
{
    string Name { get; }
    bool IsEnabled { get; set; }
    ForwarderStatus Status { get; }
    string StatusMessage { get; }
    Task StartAsync(CancellationToken ct = default);
    Task StopAsync();
}
