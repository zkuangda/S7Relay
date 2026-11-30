using System.Buffers.Binary;
using System.Net;
using FluentModbus;
using S7Relay.Core;
using S7Relay.Core.Models;
using S7Relay.Core.Services;

namespace S7Relay.Forwarding;

/// <summary>
/// 模块 1：基于 FluentModbus 的 Modbus TCP Server。
/// 将 TagHub 中配置了 Modbus 映射地址的点位周期性同步到保持寄存器（4xxxx），
/// 支持 Int16/UInt16（1 寄存器）、Int32/UInt32/Float（2 寄存器）及 ABCD/CDAB/BADC/DCBA 字节序。
/// </summary>
public sealed class ModbusTcpForwarder : IForwarder
{
    private readonly TagHub _tagHub;
    private readonly Func<ModbusTcpConfig> _configProvider;
    private readonly Func<IReadOnlyList<TagConfig>> _tagsProvider;
    private readonly AppLogger _logger;

    private ModbusTcpServer? _server;
    private CancellationTokenSource? _cts;
    private Task? _syncTask;

    public string Name => "Modbus TCP";

    public bool IsEnabled
    {
        get => _configProvider().IsEnabled;
        set => _configProvider().IsEnabled = value;
    }

    public ForwarderStatus Status { get; private set; } = ForwarderStatus.Stopped;
    public string StatusMessage { get; private set; } = "已停止";

    public ModbusTcpForwarder(
        TagHub tagHub,
        Func<ModbusTcpConfig> configProvider,
        Func<IReadOnlyList<TagConfig>> tagsProvider,
        AppLogger logger)
    {
        _tagHub = tagHub;
        _configProvider = configProvider;
        _tagsProvider = tagsProvider;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken ct = default)
    {
        if (Status == ForwarderStatus.Running) return Task.CompletedTask;

        var cfg = _configProvider();
        Status = ForwarderStatus.Starting;
        StatusMessage = "正在启动...";

        try
        {
            var server = new ModbusTcpServer
            {
                EnableRaisingEvents = false
            };

            server.Start(new IPEndPoint(IPAddress.Any, cfg.Port));
            _server = server;
            _cts = new CancellationTokenSource();
            _syncTask = Task.Run(() => SyncLoopAsync(_cts.Token));

            Status = ForwarderStatus.Running;
            StatusMessage = $"监听端口 {cfg.Port}（字节序：{cfg.ByteOrder}）";
            _logger.Info(Name, $"Modbus TCP 服务已启动，端口：{cfg.Port}，字节序：{cfg.ByteOrder}");
        }
        catch (Exception ex)
        {
            Status = ForwarderStatus.Error;
            StatusMessage = ErrorTranslator.TranslatePortError(cfg.Port, ex);
            _logger.Error(Name, StatusMessage, ex);
            CleanupServer();
        }

        return Task.CompletedTask;
    }

    public async Task StopAsync()
    {
        if (_cts is not null)
        {
            try
            {
                await _cts.CancelAsync();
                if (_syncTask is not null)
                {
                    await _syncTask.WaitAsync(TimeSpan.FromSeconds(3));
                }
            }
            catch
            {
                // ignore
            }
            _cts.Dispose();
            _cts = null;
            _syncTask = null;
        }

        if (_server is not null)
        {
            CleanupServer();
            _logger.Info(Name, "Modbus TCP 服务已停止");
        }

        Status = ForwarderStatus.Stopped;
        StatusMessage = "已停止";
    }

    private void CleanupServer()
    {
        try
        {
            _server?.Stop();
            _server?.Dispose();
        }
        catch
        {
            // ignore
        }
        _server = null;
    }

