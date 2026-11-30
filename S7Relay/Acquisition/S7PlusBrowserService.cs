using System.Text.RegularExpressions;
using S7CommPlusDriver;
using S7Relay.Core.Models;

namespace S7Relay.Acquisition;

public sealed record BrowsedPlcSymbol(
    string SymbolPath,
    string BlockGroup,
    string PlcTypeName,
    TagDataType MappedDataType,
    int StringLength,
    string SuggestedTagName,
    string OffsetHint,
    string Comment);

public sealed record PlcBrowseSnapshot(
    string ProtocolLabel,
    string CpuSummary,
    List<BrowsedPlcSymbol> Symbols,
    int SkippedUnsupportedCount,
    int CommentedCount = 0);

/// <summary>
/// S7CommPlus 在线变量浏览器服务：直连 S7-1200 / S7-1500 读取所有 DB（含优化块与非优化块）及 M/I/Q 符号列表与博途工程注释。
/// </summary>
public static partial class S7PlusBrowserService
{
    private static readonly int[] PreferredLcids = [2052, 1028, 3076, 4100, 1033, 2057, 1031, 1041];

    public static async Task<PlcBrowseSnapshot> BrowseAsync(
        PlcConfig config,
        bool expandPrimitiveArrays = false,
        bool loadComments = true,
        CancellationToken ct = default)
    {
        if (config.Model == PlcModel.Simulator)
        {
            return CreateSimulatorSnapshot();
        }

        if (!config.Model.SupportsS7CommPlus())
        {
            throw new InvalidOperationException($"{config.Model.ToDisplayName()} 不支持 S7CommPlus 在线浏览，仅 S7-1200 / S7-1500 支持。");
        }

        await using var client = new S7CommPlusClient(S7CommPlusTransport.BuildClientOptions(config));
        await client.ConnectAsync(ct);

        try
        {
            var protocolLabel = S7CommPlusTransport.FormatNegotiatedLabel(client);
            var cpuSummary = config.IpAddress;
            try
            {
                var cpuInfo = await client.GetCpuInfoAsync(ct);
                var parts = new List<string>();
                if (!string.IsNullOrWhiteSpace(cpuInfo.PlcName)) parts.Add(cpuInfo.PlcName);
                if (!string.IsNullOrWhiteSpace(cpuInfo.CpuMlfb)) parts.Add(cpuInfo.CpuMlfb);
                if (cpuInfo.CpuFirmware is not null) parts.Add($"FW V{cpuInfo.CpuFirmware}");
                if (parts.Count > 0) cpuSummary = string.Join(" · ", parts);
            }
            catch
            {
                // CPU info is optional metadata
            }

            var varList = await client.BrowseAsync(new S7CommPlusBrowseOptions
            {
                ExpandPrimitiveArrayElements = expandPrimitiveArrays
            }, ct);

            // Identify optimized DBs accurately (even for the first variable at offset 0)
            S7CommPlusTransport.BuildClassicOffsetIndex(varList, out _, out var optimizedDbs);

            // Optional: fetch multilingual TIA Portal symbol comments cached per block/area relation ID
            Dictionary<int, uint>? dbRelationIds = null;
            var commentCache = new Dictionary<uint, S7CommPlusSymbolCommentCatalog?>();

            if (loadComments && varList.Count > 0)
            {
                dbRelationIds = new Dictionary<int, uint>();
                try
                {
                    var blocks = await client.BrowseBlocksAsync(ct);
                    foreach (var block in blocks)
                    {
                        if (block.Type == S7CommPlusBlockType.DB && block.Number > 0 && block.RelationId > 0)
                        {
                            dbRelationIds.TryAdd((int)block.Number, block.RelationId);
                        }
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    // Best-effort block list; fall back to derived DB relation ID
                }
            }

            var symbols = new List<BrowsedPlcSymbol>();
            int skipped = 0;
            int commentedCount = 0;

            foreach (var v in varList)
            {
                if (string.IsNullOrWhiteSpace(v.Name)) continue;

                // Skip any unexpanded aggregate array entry (expanded scalar elements have ArrayElementCount == 0)
                if (v.ArrayElementCount > 0)
                {
                    skipped++;
                    continue;
                }

                if (!TryMapSoftDataType(v.Softdatatype, out var mappedType, out var plcTypeName))
                {
                    skipped++;
                    continue;
                }

                var blockGroup = ExtractBlockGroup(v.Name, v.AccessSequence);
                int strLen = mappedType == TagDataType.String
                    ? Math.Clamp(v.MaxStringLength > 0 ? v.MaxStringLength : 32, 1, 254)
                    : 32;

                var offsetHint = BuildOffsetHint(v, optimizedDbs);
                var suggestedName = MakeSafeTagName(v.Name);

                string comment = string.Empty;
                if (loadComments && TryResolveCommentRelationId(v.AccessSequence, dbRelationIds, out uint relId))
                {
                    if (!commentCache.TryGetValue(relId, out var catalog))
                    {
                        try
                        {
                            catalog = await client.GetSymbolCommentsAsync(relId, ct);
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch
                        {
                            catalog = null;
                        }
                        commentCache[relId] = catalog;
                    }

                    if (catalog is not null && catalog.TryGetComments(v, out var lcidComments) && lcidComments is not null)
                    {
                        comment = SelectPreferredComment(lcidComments);
                        if (!string.IsNullOrEmpty(comment)) commentedCount++;
                    }
                }

                symbols.Add(new BrowsedPlcSymbol(
                    v.Name,
                    blockGroup,
                    plcTypeName,
                    mappedType,
                    strLen,
                    suggestedName,
                    offsetHint,
                    comment));
            }

            return new PlcBrowseSnapshot(protocolLabel, cpuSummary, symbols, skipped, commentedCount);
        }
        finally
        {
            // Release PLC HMI session slot immediately rather than waiting for TCP idle timeout
            try { await client.DisconnectAsync(CancellationToken.None); } catch { }
        }
    }

    public static TagConfig ToTagConfig(BrowsedPlcSymbol symbol, string plcName) => new()
    {
        TagName = symbol.SuggestedTagName,
        PlcName = plcName,
        AddressingMode = TagAddressingMode.Symbolic,
        SymbolPath = symbol.SymbolPath,
        DataType = symbol.MappedDataType,
        StringLength = symbol.StringLength,
        Scale = 1.0,
        Description = !string.IsNullOrWhiteSpace(symbol.Comment)
            ? symbol.Comment
            : $"在线浏览导入（{symbol.PlcTypeName}）"
    };

    internal static bool TryResolveCommentRelationId(
        string? accessSequence,
        Dictionary<int, uint>? dbRelationIds,
        out uint relationId)
    {
        relationId = 0;
        if (!S7CommPlusTransport.TryParseAreaFromAccessSequence(accessSequence, out var area, out int dbNum))
            return false;

        switch (area)
        {
            case PlcMemoryArea.DB:
                if (dbRelationIds is not null && dbRelationIds.TryGetValue(dbNum, out relationId))
                    return true;
                relationId = 0x8A0E0000u + (uint)dbNum;
                return dbNum > 0;
            case PlcMemoryArea.I:
                relationId = (uint)Ids.NativeObjects_theIArea_Rid;
                return true;
            case PlcMemoryArea.Q:
                relationId = (uint)Ids.NativeObjects_theQArea_Rid;
                return true;
            case PlcMemoryArea.M:
                relationId = (uint)Ids.NativeObjects_theMArea_Rid;
                return true;
            default:
                return false;
        }
    }

    internal static string SelectPreferredComment(IReadOnlyDictionary<int, string> comments)
    {
        if (comments.Count == 0) return string.Empty;

        foreach (var lcid in PreferredLcids)
        {
            if (comments.TryGetValue(lcid, out var text) && !string.IsNullOrWhiteSpace(text))
            {
                return NormalizeComment(text);
            }
        }

        foreach (var kv in comments)
        {
            if (!string.IsNullOrWhiteSpace(kv.Value))
            {
                return NormalizeComment(kv.Value);
            }
        }

        return string.Empty;
    }

    private static string NormalizeComment(string raw) =>
        raw.Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ').Trim();

    private static PlcBrowseSnapshot CreateSimulatorSnapshot()
    {
        var demo = new List<BrowsedPlcSymbol>
        {
            new("SimDB.Motor.Run", "SimDB", "Bool", TagDataType.Bool, 32, "SimDB_Motor_Run", "优化块符号", "主电机运行状态反馈"),
            new("SimDB.Motor.Speed", "SimDB", "Int", TagDataType.Int, 32, "SimDB_Motor_Speed", "优化块符号", "主电机当前转速 (RPM)"),
            new("SimDB.Tank.Temperature", "SimDB", "Real", TagDataType.Real, 32, "SimDB_Tank_Temperature", "优化块符号", "反应釜实时温度 (℃)"),
            new("SimDB.Tank.Pressure", "SimDB", "Real", TagDataType.Real, 32, "SimDB_Tank_Pressure", "优化块符号", "管路出口压力 (MPa)"),
            new("SimDB.Production.TotalCount", "SimDB", "DInt", TagDataType.DInt, 32, "SimDB_Production_TotalCount", "优化块符号", "当班累计产量计数"),
            new("SimDB.Order.BatchCode", "SimDB", "String[32]", TagDataType.String, 32, "SimDB_Order_BatchCode", "优化块符号", "当前生产工单批次号")
        };
        return new PlcBrowseSnapshot("内置仿真符号源", "S7Relay 仿真器（离线预览）", demo, 0, demo.Count);
    }

    internal static bool TryMapSoftDataType(uint softType, out TagDataType mapped, out string plcTypeName)
    {
        switch (softType)
        {
            case Softdatatype.S7COMMP_SOFTDATATYPE_BOOL:
                mapped = TagDataType.Bool; plcTypeName = "Bool"; return true;
            case Softdatatype.S7COMMP_SOFTDATATYPE_BYTE:
                mapped = TagDataType.Byte; plcTypeName = "Byte"; return true;
            case Softdatatype.S7COMMP_SOFTDATATYPE_USINT:
                mapped = TagDataType.Byte; plcTypeName = "USInt"; return true;
            case Softdatatype.S7COMMP_SOFTDATATYPE_CHAR:
                mapped = TagDataType.Byte; plcTypeName = "Char"; return true;
            case Softdatatype.S7COMMP_SOFTDATATYPE_SINT:
                mapped = TagDataType.Int; plcTypeName = "SInt"; return true;
            case Softdatatype.S7COMMP_SOFTDATATYPE_WORD:
                mapped = TagDataType.Word; plcTypeName = "Word"; return true;
            case Softdatatype.S7COMMP_SOFTDATATYPE_UINT:
                mapped = TagDataType.Word; plcTypeName = "UInt"; return true;
            case Softdatatype.S7COMMP_SOFTDATATYPE_INT:
                mapped = TagDataType.Int; plcTypeName = "Int"; return true;
            case Softdatatype.S7COMMP_SOFTDATATYPE_DWORD:
                mapped = TagDataType.DWord; plcTypeName = "DWord"; return true;
            case Softdatatype.S7COMMP_SOFTDATATYPE_UDINT:
                mapped = TagDataType.DWord; plcTypeName = "UDInt"; return true;
            case Softdatatype.S7COMMP_SOFTDATATYPE_DINT:
                mapped = TagDataType.DInt; plcTypeName = "DInt"; return true;
            case Softdatatype.S7COMMP_SOFTDATATYPE_TIME:
                mapped = TagDataType.DInt; plcTypeName = "Time (ms)"; return true;
            case Softdatatype.S7COMMP_SOFTDATATYPE_REAL:
                mapped = TagDataType.Real; plcTypeName = "Real"; return true;
            case Softdatatype.S7COMMP_SOFTDATATYPE_LREAL:
                mapped = TagDataType.Real; plcTypeName = "LReal"; return true;
            case Softdatatype.S7COMMP_SOFTDATATYPE_STRING:
                mapped = TagDataType.String; plcTypeName = "String"; return true;
            case Softdatatype.S7COMMP_SOFTDATATYPE_WSTRING:
                mapped = TagDataType.String; plcTypeName = "WString"; return true;
            default:
                mapped = TagDataType.Word; plcTypeName = $"Type({softType})"; return false;
        }
    }

    internal static string ExtractBlockGroup(string symbolName, string? accessSeq)
    {
        var rootSegment = ExtractRootSegment(symbolName);
        if (S7CommPlusTransport.TryParseAreaFromAccessSequence(accessSeq, out var area, out int dbNum))
        {
            if (area != PlcMemoryArea.DB) return $"{area} 区变量表";
            return $"{rootSegment} (DB{dbNum})";
        }

        return !string.IsNullOrWhiteSpace(rootSegment) ? rootSegment : "全局符号";
    }

    private static string ExtractRootSegment(string symbolName)
    {
        var trimmed = symbolName.Trim();
        if (trimmed.StartsWith('"'))
        {
            int closing = trimmed.IndexOf('"', 1);
            if (closing > 1) return trimmed[1..closing];
        }

        int dot = trimmed.IndexOf('.');
        return dot > 0 ? trimmed[..dot].Trim('"') : trimmed.Trim('"');
    }

    private static string BuildOffsetHint(VarInfo v, HashSet<int> optimizedDbs)
    {
        if (S7CommPlusTransport.TryParseAreaFromAccessSequence(v.AccessSequence, out var area, out int dbNum))
        {
            if (area == PlcMemoryArea.DB)
            {
                return optimizedDbs.Contains(dbNum) || (v.NonOptAddress == 0 && v.OptAddress > 0)
                    ? $"DB{dbNum} · 优化块"
                    : $"DB{dbNum} · 偏移 {v.NonOptAddress}" + (v.Softdatatype == Softdatatype.S7COMMP_SOFTDATATYPE_BOOL ? $".{v.NonOptBitoffset}" : string.Empty);
            }
            return $"{area} 区 · 偏移 {v.NonOptAddress}" + (v.Softdatatype == Softdatatype.S7COMMP_SOFTDATATYPE_BOOL ? $".{v.NonOptBitoffset}" : string.Empty);
        }
        return "符号访问";
    }

    public static string MakeSafeTagName(string symbolPath)
    {
        var cleaned = symbolPath.Replace("\"", string.Empty);
        cleaned = InvalidTagCharsRegex().Replace(cleaned, "_").Trim('_');
        return string.IsNullOrWhiteSpace(cleaned) ? "PLC_Tag" : cleaned;
    }

    [GeneratedRegex(@"[^A-Za-z0-9_\u4e00-\u9fa5]+")]
    private static partial Regex InvalidTagCharsRegex();
}
