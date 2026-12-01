using System.Globalization;

namespace S7Relay.Core.Models;

public class PlcConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "PLC_1";
    public string IpAddress { get; set; } = "192.168.0.1";
    public PlcModel Model { get; set; } = PlcModel.S71200;
    public PlcProtocolMode Protocol { get; set; } = PlcProtocolMode.Auto;
    public S7PlusSecurityPolicy SecurityPolicy { get; set; } = S7PlusSecurityPolicy.Auto;
    public int OpcUaPort { get; set; } = 4840;
    public string OpcUaEndpointUrl { get; set; } = string.Empty;
    public OpcUaSecurityMode OpcUaSecurityMode { get; set; } = OpcUaSecurityMode.Auto;
    public string PlcUsername { get; set; } = string.Empty;
    public string PlcPassword { get; set; } = string.Empty;
    public short Rack { get; set; } = 0;
    public short Slot { get; set; } = 1;
    public int PollIntervalMs { get; set; } = 500;
    public int ReadTimeoutMs { get; set; } = 3000;
    public bool IsEnabled { get; set; } = true;

    public PlcProtocolMode EffectiveProtocol => Model.NormalizeProtocol(Protocol);

    public string GetResolvedOpcUaEndpointUrl()
    {
        if (!string.IsNullOrWhiteSpace(OpcUaEndpointUrl))
        {
            return OpcUaEndpointUrl.Trim();
        }
        var host = string.IsNullOrWhiteSpace(IpAddress) ? "127.0.0.1" : IpAddress.Trim();
        int port = Math.Clamp(OpcUaPort <= 0 ? 4840 : OpcUaPort, 1, 65535);
        return $"opc.tcp://{host}:{port}";
    }

    public PlcConfig Clone() => new()
    {
        Id = Id,
        Name = Name,
        IpAddress = IpAddress,
        Model = Model,
        Protocol = Protocol,
        SecurityPolicy = SecurityPolicy,
        OpcUaPort = OpcUaPort,
        OpcUaEndpointUrl = OpcUaEndpointUrl,
        OpcUaSecurityMode = OpcUaSecurityMode,
        PlcUsername = PlcUsername,
        PlcPassword = PlcPassword,
        Rack = Rack,
        Slot = Slot,
        PollIntervalMs = PollIntervalMs,
        ReadTimeoutMs = ReadTimeoutMs,
        IsEnabled = IsEnabled
    };
}

public class TagConfig
{
    public string TagName { get; set; } = string.Empty;
    public string PlcName { get; set; } = string.Empty;
    public TagAddressingMode AddressingMode { get; set; } = TagAddressingMode.ClassicOffset;
    public string SymbolPath { get; set; } = string.Empty;
    public PlcMemoryArea Area { get; set; } = PlcMemoryArea.DB;
    public int DbNumber { get; set; } = 1;
    public int ByteOffset { get; set; } = 0;
    public int BitOffset { get; set; } = 0;
    public TagDataType DataType { get; set; } = TagDataType.Real;
    public int StringLength { get; set; } = 32;
    public double Scale { get; set; } = 1.0;
    public int? ModbusAddress { get; set; }
    public string Description { get; set; } = string.Empty;

    public bool IsSymbolic => AddressingMode == TagAddressingMode.Symbolic;

    public string S7Address => IsSymbolic && !string.IsNullOrWhiteSpace(SymbolPath)
        ? SymbolPath.Trim()
        : FormatS7Address(Area, DbNumber, ByteOffset, BitOffset, DataType, StringLength);

    public string OffsetText => IsSymbolic
        ? SymbolPath.Trim()
        : (DataType == TagDataType.Bool ? $"{ByteOffset}.{BitOffset}" : ByteOffset.ToString());

    public int ByteSize => DataType.GetByteSize(StringLength);

    public static string FormatS7Address(int dbNumber, int byteOffset, int bitOffset, TagDataType dataType)
        => FormatS7Address(PlcMemoryArea.DB, dbNumber, byteOffset, bitOffset, dataType, 32);

