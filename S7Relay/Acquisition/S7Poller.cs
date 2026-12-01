using System.Buffers.Binary;
using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using S7.Net;
using S7CommPlusDriver;
using S7Relay.Core;
using S7Relay.Core.Models;
using S7Relay.Core.Services;

namespace S7Relay.Acquisition;

/// <summary>
/// 单台 PLC 独立采集引擎（双协议调度）：
/// - 支持传统 S7 (0x32 PUT/GET) 与 S7CommPlus (0x72 TLS/Challenge/明文免配置) 双协议及 Auto 智能切换
/// - 支持传统偏移点位（DB / M / I / Q）与符号路径点位（优化/非优化块）
/// - 支持内置仿真 PLC 离线联调模式（同时兼容传统与符号点位）
/// - 断线前 10 次按 2s→5s→10s 退避，之后降频为 2 分钟低频探测，并支持手动立即重连
/// </summary>
public sealed class S7Poller : IDisposable
{
    private static readonly int[] FastBackoffSeconds = [2, 5, 10];
    public const int MaxFastRetryCount = 10;
    public const int SlowRetrySeconds = 120;
    private const int MaxBatchGapBytes = 16;
    private const int MaxPduBatchBytes = 200;

    private readonly PlcConfig _config;
    private readonly IReadOnlyList<TagConfig> _tags;
    private readonly bool _hasSymbolicTags;
    private readonly TagHub _tagHub;
    private readonly AppLogger _logger;
    private readonly object _retrySignalLock = new();

    private CancellationTokenSource? _cts;
    private CancellationTokenSource? _retryDelayCts;
    private Task? _loopTask;
    private volatile bool _simulateDisconnect;

    public string PlcName => _config.Name;
    public PlcConfig Config => _config;
    public bool IsSimulator => _config.Model == PlcModel.Simulator;
    public bool IsSimulatingDisconnect => _simulateDisconnect;
    public PlcConnectionState State { get; private set; } = PlcConnectionState.Disconnected;
    public string LastMessage { get; private set; } = "未启动";
    public string ActiveProtocolLabel { get; private set; }
    public long LastPollMs { get; private set; }

    public void ToggleSimulateDisconnect()
    {
        if (!IsSimulator) return;
        _simulateDisconnect = !_simulateDisconnect;
        if (_simulateDisconnect)
        {
            State = PlcConnectionState.Disconnected;
            LastMessage = "仿真断线中（用于测试断线报警与清零策略）";
            _tagHub.MarkPlcQuality(_config.Name, TagQuality.Disconnected, "仿真 PLC 模拟通信中断");
            _logger.Warn(_config.Name, "仿真 PLC 已切换为「模拟断线」状态");
        }
        else
        {
            State = PlcConnectionState.Connected;
            LastMessage = "仿真运行中";
            _logger.Info(_config.Name, "仿真 PLC 已恢复在线状态");
        }
    }

    public static int GetNextRetryDelaySeconds(int consecutiveFailures)
    {
        if (consecutiveFailures <= 0) return FastBackoffSeconds[0];
        if (consecutiveFailures >= MaxFastRetryCount) return SlowRetrySeconds;
        int idx = Math.Min(consecutiveFailures - 1, FastBackoffSeconds.Length - 1);
        return FastBackoffSeconds[idx];
    }

    public S7Poller(PlcConfig config, IEnumerable<TagConfig> tags, TagHub tagHub, AppLogger logger)
    {
        _config = config.Clone();
        _tags = tags
            .Where(t => string.Equals(t.PlcName, _config.Name, StringComparison.OrdinalIgnoreCase))
            .Select(t => t.Clone())
            .ToList();
        _hasSymbolicTags = _tags.Any(t => t.IsSymbolic);
        _tagHub = tagHub;
        _logger = logger;
        ActiveProtocolLabel = _config.Model == PlcModel.Simulator
            ? "内置仿真"
            : _config.EffectiveProtocol.ToShortBadge();
    }

