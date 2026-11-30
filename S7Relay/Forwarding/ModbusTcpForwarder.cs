using System.Buffers.Binary;
using System.Net;
using System.Runtime.InteropServices;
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
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly HashSet<int> _occupiedRegisters = new();
    private byte[] _activeUnitIds = [0, 1, 255];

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

    public async Task StartAsync(CancellationToken ct = default)
    {
        await _lifecycleLock.WaitAsync(ct);
        try
        {
            if (Status is ForwarderStatus.Running or ForwarderStatus.Starting) return;

            var cfg = _configProvider();
            Status = ForwarderStatus.Starting;
            StatusMessage = "正在启动...";

            try
            {
                var server = new ModbusTcpServer
                {
                    EnableRaisingEvents = false
                };

                // If configured UnitId is 0, keep FluentModbus in single-unit mode so UnitId=0 works.
                // Otherwise register configured UnitId (default 1) and standard 255 in multi-unit mode.
                if (cfg.UnitId == 0)
                {
                    _activeUnitIds = [0];
                }
                else
                {
                    var orderedUnits = new List<byte> { cfg.UnitId };
                    if (cfg.UnitId != 255) orderedUnits.Add(255);

                    var activeUnits = new List<byte>();
                    foreach (var uid in orderedUnits)
                    {
                        try
                        {
                            server.AddUnit(uid);
                            activeUnits.Add(uid);
                        }
                        catch
                        {
                            try
                            {
                                _ = server.GetHoldingRegisters(uid);
                                activeUnits.Add(uid);
                            }
                            catch
                            {
                                // Unit ID not supported in current server mode
                            }
                        }
                    }
                    if (activeUnits.Count == 0) activeUnits.Add(0);
                    _activeUnitIds = activeUnits.ToArray();
                }

                server.Start(new IPEndPoint(IPAddress.Any, cfg.Port));
                _server = server;
                _cts = new CancellationTokenSource();
                _syncTask = Task.Run(() => SyncLoopAsync(_cts.Token));

                Status = ForwarderStatus.Running;
                StatusMessage = $"监听端口 {cfg.Port}（UnitId：{cfg.UnitId}，字节序：{cfg.ByteOrder}）";
                _logger.Info(Name, $"Modbus TCP 服务已启动，端口：{cfg.Port}，UnitId：{cfg.UnitId}，字节序：{cfg.ByteOrder}");
            }
            catch (Exception ex)
            {
                Status = ForwarderStatus.Error;
                StatusMessage = ErrorTranslator.TranslatePortError(cfg.Port, ex);
                _logger.Error(Name, StatusMessage, ex);
                CleanupServer();
            }
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task StopAsync()
    {
        await _lifecycleLock.WaitAsync();
        try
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
        finally
        {
            _lifecycleLock.Release();
        }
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
        _occupiedRegisters.Clear();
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
        var rawTags = _tagsProvider();
        var mappedTags = new List<TagConfig>();
        for (int i = 0; i < rawTags.Count; i++)
        {
            var t = rawTags[i];
            if (t.ModbusAddress.HasValue && t.DataType != TagDataType.String)
                mappedTags.Add(t);
        }

        lock (server.Lock)
        {
            if (mappedTags.Count == 0 && _occupiedRegisters.Count == 0)
                return;

            var currentRegisters = new HashSet<int>();
            var writes = new List<(int RegIndex, ushort[] Words)>(mappedTags.Count);

            foreach (var tag in mappedTags)
            {
                int rawAddr = tag.ModbusAddress!.Value;
                if (rawAddr < 0) continue;

                int regIndex = NormalizeHoldingRegisterIndex(rawAddr);
                int regCount = tag.DataType.GetModbusRegisterCount();
                if (regIndex < 0 || regIndex + regCount > ModbusAddressHelper.MaxHoldingRegisters)
                    continue;

                for (int i = 0; i < regCount; i++) currentRegisters.Add(regIndex + i);

                if (!_tagHub.TryGet(tag.TagName, out var runtime) || runtime is null)
                    continue;

                if (runtime.Quality is TagQuality.Disconnected or TagQuality.Bad or TagQuality.NotStarted)
                {
                    if (cfg.ClearRegistersOnDisconnect)
                    {
                        writes.Add((regIndex, new ushort[regCount]));
                    }
                    continue;
                }

                if (runtime.Value is null) continue;

                try
                {
                    var packed = PackToRegisters(runtime.Value, tag.DataType, cfg.ByteOrder);
                    writes.Add((regIndex, packed));
                }
                catch
                {
                    // Isolate single malformed tag value so remaining registers continue updating
                }
            }

            var staleIndices = _occupiedRegisters.Where(idx => !currentRegisters.Contains(idx)).ToList();

            // Write registers in standard Modbus Big-Endian wire byte order across all active unit IDs
            foreach (var uid in _activeUnitIds)
            {
                var regBytes = MemoryMarshal.AsBytes(server.GetHoldingRegisters(uid));
                int maxRegs = regBytes.Length / 2;

                foreach (var (regIndex, words) in writes)
                {
                    if (regIndex < 0 || regIndex + words.Length > maxRegs) continue;
                    for (int i = 0; i < words.Length; i++)
                    {
                        BinaryPrimitives.WriteUInt16BigEndian(regBytes.Slice((regIndex + i) * 2, 2), words[i]);
                    }
                }

                foreach (var staleIdx in staleIndices)
                {
                    if (staleIdx >= 0 && staleIdx < maxRegs)
                    {
                        regBytes[staleIdx * 2] = 0;
                        regBytes[staleIdx * 2 + 1] = 0;
                    }
                }
            }

            _occupiedRegisters.Clear();
            foreach (var idx in currentRegisters) _occupiedRegisters.Add(idx);
        }
    }

    /// <summary>
    /// 支持标准 40001 起始地址或 0 起始偏移地址。
    /// </summary>
    public static int NormalizeHoldingRegisterIndex(int modbusAddress)
    {
        return modbusAddress >= 40001 ? modbusAddress - 40001 : modbusAddress;
    }

    private static bool TryGetFiniteDouble(object value, out double result)
    {
        try
        {
            result = Convert.ToDouble(value);
            return double.IsFinite(result);
        }
        catch
        {
            result = 0;
            return false;
        }
    }

    /// <summary>
    /// 将点位值编码为 1 或 2 个 16 位保持寄存器（遵循所选 32 位字节序）。
    /// </summary>
    public static ushort[] PackToRegisters(object value, TagDataType dataType, ModbusByteOrder byteOrder)
    {
        switch (dataType)
        {
            case TagDataType.Bool:
                try
                {
                    bool b = Convert.ToBoolean(value);
                    return [b ? (ushort)1 : (ushort)0];
                }
                catch
                {
                    return [0];
                }

            case TagDataType.Byte:
                return TryGetFiniteDouble(value, out double bVal)
                    ? [Convert.ToUInt16(Math.Clamp(bVal, 0, 255))]
                    : [0];

            case TagDataType.Word:
                return TryGetFiniteDouble(value, out double wVal)
                    ? [Convert.ToUInt16(Math.Clamp(wVal, 0, ushort.MaxValue))]
                    : [0];

            case TagDataType.Int:
            {
                if (!TryGetFiniteDouble(value, out double i16Val)) return [0];
                short s = Convert.ToInt16(Math.Clamp(i16Val, short.MinValue, short.MaxValue));
                return [unchecked((ushort)s)];
            }

            case TagDataType.DWord:
            {
                if (!TryGetFiniteDouble(value, out double u32Val)) return [0, 0];
                uint u = Convert.ToUInt32(Math.Clamp(u32Val, 0, uint.MaxValue));
                Span<byte> buf = stackalloc byte[4];
                BinaryPrimitives.WriteUInt32BigEndian(buf, u);
                return Reorder32BitToRegisters(buf, byteOrder);
            }

            case TagDataType.DInt:
            {
                if (!TryGetFiniteDouble(value, out double i32Val)) return [0, 0];
                int i = Convert.ToInt32(Math.Clamp(i32Val, int.MinValue, int.MaxValue));
                Span<byte> buf = stackalloc byte[4];
                BinaryPrimitives.WriteInt32BigEndian(buf, i);
                return Reorder32BitToRegisters(buf, byteOrder);
            }

            case TagDataType.Real:
            {
                float f;
                try
                {
                    f = value is float fv ? fv : Convert.ToSingle(value);
                }
                catch
                {
                    f = 0f;
                }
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