    public static string FormatS7Address(PlcMemoryArea area, int dbNumber, int byteOffset, int bitOffset, TagDataType dataType, int stringLength = 32)
    {
        if (area == PlcMemoryArea.DB)
        {
            return dataType switch
            {
                TagDataType.Bool => $"DB{dbNumber}.DBX{byteOffset}.{bitOffset}",
                TagDataType.Byte => $"DB{dbNumber}.DBB{byteOffset}",
                TagDataType.Word or TagDataType.Int => $"DB{dbNumber}.DBW{byteOffset}",
                TagDataType.DWord or TagDataType.DInt or TagDataType.Real => $"DB{dbNumber}.DBD{byteOffset}",
                TagDataType.String => $"DB{dbNumber}.STRING{byteOffset}[{Math.Clamp(stringLength, 1, 254)}]",
                _ => $"DB{dbNumber}.DBW{byteOffset}"
            };
        }

        string p = area.ToString(); // M / I / Q
        return dataType switch
        {
            TagDataType.Bool => $"{p}{byteOffset}.{bitOffset}",
            TagDataType.Byte => $"{p}B{byteOffset}",
            TagDataType.Word or TagDataType.Int => $"{p}W{byteOffset}",
            TagDataType.DWord or TagDataType.DInt or TagDataType.Real => $"{p}D{byteOffset}",
            TagDataType.String => $"{p}B{byteOffset}[{Math.Clamp(stringLength, 1, 254)}]",
            _ => $"{p}W{byteOffset}"
        };
    }

    public static bool TryParseOffset(string offsetText, TagDataType dataType, out int byteOffset, out int bitOffset)
    {
        byteOffset = 0;
        bitOffset = 0;
        if (string.IsNullOrWhiteSpace(offsetText))
            return false;

        var trimmed = offsetText.Trim();
        if (dataType == TagDataType.Bool)
        {
            var parts = trimmed.Split('.');
            if (parts.Length == 2
                && int.TryParse(parts[0], out byteOffset) && byteOffset >= 0
                && int.TryParse(parts[1], out bitOffset) && bitOffset >= 0 && bitOffset <= 7)
            {
                return true;
            }
            if (parts.Length == 1 && int.TryParse(parts[0], out byteOffset) && byteOffset >= 0)
            {
                bitOffset = 0;
                return true;
            }
            return false;
        }

        // Allow integer "4" or TIA Portal "4.0" for non-bool types; reject malformed suffixes like "4.5" or "4.abc"
        var dotIdx = trimmed.IndexOf('.');
        if (dotIdx < 0)
        {
            return int.TryParse(trimmed, out byteOffset) && byteOffset >= 0;
        }

        var bytePart = trimmed[..dotIdx];
        var fracPart = trimmed[(dotIdx + 1)..];
        return fracPart == "0" && int.TryParse(bytePart, out byteOffset) && byteOffset >= 0;
    }

    public TagConfig Clone() => new()
    {
        TagName = TagName,
        PlcName = PlcName,
        AddressingMode = AddressingMode,
        SymbolPath = SymbolPath,
        Area = Area,
        DbNumber = DbNumber,
        ByteOffset = ByteOffset,
        BitOffset = BitOffset,
        DataType = DataType,
        StringLength = StringLength,
        Scale = Scale,
        ModbusAddress = ModbusAddress,
        Description = Description
    };
}

public class TagRuntimeData
{
    public string TagName { get; set; } = string.Empty;
    public string PlcName { get; set; } = string.Empty;
    public string S7Address { get; set; } = string.Empty;
    public TagDataType DataType { get; set; }
    public object? Value { get; set; }
    public TagQuality Quality { get; set; } = TagQuality.NotStarted;
    public DateTime UpdateTime { get; set; } = DateTime.Now;
    public string? ErrorMessage { get; set; }

    public string FormattedValue
    {
        get
        {
            if (Value is null) return "--";
            return Value switch
            {
                bool b => b ? "True" : "False",
                float f => float.IsFinite(f) ? f.ToString("0.######", CultureInfo.InvariantCulture) : f.ToString(CultureInfo.InvariantCulture),
                double d => double.IsFinite(d) ? d.ToString("0.######", CultureInfo.InvariantCulture) : d.ToString(CultureInfo.InvariantCulture),
                IFormattable fmt => fmt.ToString(null, CultureInfo.InvariantCulture),
                _ => Value.ToString() ?? "--"
            };
        }
    }

    public TagRuntimeData Clone() => new()
    {
        TagName = TagName,
        PlcName = PlcName,
        S7Address = S7Address,
        DataType = DataType,
        Value = Value,
        Quality = Quality,
        UpdateTime = UpdateTime,
        ErrorMessage = ErrorMessage
    };
}
