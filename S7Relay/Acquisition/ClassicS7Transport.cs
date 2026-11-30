using S7.Net;
using S7Relay.Core;
using S7Relay.Core.Models;
using S7Relay.Core.Services;

namespace S7Relay.Acquisition;

/// <summary>
/// 传统 S7 协议（0x32 PUT/GET 绝对地址）传输实现。
/// 适用于 S7-200 SMART / S7-300 / S7-400 及已开启 PUT/GET 与非优化块的 S7-1200 / S7-1500。
/// </summary>
internal sealed class ClassicS7Transport : IPlcTransport
{
    private readonly PlcConfig _config;
    private readonly List<DbReadChunk> _readChunks;
    private readonly List<TagConfig> _unsupportedSymbolicTags;
    private Plc? _plc;

    public string ProtocolLabel => "传统 S7";
    public bool IsConnected => _plc is { IsConnected: true };

    public ClassicS7Transport(PlcConfig config, IReadOnlyList<TagConfig> tags)
    {
        _config = config;
        var classicTags = tags.Where(t => !t.IsSymbolic).ToList();
        _unsupportedSymbolicTags = tags.Where(t => t.IsSymbolic).ToList();
        _readChunks = S7Poller.BuildReadChunks(classicTags);
    }

    public async Task ConnectAsync(CancellationToken ct)
    {
        CloseAndDisposePlc();

        var plc = new Plc(_config.Model.ToS7CpuType(), _config.IpAddress, _config.Rack, _config.Slot)
        {
            ReadTimeout = Math.Max(500, _config.ReadTimeoutMs),
            WriteTimeout = Math.Max(500, _config.ReadTimeoutMs)
        };

        using var openTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        openTimeoutCts.CancelAfter(Math.Clamp(_config.ReadTimeoutMs, 1000, 15000));
        try
        {
            await plc.OpenAsync(openTimeoutCts.Token);
            _plc = plc;
        }
        catch
        {
            try { plc.Close(); } catch { }
            throw;
        }
    }

    public async Task<PollCycleOutcome> PollOnceAsync(TagHub tagHub, CancellationToken ct)
    {
        var plc = _plc ?? throw new InvalidOperationException("传统 S7 通道尚未连接。");

        int succeeded = 0;
        int failed = 0;

        foreach (var symTag in _unsupportedSymbolicTags)
        {
            failed++;
            tagHub.UpdateTag(
                symTag.TagName,
                symTag.PlcName,
                symTag.S7Address,
                symTag.DataType,
                null,
                TagQuality.Bad,
                "传统 S7 协议不支持符号寻址，请将 PLC 协议切换为「S7CommPlus」或「智能自动选择」");
        }

        foreach (var chunk in _readChunks)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var readTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                readTimeoutCts.CancelAfter(Math.Clamp(_config.ReadTimeoutMs, 500, 30000));

                var bytes = await plc.ReadBytesAsync(
                    chunk.Area.ToS7DataType(),
                    chunk.Area == PlcMemoryArea.DB ? chunk.DbNumber : 0,
                    chunk.StartByte,
                    chunk.ByteLength,
                    readTimeoutCts.Token);
                var (chunkOk, chunkFail) = DecodeChunk(chunk, bytes, tagHub);
                succeeded += chunkOk;
                failed += chunkFail;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException($"读取数据块超时（>{_config.ReadTimeoutMs} ms）");
            }
            catch (PlcException chunkEx) when (IsIsolatedBlockError(chunkEx, plc))
            {
                failed += chunk.Tags.Count;
                var msg = ErrorTranslator.TranslatePlcError(chunkEx);
                foreach (var tag in chunk.Tags)
                {
                    tagHub.UpdateTag(tag.TagName, tag.PlcName, tag.S7Address, tag.DataType, null, TagQuality.Bad, msg);
                }
            }
        }

        string? warning = failed > 0
            ? (_unsupportedSymbolicTags.Count > 0 && _readChunks.Count == 0
                ? "当前为传统 S7 协议，无法读取符号点位"
                : $"{failed} 个点位读取或解码失败（请检查 DB 号或改用 S7CommPlus 协议）")
            : null;

        return new PollCycleOutcome(succeeded, failed, warning);
    }

    private static bool IsIsolatedBlockError(PlcException ex, Plc plc)
    {
        if (!plc.IsConnected) return false;
        if (ex.Message.Contains("81-04", StringComparison.OrdinalIgnoreCase)) return false;
        return ex.ErrorCode == ErrorCode.ReadData;
    }

    private static (int Succeeded, int Failed) DecodeChunk(DbReadChunk chunk, byte[] buffer, TagHub tagHub)
    {
        int ok = 0;
        int fail = 0;
        foreach (var tag in chunk.Tags)
        {
            var relOffset = tag.ByteOffset - chunk.StartByte;
            var size = tag.ByteSize;

            if (relOffset < 0 || relOffset + size > buffer.Length)
            {
                tagHub.UpdateTag(tag.TagName, tag.PlcName, tag.S7Address, tag.DataType, null, TagQuality.Bad, "读取缓冲区越界");
                fail++;
                continue;
            }

            try
            {
                object rawValue = S7Poller.DecodeValue(buffer.AsSpan(relOffset, size), tag.DataType, tag.BitOffset);
                object finalValue = S7Poller.ApplyScale(rawValue, tag.Scale);
                tagHub.UpdateTag(tag.TagName, tag.PlcName, tag.S7Address, tag.DataType, finalValue, TagQuality.Good);
                ok++;
            }
            catch (Exception ex)
            {
                tagHub.UpdateTag(tag.TagName, tag.PlcName, tag.S7Address, tag.DataType, null, TagQuality.Bad, $"解码失败：{ex.Message}");
                fail++;
            }
        }
        return (ok, fail);
    }

    private void CloseAndDisposePlc()
    {
        if (_plc is null) return;
        try { _plc.Close(); } catch { }
        _plc = null;
    }

    public ValueTask DisposeAsync()
    {
        CloseAndDisposePlc();
        return ValueTask.CompletedTask;
    }
}
