using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using S7.Net;
using S7Relay.Core;
using S7Relay.Core.Models;
using S7Relay.Core.Services;

namespace S7Relay.Acquisition;

/// <summary>
/// 单台 PLC 独立采集引擎：
/// - 支持 DB / M / I / Q 存储区及 S7 String 类型
/// - 支持内置仿真 PLC 离线联调模式
/// - 按存储区/DB 块合并相邻区间批量读取，并支持单块读取异常隔离
/// - OpenAsync 带超时兜底；断线前 10 次按 2s→5s→10s 退避，之后降频为 2 分钟低频探测，并支持手动立即重连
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
    private readonly TagHub _tagHub;
    private readonly AppLogger _logger;
    private readonly List<DbReadChunk> _readChunks;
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
        _config = config;
        _tags = tags.Where(t => string.Equals(t.PlcName, config.Name, StringComparison.OrdinalIgnoreCase)).ToList();
        _tagHub = tagHub;
        _logger = logger;
        _readChunks = BuildReadChunks(_tags);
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
        Plc? plc = null;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (plc is null || !plc.IsConnected)
                {
                    CloseAndDisposePlc(ref plc);

                    State = consecutiveFailures == 0 ? PlcConnectionState.Connecting : PlcConnectionState.Reconnecting;
                    LastMessage = consecutiveFailures == 0 ? "正在连接..." : $"正在尝试第 {consecutiveFailures + 1} 次重连...";

                    plc = new Plc(_config.Model.ToS7CpuType(), _config.IpAddress, _config.Rack, _config.Slot)
                    {
                        ReadTimeout = Math.Max(500, _config.ReadTimeoutMs),
                        WriteTimeout = Math.Max(500, _config.ReadTimeoutMs)
                    };

                    // Explicit timeout guard so unreachable IPs don't stall 21s on Windows TCP SYN
                    using var openTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    openTimeoutCts.CancelAfter(Math.Clamp(_config.ReadTimeoutMs, 1000, 15000));
                    await plc.OpenAsync(openTimeoutCts.Token);

                    State = PlcConnectionState.Connected;
                    LastMessage = "已连接，等待数据读取...";
                }

                if (_readChunks.Count == 0)
                {
                    if (!hasLoggedConnected || consecutiveFailures > 0)
                    {
                        _logger.Info(_config.Name, $"已成功连接 PLC（{_config.IpAddress}，{_config.Model.ToDisplayName()}）");
                        hasLoggedConnected = true;
                    }
                    consecutiveFailures = 0;
                    await Task.Delay(Math.Max(200, _config.PollIntervalMs), ct);
                    continue;
                }

                var sw = Stopwatch.StartNew();
                int failedChunks = 0;
                int succeededChunks = 0;

                foreach (var chunk in _readChunks)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        var bytes = await plc.ReadBytesAsync(
                            chunk.Area.ToS7DataType(),
                            chunk.Area == PlcMemoryArea.DB ? chunk.DbNumber : 0,
                            chunk.StartByte,
                            chunk.ByteLength,
                            ct);
                        DecodeChunk(chunk, bytes);
                        succeededChunks++;
                    }
                    catch (PlcException chunkEx) when (IsIsolatedBlockError(chunkEx, plc))
                    {
                        // Single DB/area read failure: isolate to this chunk without disconnecting healthy chunks
                        failedChunks++;
                        var msg = ErrorTranslator.TranslatePlcError(chunkEx);
                        foreach (var tag in chunk.Tags)
                        {
                            _tagHub.UpdateTag(tag.TagName, tag.PlcName, tag.S7Address, tag.DataType, null, TagQuality.Bad, msg);
                        }
                    }
                }
                sw.Stop();

                if (succeededChunks == 0 && failedChunks > 0)
                {
                    State = PlcConnectionState.Error;
                    LastMessage = $"已连接，但 {failedChunks} 个数据块读取失败（请检查 DB 号或优化块设置）";
                }
                else
                {
                    if (!hasLoggedConnected || consecutiveFailures > 0)
                    {
                        _logger.Info(_config.Name, $"PLC 通信已恢复正常（{_config.IpAddress}，{_config.Model.ToDisplayName()}）");
                        hasLoggedConnected = true;
                    }
                    consecutiveFailures = 0;
                    LastPollMs = sw.ElapsedMilliseconds;
                    LastMessage = failedChunks > 0
                        ? $"部分正常（耗时 {LastPollMs} ms，{failedChunks} 个块异常）"
                        : $"通信正常（耗时 {LastPollMs} ms）";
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
                CloseAndDisposePlc(ref plc);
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
                    // Manual reconnect resets failure counter so operator gets fresh fast attempts
                    consecutiveFailures = 0;
                }
            }
        }

        CloseAndDisposePlc(ref plc);
    }

    private static bool IsIsolatedBlockError(PlcException ex, Plc plc)
    {
        if (!plc.IsConnected) return false;
        if (ex.Message.Contains("81-04", StringComparison.OrdinalIgnoreCase)) return false;
        return ex.ErrorCode == ErrorCode.ReadData;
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

    private void DecodeChunk(DbReadChunk chunk, byte[] buffer)
    {
        foreach (var tag in chunk.Tags)
        {
            var relOffset = tag.ByteOffset - chunk.StartByte;
            var size = tag.ByteSize;

            if (relOffset < 0 || relOffset + size > buffer.Length)
            {
                _tagHub.UpdateTag(tag.TagName, tag.PlcName, tag.S7Address, tag.DataType, null, TagQuality.Bad, "读取缓冲区越界");
                continue;
            }

            try
            {
                object rawValue = DecodeValue(buffer.AsSpan(relOffset, size), tag.DataType, tag.BitOffset);
                object finalValue = ApplyScale(rawValue, tag.Scale);
                _tagHub.UpdateTag(tag.TagName, tag.PlcName, tag.S7Address, tag.DataType, finalValue, TagQuality.Good);
            }
            catch (Exception ex)
            {
                _tagHub.UpdateTag(tag.TagName, tag.PlcName, tag.S7Address, tag.DataType, null, TagQuality.Bad, $"解码失败：{ex.Message}");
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

    private static object ApplyScale(object rawValue, double scale)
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
            _ => rawValue
        };
    }

    /// <summary>
    /// 按 (存储区, DB 号) 分组并合并相邻地址，大幅减少单次轮询的 TCP 往返次数。
    /// </summary>
    public static List<DbReadChunk> BuildReadChunks(IReadOnlyList<TagConfig> tags)
    {
        var chunks = new List<DbReadChunk>();
        foreach (var group in tags.GroupBy(t => (t.Area, Db: t.Area == PlcMemoryArea.DB ? t.DbNumber : 0)))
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
            return (true, "内置仿真 PLC 已就绪，启动采集后将自动输出模拟数据。");
        }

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
            return (true, $"连接成功！PLC（{config.IpAddress}）响应耗时 {sw.ElapsedMilliseconds} ms");
        }
        catch (Exception ex)
        {
            return (false, ErrorTranslator.TranslatePlcError(ex));
        }
        finally
        {
            CloseAndDisposePlc(ref plc);
        }
    }

    private static void CloseAndDisposePlc(ref Plc? plc)
    {
        if (plc is null) return;
        try
        {
            plc.Close();
        }
        catch
        {
            // ignore close error
        }
        plc = null;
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
