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

        [MiniExcelLibs.Attributes.ExcelColumnName("数据类型")]
        public string? DataType { get; set; }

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
                    Area = tag.Area.ToString(),
                    DbNumber = tag.Area == PlcMemoryArea.DB ? tag.DbNumber.ToString() : "0",
                    Offset = tag.OffsetText,
                    DataType = tag.DataType.ToString(),
                    Scale = tag.Scale.ToString("0.####"),
                    ModbusAddress = tag.ModbusAddress?.ToString() ?? string.Empty,
                    Description = tag.Description
                });
            }
        }
        else
        {
            // Provide clear sample rows for first-time users
            rows.Add(new TagExcelRow
            {
                TagName = "Motor_Run",
                PlcName = defaultPlcName,
                Area = "DB",
                DbNumber = "1",
                Offset = "0.0",
                DataType = "Bool",
                Scale = "1",
                ModbusAddress = "40001",
                Description = "示例：电机运行状态"
            });
            rows.Add(new TagExcelRow
            {
                TagName = "Tank_Temp",
                PlcName = defaultPlcName,
                Area = "DB",
                DbNumber = "1",
                Offset = "2",
                DataType = "Real",
                Scale = "1",
                ModbusAddress = "40002",
                Description = "示例：水箱温度（Real 占 2 个寄存器：40002-40003）"
            });
            rows.Add(new TagExcelRow
            {
                TagName = "System_Heartbeat",
                PlcName = defaultPlcName,
                Area = "M",
                DbNumber = "0",
                Offset = "10",
                DataType = "Int",
                Scale = "1",
                ModbusAddress = "40004",
                Description = "示例：M 区字变量 MW10"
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

            var area = PlcMemoryArea.DB;
            if (!string.IsNullOrWhiteSpace(row.Area) &&
                !Enum.TryParse<PlcMemoryArea>(row.Area.Trim(), ignoreCase: true, out area))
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

            if (!Enum.TryParse<TagDataType>(row.DataType?.Trim(), ignoreCase: true, out var dataType))
            {
                warnings.Add($"第 {rowIndex} 行（{tagName}）：不支持的数据类型（{row.DataType}），已跳过");
                continue;
            }

            if (!TagConfig.TryParseOffset(row.Offset ?? string.Empty, dataType, out int byteOffset, out int bitOffset))
            {
                warnings.Add($"第 {rowIndex} 行（{tagName}）：偏移量格式错误（{row.Offset}），已跳过");
                continue;
            }

            double scale = 1.0;
            if (!string.IsNullOrWhiteSpace(row.Scale) && double.TryParse(row.Scale.Trim(), out double parsedScale) && parsedScale != 0)
            {
                scale = parsedScale;
            }

            int? modbusAddr = null;
            if (!string.IsNullOrWhiteSpace(row.ModbusAddress) && int.TryParse(row.ModbusAddress.Trim(), out int parsedModbus) && parsedModbus >= 0)
            {
                modbusAddr = parsedModbus;
            }

            tags.Add(new TagConfig
            {
                TagName = tagName,
                PlcName = plcName,
                Area = area,
                DbNumber = dbNumber,
                ByteOffset = byteOffset,
                BitOffset = bitOffset,
                DataType = dataType,
                Scale = scale,
                ModbusAddress = modbusAddr,
                Description = row.Description?.Trim() ?? string.Empty
            });
        }

        return new ExcelImportResult(tags, warnings);
    }
}
