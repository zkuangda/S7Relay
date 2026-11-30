using System.Globalization;
using MiniExcelLibs;
using S7Relay.Core.Models;

namespace S7Relay.Acquisition.Parsers;

public sealed record ExcelImportResult(List<TagConfig> Tags, List<string> Warnings);

/// <summary>
/// 基于 MiniExcel 的零 Office 依赖点表模板导出与批量导入。
/// </summary>
public static class ExcelTagParser
{
    public sealed class TagExcelRow
    {
        [MiniExcelLibs.Attributes.ExcelColumnName("变量名")]
        public string? TagName { get; set; }

        [MiniExcelLibs.Attributes.ExcelColumnName("所属PLC")]
        public string? PlcName { get; set; }

        [MiniExcelLibs.Attributes.ExcelColumnName("存储区")]
        public string? Area { get; set; }

        [MiniExcelLibs.Attributes.ExcelColumnName("DB号")]
        public string? DbNumber { get; set; }

        [MiniExcelLibs.Attributes.ExcelColumnName("偏移量")]
        public string? Offset { get; set; }

        [MiniExcelLibs.Attributes.ExcelColumnName("符号路径")]
        public string? SymbolPath { get; set; }

        [MiniExcelLibs.Attributes.ExcelColumnName("数据类型")]
        public string? DataType { get; set; }

        [MiniExcelLibs.Attributes.ExcelColumnName("字符串长度")]
        public string? StringLength { get; set; }

        [MiniExcelLibs.Attributes.ExcelColumnName("缩放系数")]
        public string? Scale { get; set; }

        [MiniExcelLibs.Attributes.ExcelColumnName("Modbus映射地址")]
        public string? ModbusAddress { get; set; }

        [MiniExcelLibs.Attributes.ExcelColumnName("备注")]
        public string? Description { get; set; }
    }

    public static void ExportTemplate(string filePath, IEnumerable<TagConfig>? existingTags = null, string defaultPlcName = "PLC_1")
    {
        var rows = new List<TagExcelRow>();
        var list = existingTags?.ToList();

        if (list is { Count: > 0 })
        {
            foreach (var tag in list)
            {
                rows.Add(new TagExcelRow
                {
                    TagName = tag.TagName,
                    PlcName = tag.PlcName,
                    Area = tag.IsSymbolic ? "SYMBOL" : tag.Area.ToString(),
                    DbNumber = tag.IsSymbolic ? string.Empty : (tag.Area == PlcMemoryArea.DB ? tag.DbNumber.ToString(CultureInfo.InvariantCulture) : "0"),
                    Offset = tag.IsSymbolic ? string.Empty : tag.OffsetText,
                    SymbolPath = tag.IsSymbolic ? tag.SymbolPath : string.Empty,
                    DataType = tag.DataType.ToString(),
                    StringLength = tag.DataType == TagDataType.String ? Math.Clamp(tag.StringLength, 1, 254).ToString(CultureInfo.InvariantCulture) : string.Empty,
                    Scale = tag.Scale.ToString("0.####", CultureInfo.InvariantCulture),
                    ModbusAddress = tag.ModbusAddress?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                    Description = tag.Description
                });
            }
        }
        else
        {
            // Provide clear sample rows for first-time users (Classic Offset + S7CommPlus Symbolic)
            rows.Add(new TagExcelRow
            {
                TagName = "Motor_Run",
                PlcName = defaultPlcName,
                Area = "DB",
                DbNumber = "1",
                Offset = "0.0",
                SymbolPath = string.Empty,
                DataType = "Bool",
                Scale = "1",
                ModbusAddress = "40001",
                Description = "示例：传统偏移（DB1.DBX0.0）"
            });
            rows.Add(new TagExcelRow
            {
                TagName = "Tank_Temp",
                PlcName = defaultPlcName,
                Area = "DB",
                DbNumber = "1",
                Offset = "2",
                SymbolPath = string.Empty,
                DataType = "Real",
                Scale = "1",
                ModbusAddress = "40002",
                Description = "示例：传统偏移（Real 占 2 个寄存器：40002-40003）"
            });
            rows.Add(new TagExcelRow
            {
                TagName = "System_Heartbeat",
                PlcName = defaultPlcName,
                Area = "M",
                DbNumber = "0",
                Offset = "10",
                SymbolPath = string.Empty,
                DataType = "Int",
                Scale = "1",
                ModbusAddress = "40004",
                Description = "示例：M 区字变量 MW10"
            });
            rows.Add(new TagExcelRow
            {
                TagName = "Opt_Motor_Speed",
                PlcName = defaultPlcName,
                Area = "SYMBOL",
                DbNumber = string.Empty,
                Offset = string.Empty,
                SymbolPath = "DataBlock_1.Motor.Speed",
                DataType = "Real",
                Scale = "1",
                ModbusAddress = "40005",
                Description = "示例：S7CommPlus 符号寻址（优化块直采，无需偏移量）"
            });
        }

        MiniExcel.SaveAs(filePath, rows, overwriteFile: true);
    }