    private async Task SyncLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                SyncRegistersOnce();
            }
            catch (Exception ex)
            {
                _logger.Warn(Name, $"刷新保持寄存器时出现异常：{ex.Message}");
            }

            var interval = Math.Clamp(_configProvider().RefreshIntervalMs, 50, 5000);
            try
            {
                await Task.Delay(interval, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private void SyncRegistersOnce()
    {
        var server = _server;
        if (server is null) return;

        var cfg = _configProvider();
        var mappedTags = _tagsProvider().Where(t => t.ModbusAddress.HasValue).ToList();
        if (mappedTags.Count == 0) return;

        lock (server.Lock)
        {
            var registers = server.GetHoldingRegisters();

            foreach (var tag in mappedTags)
            {
                if (tag.DataType == TagDataType.String) continue;
                if (!_tagHub.TryGet(tag.TagName, out var runtime) || runtime is null)
                    continue;

                int regIndex = NormalizeHoldingRegisterIndex(tag.ModbusAddress!.Value);
                int regCount = tag.DataType.GetModbusRegisterCount();
                if (regIndex < 0 || regIndex + regCount > registers.Length)
                    continue;

                if (runtime.Quality is TagQuality.Disconnected or TagQuality.Bad)
                {
                    if (cfg.ClearRegistersOnDisconnect)
                    {
                        for (int i = 0; i < regCount; i++) registers[regIndex + i] = 0;
                    }
                    continue;
                }

                if (runtime.Value is null) continue;

                var packed = PackToRegisters(runtime.Value, tag.DataType, cfg.ByteOrder);
                for (int i = 0; i < packed.Length; i++)
                {
                    registers[regIndex + i] = unchecked((short)packed[i]);
                }
            }
        }
    }

    /// <summary>
    /// 支持标准 40001 起始地址或 0 起始偏移地址。
    /// </summary>
    public static int NormalizeHoldingRegisterIndex(int modbusAddress)
    {
        return modbusAddress >= 40001 ? modbusAddress - 40001 : modbusAddress;
    }

    /// <summary>
    /// 将点位值编码为 1 或 2 个 16 位保持寄存器（遵循所选 32 位字节序）。
    /// </summary>
    public static ushort[] PackToRegisters(object value, TagDataType dataType, ModbusByteOrder byteOrder)
    {
        switch (dataType)
        {
            case TagDataType.Bool:
                bool b = Convert.ToBoolean(value);
                return [b ? (ushort)1 : (ushort)0];

            case TagDataType.Byte:
                return [Convert.ToUInt16(Math.Clamp(Convert.ToDouble(value), 0, 255))];

            case TagDataType.Word:
                return [Convert.ToUInt16(Math.Clamp(Convert.ToDouble(value), 0, ushort.MaxValue))];

            case TagDataType.Int:
                short s = Convert.ToInt16(Math.Clamp(Convert.ToDouble(value), short.MinValue, short.MaxValue));
                return [unchecked((ushort)s)];

            case TagDataType.DWord:
            {
                uint u = Convert.ToUInt32(Math.Clamp(Convert.ToDouble(value), 0, uint.MaxValue));
                Span<byte> buf = stackalloc byte[4];
                BinaryPrimitives.WriteUInt32BigEndian(buf, u);
                return Reorder32BitToRegisters(buf, byteOrder);
            }

            case TagDataType.DInt:
            {
                int i = Convert.ToInt32(Math.Clamp(Convert.ToDouble(value), int.MinValue, int.MaxValue));
                Span<byte> buf = stackalloc byte[4];
                BinaryPrimitives.WriteInt32BigEndian(buf, i);
                return Reorder32BitToRegisters(buf, byteOrder);
            }

            case TagDataType.Real:
            {
                float f = Convert.ToSingle(value);
                Span<byte> buf = stackalloc byte[4];
                BinaryPrimitives.WriteSingleBigEndian(buf, f);
                return Reorder32BitToRegisters(buf, byteOrder);
            }

            default:
                return [0];
        }
    }

    private static ushort[] Reorder32BitToRegisters(ReadOnlySpan<byte> abcd, ModbusByteOrder byteOrder)
    {
        byte a = abcd[0], b = abcd[1], c = abcd[2], d = abcd[3];
        Span<byte> ordered = byteOrder switch
        {
            ModbusByteOrder.ABCD => [a, b, c, d],
            ModbusByteOrder.CDAB => [c, d, a, b],
            ModbusByteOrder.BADC => [b, a, d, c],
            ModbusByteOrder.DCBA => [d, c, b, a],
            _ => [a, b, c, d]
        };

        ushort reg0 = BinaryPrimitives.ReadUInt16BigEndian(ordered[..2]);
        ushort reg1 = BinaryPrimitives.ReadUInt16BigEndian(ordered[2..]);
        return [reg0, reg1];
    }
}
