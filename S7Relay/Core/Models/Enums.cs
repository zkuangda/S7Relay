using S7.Net;

namespace S7Relay.Core.Models;

public enum PlcModel
{
    S7200Smart,
    S7300,
    S7400,
    S71200,
    S71500,
    Simulator
}

public enum PlcMemoryArea
{
    DB,
    M,
    I,
    Q
}

public enum TagDataType
{
    Bool,
    Byte,
    Word,
    Int,
    DWord,
    DInt,
    Real,
    String
}

public enum TagQuality
{
    NotStarted,
    Good,
    Bad,
    Disconnected
}

public enum ModbusByteOrder
{
    ABCD,
    CDAB,
    BADC,
    DCBA
}

public enum ForwarderStatus
{
    Stopped,
    Starting,
    Running,
    Error
}

public enum PlcConnectionState
{
    Disconnected,
    Connecting,
    Connected,
    Reconnecting,
    Error
}

public static class EnumHelpers
{
    public static CpuType ToS7CpuType(this PlcModel model) => model switch
    {
        PlcModel.S7200Smart => CpuType.S7200Smart,
        PlcModel.S7300 => CpuType.S7300,
        PlcModel.S7400 => CpuType.S7400,
        PlcModel.S71200 => CpuType.S71200,
        PlcModel.S71500 => CpuType.S71500,
        _ => CpuType.S71200
    };

    public static (short Rack, short Slot) GetDefaultRackSlot(this PlcModel model) => model switch
    {
        PlcModel.S7200Smart => (0, 1),
        PlcModel.S7300 => (0, 2),
        PlcModel.S7400 => (0, 2),
        PlcModel.S71200 => (0, 1),
        PlcModel.S71500 => (0, 1),
        _ => (0, 1)
    };

    public static DataType ToS7DataType(this PlcMemoryArea area) => area switch
    {
        PlcMemoryArea.M => DataType.Memory,
        PlcMemoryArea.I => DataType.Input,
        PlcMemoryArea.Q => DataType.Output,
        _ => DataType.DataBlock
    };

    public static string ToDisplayName(this PlcModel model) => model switch
    {
        PlcModel.S7200Smart => "S7-200 SMART",
        PlcModel.S7300 => "S7-300",
        PlcModel.S7400 => "S7-400",
        PlcModel.S71200 => "S7-1200",
        PlcModel.S71500 => "S7-1500",
        PlcModel.Simulator => "内置仿真 PLC（离线联调）",
        _ => model.ToString()
    };

    public static string GetSetupHint(this PlcModel model) => model switch
    {
        PlcModel.S71200 or PlcModel.S71500 => "提示：需在博途中关闭 DB 块的“优化的块访问”，并在 CPU 属性中勾选“允许来自远程对象的 PUT/GET 通信访问”。",
        PlcModel.S7200Smart => "提示：S7-200 SMART 默认 Rack=0, Slot=1，V 区对应 DB1。",
        PlcModel.S7300 or PlcModel.S7400 => "提示：S7-300/400 默认 Rack=0, Slot=2，请按实际硬件组态调整。",
        PlcModel.Simulator => "提示：无需真实 PLC 硬件，内置模拟信号源（正弦波、计数器、翻转 Bool、字符串），适合离厂前联调上位机。",
        _ => string.Empty
    };

    public static int GetByteSize(this TagDataType dataType, int stringLength = 32) => dataType switch
    {
        TagDataType.Bool => 1,
        TagDataType.Byte => 1,
        TagDataType.Word => 2,
        TagDataType.Int => 2,
        TagDataType.DWord => 4,
        TagDataType.DInt => 4,
        TagDataType.Real => 4,
        TagDataType.String => Math.Clamp(stringLength, 1, 254) + 2,
        _ => 2
    };

    public static int GetModbusRegisterCount(this TagDataType dataType) => dataType switch
    {
        TagDataType.DWord or TagDataType.DInt or TagDataType.Real => 2,
        _ => 1
    };

    public static string ToChineseText(this TagQuality quality) => quality switch
    {
        TagQuality.Good => "正常",
        TagQuality.Bad => "读取异常",
        TagQuality.Disconnected => "通信中断",
        TagQuality.NotStarted => "未启动",
        _ => "未知"
    };

    public static string ToChineseText(this ForwarderStatus status) => status switch
    {
        ForwarderStatus.Stopped => "已停止",
        ForwarderStatus.Starting => "启动中",
        ForwarderStatus.Running => "运行中",
        ForwarderStatus.Error => "异常",
        _ => "未知"
    };

    public static string ToChineseText(this PlcConnectionState state) => state switch
    {
        PlcConnectionState.Connected => "在线",
        PlcConnectionState.Connecting => "连接中",
        PlcConnectionState.Reconnecting => "重连中",
        PlcConnectionState.Error => "异常",
        PlcConnectionState.Disconnected => "离线",
        _ => "未知"
    };
}