    public static ExcelImportResult Import(string filePath, string fallbackPlcName = "PLC_1")
    {
        var tags = new List<TagConfig>();
        var warnings = new List<string>();

        var rows = MiniExcel.Query<TagExcelRow>(filePath).ToList();
        int rowIndex = 1;

        foreach (var row in rows)
        {
            rowIndex++;
            if (string.IsNullOrWhiteSpace(row.TagName))
            {
                continue;
            }

            var tagName = row.TagName.Trim();
            var plcName = string.IsNullOrWhiteSpace(row.PlcName) ? fallbackPlcName : row.PlcName.Trim();

            if (!Enum.TryParse<TagDataType>(row.DataType?.Trim(), ignoreCase: true, out var dataType))
            {
                warnings.Add($"第 {rowIndex} 行（{tagName}）：不支持的数据类型（{row.DataType}），已跳过");
                continue;
            }

            double scale = 1.0;
            if (!string.IsNullOrWhiteSpace(row.Scale))
            {
                var scaleText = row.Scale.Trim();
                if ((double.TryParse(scaleText, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsedScale) ||
                     double.TryParse(scaleText, NumberStyles.Float, CultureInfo.CurrentCulture, out parsedScale)) &&
                    parsedScale != 0 && !double.IsNaN(parsedScale) && !double.IsInfinity(parsedScale))
                {
                    scale = parsedScale;
                }
            }

            int stringLength = 32;
            if (dataType == TagDataType.String && !string.IsNullOrWhiteSpace(row.StringLength))
            {
                if (int.TryParse(row.StringLength.Trim(), out int parsedLen) && parsedLen >= 1 && parsedLen <= 254)
                {
                    stringLength = parsedLen;
                }
                else
                {
                    warnings.Add($"第 {rowIndex} 行（{tagName}）：字符串长度无效（{row.StringLength}），已按默认 32 处理");
                }
            }

            int? modbusAddr = null;
            if (!string.IsNullOrWhiteSpace(row.ModbusAddress) && int.TryParse(row.ModbusAddress.Trim(), out int parsedModbus) && parsedModbus >= 0)
            {
                modbusAddr = parsedModbus;
            }

            var symbolPath = row.SymbolPath?.Trim() ?? string.Empty;
            var areaText = row.Area?.Trim() ?? string.Empty;
            bool isSymbolic = !string.IsNullOrWhiteSpace(symbolPath)
                              || areaText.Equals("SYMBOL", StringComparison.OrdinalIgnoreCase)
                              || areaText.Equals("Symbolic", StringComparison.OrdinalIgnoreCase);

            if (isSymbolic)
            {
                if (string.IsNullOrWhiteSpace(symbolPath))
                {
                    warnings.Add($"第 {rowIndex} 行（{tagName}）：存储区标为 SYMBOL 但未填写符号路径，已跳过");
                    continue;
                }

                tags.Add(new TagConfig
                {
                    TagName = tagName,
                    PlcName = plcName,
                    AddressingMode = TagAddressingMode.Symbolic,
                    SymbolPath = symbolPath,
                    DataType = dataType,
                    StringLength = stringLength,
                    Scale = scale,
                    ModbusAddress = modbusAddr,
                    Description = row.Description?.Trim() ?? string.Empty
                });
                continue;
            }

            var area = PlcMemoryArea.DB;
            if (!string.IsNullOrWhiteSpace(areaText) &&
                !Enum.TryParse<PlcMemoryArea>(areaText, ignoreCase: true, out area))
            {
                warnings.Add($"第 {rowIndex} 行（{tagName}）：不支持的存储区（{row.Area}），已按 DB 处理");
                area = PlcMemoryArea.DB;
            }

            int dbNumber = 0;
            if (area == PlcMemoryArea.DB && (!int.TryParse(row.DbNumber?.Trim(), out dbNumber) || dbNumber <= 0))
            {
                warnings.Add($"第 {rowIndex} 行（{tagName}）：DB号无效（{row.DbNumber}），已跳过");
                continue;
            }

            if (!TagConfig.TryParseOffset(row.Offset ?? string.Empty, dataType, out int byteOffset, out int bitOffset))
            {
                warnings.Add($"第 {rowIndex} 行（{tagName}）：偏移量格式错误（{row.Offset}），已跳过");
                continue;
            }

            tags.Add(new TagConfig
            {
                TagName = tagName,
                PlcName = plcName,
                AddressingMode = TagAddressingMode.ClassicOffset,
                Area = area,
                DbNumber = dbNumber,
                ByteOffset = byteOffset,
                BitOffset = bitOffset,
                DataType = dataType,
                StringLength = stringLength,
                Scale = scale,
                ModbusAddress = modbusAddr,
                Description = row.Description?.Trim() ?? string.Empty
            });
        }

        return new ExcelImportResult(tags, warnings);
    }
}