    public void Start()
    {
        if (_loopTask is not null && !_loopTask.IsCompleted) return;
        _cts = new CancellationTokenSource();
        _loopTask = _config.Model == PlcModel.Simulator
            ? Task.Run(() => RunSimulatorLoopAsync(_cts.Token))
            : Task.Run(() => RunLoopAsync(_cts.Token));
    }

    /// <summary>
    /// 立即唤醒正在退避或 2 分钟低频等待中的重连循环。
    /// </summary>
    public void TriggerImmediateReconnect()
    {
        lock (_retrySignalLock)
        {
            try
            {
                _retryDelayCts?.Cancel();
            }
            catch
            {
                // ignore
            }
        }
        _logger.Info(_config.Name, "已收到手动立即重连指令");
    }

    public async Task StopAsync()
    {
        if (_cts is null) return;
        try
        {
            await _cts.CancelAsync();
            if (_loopTask is not null)
            {
                await _loopTask.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
        catch
        {
            // ignore cancellation/timeout during shutdown
        }
        finally
        {
            _cts.Dispose();
            _cts = null;
            _loopTask = null;
            State = PlcConnectionState.Disconnected;
            LastMessage = "已停止";
            _tagHub.MarkPlcQuality(_config.Name, TagQuality.NotStarted, "采集已停止");
        }
    }

    private async Task RunSimulatorLoopAsync(CancellationToken ct)
    {
        State = PlcConnectionState.Connected;
        LastMessage = "仿真运行中";
        _logger.Info(_config.Name, $"已启动内置仿真 PLC（共 {_tags.Count} 个模拟点位）");

        long tick = 0;
        while (!ct.IsCancellationRequested)
        {
            if (_simulateDisconnect)
            {
                State = PlcConnectionState.Disconnected;
                LastMessage = "仿真断线中（点击「恢复在线」可恢复）";
                try
                {
                    await Task.Delay(Math.Max(100, _config.PollIntervalMs), ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                continue;
            }

            State = PlcConnectionState.Connected;
            tick++;
            double t = tick * 0.25;
            for (int i = 0; i < _tags.Count; i++)
            {
                var tag = _tags[i];
                object val = tag.DataType switch
                {
                    TagDataType.Bool => ((tick + i) / 4) % 2 == 0,
                    TagDataType.Byte => (byte)((tick * 3 + i * 17) % 256),
                    TagDataType.Word => (ushort)((tick * 10 + i * 50) % 10000),
                    TagDataType.Int => (short)Math.Round(1000 * Math.Sin(t + i * 0.6)),
                    TagDataType.DWord => (uint)(tick * 5 + i * 100),
                    TagDataType.DInt => (int)(tick * 2 + i * 10),
                    TagDataType.Real => (float)Math.Round(50.0 + 30.0 * Math.Sin(t + i * 0.8), 3),
                    TagDataType.String => $"SN-{DateTime.Now:HHmmss}-{(tick % 100):D2}",
                    _ => 0
                };
                object finalVal = ApplyScale(val, tag.Scale);
                _tagHub.UpdateTag(tag.TagName, tag.PlcName, tag.S7Address, tag.DataType, finalVal, TagQuality.Good);
            }

            LastPollMs = 1;
            LastMessage = $"仿真运行中（{_tags.Count} 点）";

            try
            {
                await Task.Delay(Math.Max(100, _config.PollIntervalMs), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        int consecutiveFailures = 0;
        bool hasLoggedConnected = false;
        IPlcTransport? transport = null;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (transport is null || !transport.IsConnected)
                {
                    await DisposeTransportAsync(transport);
                    transport = null;

                    State = consecutiveFailures == 0 ? PlcConnectionState.Connecting : PlcConnectionState.Reconnecting;
                    LastMessage = consecutiveFailures == 0 ? "正在连接..." : $"正在尝试第 {consecutiveFailures + 1} 次重连...";

                    transport = await ConnectTransportAsync(ct);
                    ActiveProtocolLabel = transport.ProtocolLabel;

                    State = PlcConnectionState.Connected;
                    LastMessage = $"已连接（{ActiveProtocolLabel}），等待数据读取...";
                }

                if (_tags.Count == 0)
                {
                    if (!hasLoggedConnected || consecutiveFailures > 0)
                    {
                        _logger.Info(_config.Name, $"已成功连接 PLC（{_config.IpAddress}，{_config.Model.ToDisplayName()} · {ActiveProtocolLabel}）");
                        hasLoggedConnected = true;
                    }
                    consecutiveFailures = 0;
                    LastMessage = $"已连接 · {ActiveProtocolLabel}（暂无点位）";
                    await Task.Delay(Math.Max(200, _config.PollIntervalMs), ct);
                    continue;
                }

                var sw = Stopwatch.StartNew();
                var outcome = await transport.PollOnceAsync(_tagHub, ct);
                sw.Stop();

                if (outcome.SucceededCount == 0 && outcome.FailedCount > 0)
                {
                    State = PlcConnectionState.Error;
                    LastMessage = outcome.WarningSummary ?? $"已连接（{ActiveProtocolLabel}），但 {outcome.FailedCount} 个点位/块读取失败";
                }
                else
                {
                    State = PlcConnectionState.Connected;
                    if (!hasLoggedConnected || consecutiveFailures > 0)
                    {
                        _logger.Info(_config.Name, $"PLC 通信已恢复正常（{_config.IpAddress}，{_config.Model.ToDisplayName()} · {ActiveProtocolLabel}）");
                        hasLoggedConnected = true;
                    }
                    consecutiveFailures = 0;
                    LastPollMs = sw.ElapsedMilliseconds;
                    LastMessage = outcome.FailedCount > 0
                        ? $"部分正常 · {ActiveProtocolLabel}（耗时 {LastPollMs} ms，{outcome.FailedCount} 项异常）"
                        : $"通信正常 · {ActiveProtocolLabel}（耗时 {LastPollMs} ms）";
                }

                var delayMs = Math.Max(50, _config.PollIntervalMs - (int)sw.ElapsedMilliseconds);
                await Task.Delay(delayMs, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                await DisposeTransportAsync(transport);
                transport = null;
                consecutiveFailures++;

                var friendly = ErrorTranslator.TranslatePlcError(ex);
                var waitSeconds = GetNextRetryDelaySeconds(consecutiveFailures);
                bool isSlowMode = consecutiveFailures >= MaxFastRetryCount;

                State = isSlowMode ? PlcConnectionState.Error : PlcConnectionState.Reconnecting;
                LastMessage = isSlowMode
                    ? $"{friendly}（已连续失败 {consecutiveFailures} 次，每 2 分钟重试一次）"
                    : $"{friendly}（第 {consecutiveFailures}/{MaxFastRetryCount} 次失败，{waitSeconds} 秒后重连）";

                _tagHub.MarkPlcQuality(_config.Name, TagQuality.Disconnected, friendly);

                if (consecutiveFailures == MaxFastRetryCount)
                {
                    _logger.Error(_config.Name, $"连续重连失败已达 {MaxFastRetryCount} 次（{friendly}），停止高频重试，改为每 2 分钟低频探测一次");
                }
                else if (isSlowMode)
                {
                    _logger.Warn(_config.Name, $"低频探测仍失败（累计 {consecutiveFailures} 次）：{friendly}，2 分钟后再次尝试");
                }
                else
                {
                    _logger.Warn(_config.Name, $"第 {consecutiveFailures}/{MaxFastRetryCount} 次重连失败：{friendly}，{waitSeconds} 秒后尝试重连");
                }

                bool wokenManually = await WaitRetryDelayAsync(TimeSpan.FromSeconds(waitSeconds), ct);
                if (wokenManually)
                {
                    consecutiveFailures = 0;
                }
            }
        }

        await DisposeTransportAsync(transport);
    }

    private async Task<IPlcTransport> ConnectTransportAsync(CancellationToken ct)
    {
        var effectiveProtocol = _config.EffectiveProtocol;

        if (effectiveProtocol == PlcProtocolMode.S7Classic)
        {
            var classic = new ClassicS7Transport(_config, _tags);
            await classic.ConnectAsync(ct);
            return classic;
        }

        if (effectiveProtocol == PlcProtocolMode.S7CommPlus)
        {
            var plus = new S7CommPlusTransport(_config, _tags);
            await plus.ConnectAsync(ct);
            return plus;
        }

        if (effectiveProtocol == PlcProtocolMode.OpcUa)
        {
            var opcUa = new OpcUaClientTransport(_config, _tags);
            await opcUa.ConnectAsync(ct);
            return opcUa;
        }

        // Auto mode (S7-1200 / S7-1500): prefer S7CommPlus (zero PUT/GET), fall back to Classic S7 if unsupported
        var primary = new S7CommPlusTransport(_config, _tags);
        try
        {
            await primary.ConnectAsync(ct);
            return primary;
        }
        catch (Exception plusEx) when (!ct.IsCancellationRequested && !_hasSymbolicTags && ShouldFallbackToClassic(plusEx))
        {
            await DisposeTransportAsync(primary);
            _logger.Info(_config.Name, $"S7CommPlus 握手未通过（{plusEx.Message}），Auto 模式自动尝试传统 S7 协议（PUT/GET）...");

            var fallback = new ClassicS7Transport(_config, _tags);
            try
            {
                await fallback.ConnectAsync(ct);
                _logger.Info(_config.Name, "Auto 模式已成功回退至传统 S7 协议");
                return fallback;
            }
            catch
            {
                await DisposeTransportAsync(fallback);
                throw plusEx;
            }
        }
    }

    internal static bool ShouldFallbackToClassic(Exception ex)
    {
        // Do not mask unreachable network, connect timeout, or explicit PLC password errors
        if (ContainsException<SocketException>(ex, out var sock) &&
            sock.SocketErrorCode is SocketError.TimedOut or SocketError.ConnectionRefused
                or SocketError.HostUnreachable or SocketError.NetworkUnreachable)
        {
            return false;
        }

        if (ContainsException<TimeoutException>(ex, out _) ||
            ContainsException<OperationCanceledException>(ex, out _))
        {
            return false;
        }

        var msg = ex.ToString();
        if (msg.Contains("timed out", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("timeout", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("password", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("legitimat", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("protection", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    private static bool ContainsException<T>(Exception ex, out T found) where T : Exception
    {
        Exception? cur = ex;
        while (cur is not null)
        {
            if (cur is T match)
            {
                found = match;
                return true;
            }
            cur = cur.InnerException;
        }
        found = null!;
        return false;
    }

    private static async Task DisposeTransportAsync(IPlcTransport? transport)
    {
        if (transport is null) return;
        try { await transport.DisposeAsync(); } catch { }
    }

    private async Task<bool> WaitRetryDelayAsync(TimeSpan delay, CancellationToken outerCt)
    {
        CancellationTokenSource linked;
        lock (_retrySignalLock)
        {
            _retryDelayCts?.Dispose();
            _retryDelayCts = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
            linked = _retryDelayCts;
        }

        try
        {
            await Task.Delay(delay, linked.Token);
            return false;
        }
        catch (OperationCanceledException) when (!outerCt.IsCancellationRequested)
        {
            return true;
        }
        finally
        {
            lock (_retrySignalLock)
            {
                if (ReferenceEquals(_retryDelayCts, linked))
                {
                    _retryDelayCts.Dispose();
                    _retryDelayCts = null;
                }
            }
        }
    }

    public static object DecodeValue(ReadOnlySpan<byte> slice, TagDataType dataType, int bitOffset)
    {
        return dataType switch
        {
            TagDataType.Bool => ((slice[0] >> Math.Clamp(bitOffset, 0, 7)) & 1) == 1,
            TagDataType.Byte => slice[0],
            TagDataType.Word => BinaryPrimitives.ReadUInt16BigEndian(slice),
            TagDataType.Int => BinaryPrimitives.ReadInt16BigEndian(slice),
            TagDataType.DWord => BinaryPrimitives.ReadUInt32BigEndian(slice),
            TagDataType.DInt => BinaryPrimitives.ReadInt32BigEndian(slice),
            TagDataType.Real => BinaryPrimitives.ReadSingleBigEndian(slice),
            TagDataType.String => DecodeS7String(slice),
            _ => slice[0]
        };
    }

    /// <summary>
    /// 解码西门子 S7 String（字节 0 = 最大长度，字节 1 = 当前实际长度，字节 2.. = ASCII/UTF-8 字符）。
    /// </summary>
    public static string DecodeS7String(ReadOnlySpan<byte> slice)
    {
        if (slice.Length < 2) return string.Empty;
        int maxLen = slice[0];
        int actualLen = slice[1];
        int available = slice.Length - 2;
        int len = Math.Min(actualLen, Math.Min(maxLen == 0 ? available : maxLen, available));
        if (len <= 0) return string.Empty;
        return Encoding.UTF8.GetString(slice.Slice(2, len)).TrimEnd('\0');
    }

    internal static object ApplyScale(object rawValue, double scale)
    {
        if (Math.Abs(scale - 1.0) < 1e-12 || rawValue is bool or string)
            return rawValue;

        return rawValue switch
        {
            byte b => Math.Round(b * scale, 4),
            ushort us => Math.Round(us * scale, 4),
            short s => Math.Round(s * scale, 4),
            uint ui => Math.Round(ui * scale, 4),
            int i => Math.Round(i * scale, 4),
            float f => Math.Round(f * scale, 4),
            double d => Math.Round(d * scale, 4),
            _ => rawValue
        };
    }

    /// <summary>
    /// 按 (存储区, DB 号) 分组并合并相邻地址，大幅减少单次轮询的 TCP 往返次数。
    /// </summary>
    public static List<DbReadChunk> BuildReadChunks(IReadOnlyList<TagConfig> tags)
    {
        var chunks = new List<DbReadChunk>();
        foreach (var group in tags.Where(t => !t.IsSymbolic).GroupBy(t => (t.Area, Db: t.Area == PlcMemoryArea.DB ? t.DbNumber : 0)))
        {
            var ordered = group.OrderBy(t => t.ByteOffset).ThenBy(t => t.BitOffset).ToList();
            if (ordered.Count == 0) continue;

            var currentTags = new List<TagConfig> { ordered[0] };
            int startByte = ordered[0].ByteOffset;
            int endByte = ordered[0].ByteOffset + ordered[0].ByteSize;

            for (int i = 1; i < ordered.Count; i++)
            {
                var tag = ordered[i];
                int tagStart = tag.ByteOffset;
                int tagEnd = tag.ByteOffset + tag.ByteSize;
                int gap = tagStart - endByte;
                int newEnd = Math.Max(endByte, tagEnd);
                int newLength = newEnd - startByte;

                if (gap <= MaxBatchGapBytes && newLength <= MaxPduBatchBytes)
                {
                    currentTags.Add(tag);
                    endByte = newEnd;
                }
                else
                {
                    chunks.Add(new DbReadChunk(group.Key.Area, group.Key.Db, startByte, endByte - startByte, currentTags));
                    currentTags = new List<TagConfig> { tag };
                    startByte = tagStart;
                    endByte = tagEnd;
                }
            }

            chunks.Add(new DbReadChunk(group.Key.Area, group.Key.Db, startByte, endByte - startByte, currentTags));
        }

        return chunks;
    }

    public static async Task<(bool Success, string Message)> TestConnectionAsync(PlcConfig config, CancellationToken ct = default)
    {
        if (config.Model == PlcModel.Simulator)
        {
            return (true, "内置仿真 PLC 已就绪，启动采集后将自动输出模拟数据（支持传统偏移与符号路径点位）。");
        }

        var effective = config.EffectiveProtocol;
        if (effective == PlcProtocolMode.S7Classic)
        {
            return await TestClassicConnectionAsync(config, ct);
        }

        if (effective == PlcProtocolMode.S7CommPlus)
        {
            var res = await TestS7CommPlusConnectionAsync(config, ct);
            return (res.Success, res.Message);
        }

        if (effective == PlcProtocolMode.OpcUa)
        {
            return await TestOpcUaConnectionAsync(config, ct);
        }

        // Auto mode: try S7CommPlus first, fall back to Classic S7 if target doesn't support 0x72
        var plusResult = await TestS7CommPlusConnectionAsync(config, ct, returnRawException: true);
        if (plusResult.Success)
        {
            return (true, plusResult.Message);
        }

        if (plusResult.RawException is not null && ShouldFallbackToClassic(plusResult.RawException))
        {
            var classicResult = await TestClassicConnectionAsync(config, ct);
            if (classicResult.Success)
            {
                return (true, $"{classicResult.Message}（Auto 模式已自动回退至传统 S7）");
            }
        }

        return (false, plusResult.Message);
    }

    private static async Task<(bool Success, string Message)> TestClassicConnectionAsync(PlcConfig config, CancellationToken ct)
    {
        Plc? plc = null;
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(Math.Clamp(config.ReadTimeoutMs, 1000, 10000));

            plc = new Plc(config.Model.ToS7CpuType(), config.IpAddress, config.Rack, config.Slot)
            {
                ReadTimeout = Math.Max(1000, config.ReadTimeoutMs),
                WriteTimeout = Math.Max(1000, config.ReadTimeoutMs)
            };

            var sw = Stopwatch.StartNew();
            await plc.OpenAsync(timeoutCts.Token);
            sw.Stop();
            return (true, $"连接成功！协议：传统 S7（Rack {config.Rack}/Slot {config.Slot}），响应耗时 {sw.ElapsedMilliseconds} ms");
        }
        catch (Exception ex)
        {
            return (false, ErrorTranslator.TranslatePlcError(ex));
        }
        finally
        {
            if (plc is not null)
            {
                try { plc.Close(); } catch { }
            }
        }
    }

    private static async Task<(bool Success, string Message, Exception? RawException)> TestS7CommPlusConnectionAsync(
        PlcConfig config,
        CancellationToken ct,
        bool returnRawException = false)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(Math.Clamp(config.ReadTimeoutMs, 3000, 15000));

            await using var client = new S7CommPlusClient(S7CommPlusTransport.BuildClientOptions(config));
            var sw = Stopwatch.StartNew();
            await client.ConnectAsync(timeoutCts.Token);
            sw.Stop();

            var label = S7CommPlusTransport.FormatNegotiatedLabel(client);
            string cpuDetail = string.Empty;
            try
            {
                var info = await client.GetCpuInfoAsync(timeoutCts.Token);
                var parts = new List<string>();
                if (!string.IsNullOrWhiteSpace(info.PlcName)) parts.Add(info.PlcName);
                if (info.CpuFirmware is not null) parts.Add($"FW V{info.CpuFirmware}");
                if (parts.Count > 0) cpuDetail = $" · CPU：{string.Join(" ", parts)}";
            }
            catch
            {
                // optional metadata
            }

            await client.DisconnectAsync(CancellationToken.None);
            return (true, $"连接成功！协议：{label}{cpuDetail} · 响应耗时 {sw.ElapsedMilliseconds} ms", null);
        }
        catch (Exception ex)
        {
            return (false, ErrorTranslator.TranslatePlcError(ex), returnRawException ? ex : null);
        }
    }

    private static async Task<(bool Success, string Message)> TestOpcUaConnectionAsync(PlcConfig config, CancellationToken ct)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(Math.Clamp(config.ReadTimeoutMs, 3000, 20000));

            var sw = Stopwatch.StartNew();
            var session = await OpcUaClientTransport.CreateSessionAsync(config, timeoutCts.Token);
            sw.Stop();

            try
            {
                var label = OpcUaClientTransport.FormatNegotiatedLabel(session);
                var endpoint = config.GetResolvedOpcUaEndpointUrl();
                return (true, $"连接成功！协议：{label} · 端点：{endpoint} · 响应耗时 {sw.ElapsedMilliseconds} ms");
            }
            finally
            {
                try { await session.CloseAsync(); } catch { }
                try { session.Dispose(); } catch { }
            }
        }
        catch (Exception ex)
        {
            return (false, ErrorTranslator.TranslatePlcError(ex));
        }
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        lock (_retrySignalLock)
        {
            _retryDelayCts?.Dispose();
            _retryDelayCts = null;
        }
    }
}

public sealed record DbReadChunk(PlcMemoryArea Area, int DbNumber, int StartByte, int ByteLength, IReadOnlyList<TagConfig> Tags);
