using S7.Net;

namespace S7Relay.Core.Models;

public enum PlcModel
{
    S7200Smart,
    S7300,
    S7400,
    S71200,
    S71500,
    GenericOpcUa,
    Simulator
}

public enum PlcProtocolMode
{
    Auto,
    S7CommPlus,
    S7Classic,
    OpcUa
}

public enum S7PlusSecurityPolicy
{
    Auto,
    Tls,
    LegacyChallenge,
    Plaintext
}

public enum OpcUaSecurityMode
{
    Auto,
    None,
    Sign,
    SignAndEncrypt
}

public enum TagAddressingMode
{
    ClassicOffset,
    Symbolic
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
        PlcModel.GenericOpcUa => "通用 OPC UA 设备（任意 OPC UA Server）",
        PlcModel.Simulator => "内置仿真 PLC（离线联调）",
        _ => model.ToString()
    };

    public static bool SupportsS7CommPlus(this PlcModel model) =>
        model is PlcModel.S71200 or PlcModel.S71500;

    public static bool SupportsOpcUa(this PlcModel model) =>
        model is PlcModel.S71200 or PlcModel.S71500 or PlcModel.GenericOpcUa;

    public static bool SupportsOnlineBrowse(this PlcModel model) =>
        model.SupportsS7CommPlus() || model == PlcModel.GenericOpcUa || model == PlcModel.Simulator;

    public static PlcProtocolMode NormalizeProtocol(this PlcModel model, PlcProtocolMode requested)
    {
        if (model == PlcModel.GenericOpcUa) return PlcProtocolMode.OpcUa;
        if (model.SupportsS7CommPlus()) return requested;
        return PlcProtocolMode.S7Classic;
    }

    public static string ToDisplayName(this PlcProtocolMode mode) => mode switch
    {
        PlcProtocolMode.Auto => "智能自动选择（推荐：优先 S7CommPlus 免配置）",
        PlcProtocolMode.S7CommPlus => "S7CommPlus 协议（免 PUT/GET · 支持优化块与符号）",
        PlcProtocolMode.S7Classic => "传统 S7 协议（PUT/GET 绝对地址）",
        PlcProtocolMode.OpcUa => "OPC UA Client（标准工业协议 · 适用加密/跨品牌设备）",
        _ => mode.ToString()
    };

    public static string ToShortBadge(this PlcProtocolMode mode) => mode switch
    {
        PlcProtocolMode.Auto => "双协议自动",
        PlcProtocolMode.S7CommPlus => "S7CommPlus",
        PlcProtocolMode.S7Classic => "传统 S7",
        PlcProtocolMode.OpcUa => "OPC UA",
        _ => mode.ToString()
    };

    public static string ToDisplayName(this S7PlusSecurityPolicy policy) => policy switch
    {
        S7PlusSecurityPolicy.Auto => "自动协商（TLS 1.3 → 旧版 Challenge → 明文）",
        S7PlusSecurityPolicy.Tls => "强制 TLS 1.3（TIA V17+ 新固件）",
        S7PlusSecurityPolicy.LegacyChallenge => "旧版 Challenge（TIA V14~V16 固件）",
        S7PlusSecurityPolicy.Plaintext => "明文模式（早期 V2.2 固件）",
        _ => policy.ToString()
    };

    public static string ToDisplayName(this OpcUaSecurityMode mode) => mode switch
    {
        OpcUaSecurityMode.Auto => "自动协商（优先加密签名，必要时回退 None）",
        OpcUaSecurityMode.None => "无安全策略（None）",
        OpcUaSecurityMode.Sign => "仅签名（Sign）",
        OpcUaSecurityMode.SignAndEncrypt => "签名并加密（SignAndEncrypt）",
        _ => mode.ToString()
    };

    public static string GetSetupHint(this PlcModel model) =>
        model.GetSetupHint(model == PlcModel.GenericOpcUa
            ? PlcProtocolMode.OpcUa
            : (model.SupportsS7CommPlus() ? PlcProtocolMode.Auto : PlcProtocolMode.S7Classic));

    public static string GetSetupHint(this PlcModel model, PlcProtocolMode protocol) => model switch
    {
        PlcModel.GenericOpcUa => "提示：标准 OPC UA Client 采集模式，支持任意 OPC UA Server（西门子、Kepware、汇川、倍福等）。默认端口 4840，点位请通过「在线浏览」导入或填写 NodeId（如 ns=3;s=\"DB1\".\"Temp\"）。",
        PlcModel.S71200 or PlcModel.S71500 => protocol switch
        {
            PlcProtocolMode.S7CommPlus => "提示：免改 PLC 组态！无需勾选 PUT/GET，也无需关闭优化块访问；支持“在线浏览 PLC”导入符号点位及自动映射非优化块绝对地址。若 PLC 设置了访问保护密码请在下方填写。",
            PlcProtocolMode.Auto => "提示：推荐模式！优先走 S7CommPlus（免 PUT/GET，TLS/旧版固件自动握手），若目标仅支持经典 0x32 协议且无符号点位则自动回退传统 S7。",
            PlcProtocolMode.OpcUa => "提示：通过 PLC 内置 OPC UA Server 采集（默认端口 4840），适合已开启严格访问保护且厂家仅开放 OPC UA 接口的场景；点位请使用「在线浏览」导入 NodeId。",
            _ => "提示：传统模式需在博途中关闭 DB 块的“优化的块访问”，并在 CPU 属性中勾选“允许来自远程对象的 PUT/GET 通信访问”。"
        },
        PlcModel.S7200Smart => "提示：S7-200 SMART 仅支持传统 S7 协议，默认 Rack=0, Slot=1，V 区对应 DB1。",
        PlcModel.S7300 or PlcModel.S7400 => "提示：S7-300/400 仅支持传统 S7 协议，默认 Rack=0, Slot=2，请按实际硬件组态调整。",
        PlcModel.Simulator => "提示：无需真实 PLC 硬件，内置模拟信号源（同时支持传统地址与符号路径点位），适合离厂前联调上位机。",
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
