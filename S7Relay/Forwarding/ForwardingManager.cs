using S7Relay.Core.Models;

namespace S7Relay.Forwarding;

/// <summary>
/// 插件式转发管理器：统一调度所有实现 IForwarder 的转发服务。
/// </summary>
public sealed class ForwardingManager
{
    private readonly List<IForwarder> _forwarders = new();

    public IReadOnlyList<IForwarder> Forwarders => _forwarders;

    public void Register(IForwarder forwarder) => _forwarders.Add(forwarder);

    public async Task StartEnabledAsync(CancellationToken ct = default)
    {
        var tasks = _forwarders
            .Where(f => f.IsEnabled)
            .Select(f => f.StartAsync(ct));
        await Task.WhenAll(tasks);
    }

    public async Task StopAllAsync()
    {
        var tasks = _forwarders.Select(f => f.StopAsync());
        await Task.WhenAll(tasks);
    }

    public int RunningCount => _forwarders.Count(f => f.Status == ForwarderStatus.Running);
    public int EnabledCount => _forwarders.Count(f => f.IsEnabled);
}
