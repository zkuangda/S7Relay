using S7Relay.Core.Models;
using S7Relay.Forwarding;

namespace S7Relay.Core.Services;

/// <summary>
/// Modbus 保持寄存器地址冲突检测与一键自动分配助手。
/// </summary>
public static class ModbusAddressHelper
{
    public const int MaxHoldingRegisters = 65536;

    public static bool IsValidHoldingRegisterAddress(int address, TagDataType dataType)
    {
        if (address < 0) return false;
        int startIdx = ModbusTcpForwarder.NormalizeHoldingRegisterIndex(address);
        int regCount = dataType.GetModbusRegisterCount();
        return startIdx >= 0 && startIdx + regCount <= MaxHoldingRegisters;
    }

    public static List<string> DetectConflicts(IEnumerable<TagConfig> tags)
    {
        var conflicts = new List<string>();
        var occupied = new Dictionary<int, string>();

        foreach (var tag in tags)
        {
            if (!tag.ModbusAddress.HasValue || tag.DataType == TagDataType.String)
                continue;

            int rawAddr = tag.ModbusAddress.Value;
            int startIdx = ModbusTcpForwarder.NormalizeHoldingRegisterIndex(rawAddr);
            int regCount = tag.DataType.GetModbusRegisterCount();

            if (rawAddr < 0 || startIdx < 0 || startIdx + regCount > MaxHoldingRegisters)
            {
                conflicts.Add($"点位 {tag.TagName} 的 Modbus 地址 {rawAddr} 超出保持寄存器范围（有效：0~40000 或 40001~105536）");
                continue;
            }

            for (int i = 0; i < regCount; i++)
            {
                int reg = startIdx + i;
                if (occupied.TryGetValue(reg, out var existingTag))
                {
                    int displayAddr = 40001 + reg;
                    conflicts.Add($"寄存器 {displayAddr} 冲突：{existingTag} 与 {tag.TagName} 地址重叠");
                }
                else
                {
                    occupied[reg] = tag.TagName;
                }
            }
        }

        return conflicts;
    }

    /// <summary>
    /// 从 startAddress（默认 40001）起为所有可映射点位自动分配连续且无冲突的保持寄存器地址。
    /// </summary>
    public static int AutoAssign(IEnumerable<TagConfig> tags, int startAddress = 40001)
    {
        int nextAddr = startAddress;
        int assigned = 0;

        foreach (var tag in tags)
        {
            if (tag.DataType == TagDataType.String)
            {
                tag.ModbusAddress = null;
                continue;
            }

            tag.ModbusAddress = nextAddr;
            nextAddr += tag.DataType.GetModbusRegisterCount();
            assigned++;
        }

        return assigned;
    }
}
