using S7Relay.Core;

namespace S7Relay.Acquisition;

/// <summary>
/// 单次采集轮询结果汇总。
/// </summary>
public sealed record PollCycleOutcome(
    int SucceededCount,
    int FailedCount,
    string? WarningSummary = null);

/// <summary>
/// 南向 PLC 传输通道统一抽象（传统 S7 / S7CommPlus 双协议共享重连与状态机）。
/// </summary>
public interface IPlcTransport : IAsyncDisposable
{
    /// <summary>
    /// 当前会话实际生效的协议标签（如 "传统 S7"、"S7CommPlus (TLS)"）。
    /// </summary>
    string ProtocolLabel { get; }

    /// <summary>
    /// 底层连接是否处于已建立状态。
    /// </summary>
    bool IsConnected { get; }

    /// <summary>
    /// 建立连接并完成会话初始化（如密码认证、符号目录绑定）。
    /// </summary>
    Task ConnectAsync(CancellationToken ct);

    /// <summary>
    /// 执行一轮全量点位读取并将结果写入 TagHub。
    /// </summary>
    Task<PollCycleOutcome> PollOnceAsync(TagHub tagHub, CancellationToken ct);
}
