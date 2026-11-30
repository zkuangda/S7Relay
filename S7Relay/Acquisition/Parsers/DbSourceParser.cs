using System.IO;
using System.Text.RegularExpressions;
using S7Relay.Core.Models;

namespace S7Relay.Acquisition.Parsers;

public sealed record DbParseResult(
    string? BlockName,
    int? DetectedDbNumber,
    List<TagConfig> Tags,
    List<string> Warnings);

/// <summary>
/// 博途 (TIA Portal) / STEP 7 导出的 .db 文本源文件解析器。
/// 严格遵循西门子标准（非优化块）内存对齐规则：
/// - Bool 按位连续打包 (0.0 .. 0.7 -> 1.0)
/// - Byte / SInt / USInt / Char 字节对齐 (bitOffset > 0 时进位到下一字节)
/// - Word / Int / DWord / DInt / Real 等 2/4 字节类型按偶数字节对齐
/// - Struct 起止均按偶数字节对齐
/// </summary>
public static partial class DbSourceParser
{
    [GeneratedRegex(@"DATA_BLOCK\s+(?:""(?<name>[^""]+)""|DB(?<num>\d+)|(?<raw>\S+))", RegexOptions.IgnoreCase)]
    private static partial Regex DataBlockHeaderRegex();

    [GeneratedRegex(@"^(?:""(?<qname>[^""]+)""|(?<name>[A-Za-z_][A-Za-z0-9_]*))\s*:\s*(?<type>.+)$")]
    private static partial Regex FieldDeclarationRegex();

    [GeneratedRegex(@"^ARRAY\s*\[\s*(?<low>-?\d+)\s*\.\.\s*(?<high>-?\d+)\s*\]\s*OF\s+(?<elem>.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex ArrayTypeRegex();

    [GeneratedRegex(@"\{[^}]*\}")]
    private static partial Regex BraceAttributeRegex();

    [GeneratedRegex(@"\(\*.*?\*\)")]
    private static partial Regex BlockCommentRegex();

    public static DbParseResult ParseFile(string filePath, string plcName, int defaultDbNumber = 1)
    {
        var content = File.ReadAllText(filePath);
        return ParseContent(content, plcName, defaultDbNumber);
    }

    public static DbParseResult ParseContent(string content, string plcName, int defaultDbNumber = 1)
    {
        var tags = new List<TagConfig>();
        var warnings = new List<string>();
        string? blockName = null;
        int? detectedDbNum = null;

        var lines = content.Replace("\r\n", "\n").Split('\n');
        int dbNumber = defaultDbNumber;

        bool insideVarOrStruct = false;
        int structDepth = 0;
        var prefixStack = new Stack<string>();
        int byteOffset = 0;
        int bitOffset = 0;

        foreach (var rawLine in lines)
        {
            // Extract inline // comment
            string description = string.Empty;
            string line = rawLine;
            int commentIdx = line.IndexOf("//", StringComparison.Ordinal);
            if (commentIdx >= 0)
            {
                description = line[(commentIdx + 2)..].Trim();
                line = line[..commentIdx];
            }

            line = BlockCommentRegex().Replace(line, string.Empty);
            line = BraceAttributeRegex().Replace(line, string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(line)) continue;

            // Detect DATA_BLOCK header
            var headerMatch = DataBlockHeaderRegex().Match(line);
            if (headerMatch.Success)
            {
                if (headerMatch.Groups["num"].Success && int.TryParse(headerMatch.Groups["num"].Value, out int n))
                {
                    detectedDbNum = n;
                    dbNumber = n;
                    blockName = $"DB{n}";
                }
                else if (headerMatch.Groups["name"].Success)
                {
                    blockName = headerMatch.Groups["name"].Value;
                    var numInName = Regex.Match(blockName, @"DB(\d+)", RegexOptions.IgnoreCase);
                    if (numInName.Success && int.TryParse(numInName.Groups[1].Value, out int n2))
                    {
                        detectedDbNum = n2;
                        dbNumber = n2;
                    }
                }
                continue;
            }

            if (line.Equals("VAR", StringComparison.OrdinalIgnoreCase) ||
                line.Equals("STRUCT", StringComparison.OrdinalIgnoreCase))
            {
                insideVarOrStruct = true;
                if (line.Equals("STRUCT", StringComparison.OrdinalIgnoreCase))
                {
                    AlignToEvenByte(ref byteOffset, ref bitOffset);
                    structDepth++;
                }
                continue;
            }

            if (line.StartsWith("END_STRUCT", StringComparison.OrdinalIgnoreCase))
            {
                AlignToEvenByte(ref byteOffset, ref bitOffset);
                if (structDepth > 0) structDepth--;
                if (prefixStack.Count > 0) prefixStack.Pop();
                if (structDepth == 0) insideVarOrStruct = false;
                continue;
            }

            if (line.StartsWith("END_VAR", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("BEGIN", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("END_DATA_BLOCK", StringComparison.OrdinalIgnoreCase))
            {
                insideVarOrStruct = false;
                if (line.StartsWith("BEGIN", StringComparison.OrdinalIgnoreCase))
                {
                    // Initial value section begins, stop parsing declarations
                    break;
                }
                continue;
            }

            if (!insideVarOrStruct) continue;

            // Remove trailing semicolon
            var cleanLine = line.TrimEnd(';').Trim();
            var fieldMatch = FieldDeclarationRegex().Match(cleanLine);
            if (!fieldMatch.Success) continue;

            var fieldName = fieldMatch.Groups["qname"].Success
                ? fieldMatch.Groups["qname"].Value
                : fieldMatch.Groups["name"].Value;

            var typePart = fieldMatch.Groups["type"].Value.Trim();

            // Strip default value assignment ":="
            int assignIdx = typePart.IndexOf(":=", StringComparison.Ordinal);
            if (assignIdx >= 0)
            {
                typePart = typePart[..assignIdx].Trim();
            }

            // Nested STRUCT
            if (typePart.Equals("STRUCT", StringComparison.OrdinalIgnoreCase))
            {
                AlignToEvenByte(ref byteOffset, ref bitOffset);
                prefixStack.Push(fieldName);
                structDepth++;
                continue;
            }

            // Array type
            var arrMatch = ArrayTypeRegex().Match(typePart);
            if (arrMatch.Success)
            {
                int low = int.Parse(arrMatch.Groups["low"].Value);
                int high = int.Parse(arrMatch.Groups["high"].Value);
                string elemTypeStr = arrMatch.Groups["elem"].Value.Trim();

                // S7 classic arrays start on even byte boundary
                AlignToEvenByte(ref byteOffset, ref bitOffset);

                if (TryMapS7Type(elemTypeStr, out var elemType))
                {
                    for (int idx = low; idx <= high; idx++)
                    {
                        var fullName = BuildFullName(prefixStack, $"{fieldName}_{idx}");
                        AllocateAndAddTag(tags, fullName, plcName, dbNumber, elemType, description, ref byteOffset, ref bitOffset);
                    }
                    // Arrays end aligned to even byte
                    AlignToEvenByte(ref byteOffset, ref bitOffset);
                }
                else
                {
                    warnings.Add($"跳过不支持的数组元素类型：{fieldName} : {typePart}");
                }
                continue;
            }

            // Primitive type
            if (TryMapS7Type(typePart, out var tagType))
            {
                var fullName = BuildFullName(prefixStack, fieldName);
                AllocateAndAddTag(tags, fullName, plcName, dbNumber, tagType, description, ref byteOffset, ref bitOffset);
            }
            else if (TryParseStringLength(typePart, out int strMaxLen))
            {
                AlignToEvenByte(ref byteOffset, ref bitOffset);
                var fullName = BuildFullName(prefixStack, fieldName);
                tags.Add(new TagConfig
                {
                    TagName = fullName,
                    PlcName = plcName,
                    Area = PlcMemoryArea.DB,
                    DbNumber = dbNumber,
                    ByteOffset = byteOffset,
                    BitOffset = 0,
                    DataType = TagDataType.String,
                    StringLength = Math.Clamp(strMaxLen, 1, 254),
                    Scale = 1.0,
                    Description = description
                });
                byteOffset += strMaxLen + 2; // S7 String = 2 header bytes + maxLen
            }
            else
            {
                warnings.Add($"跳过暂不支持的数据类型：{fieldName} : {typePart}");
            }
        }

        return new DbParseResult(blockName, detectedDbNum, tags, warnings);
    }

    private static void AllocateAndAddTag(
        List<TagConfig> tags,
        string tagName,
        string plcName,
        int dbNumber,
        TagDataType dataType,
        string description,
        ref int byteOffset,
        ref int bitOffset)
    {
        int assignedByte;
        int assignedBit = 0;

        switch (dataType)
        {
            case TagDataType.Bool:
                assignedByte = byteOffset;
                assignedBit = bitOffset;
                bitOffset++;
                if (bitOffset >= 8)
                {
                    bitOffset = 0;
                    byteOffset++;
                }
                break;

            case TagDataType.Byte:
                if (bitOffset > 0)
                {
                    byteOffset++;
                    bitOffset = 0;
                }
                assignedByte = byteOffset;
                byteOffset += 1;
                break;

            case TagDataType.Word:
            case TagDataType.Int:
                AlignToEvenByte(ref byteOffset, ref bitOffset);
                assignedByte = byteOffset;
                byteOffset += 2;
                break;

            case TagDataType.DWord:
            case TagDataType.DInt:
            case TagDataType.Real:
                AlignToEvenByte(ref byteOffset, ref bitOffset);
                assignedByte = byteOffset;
                byteOffset += 4;
                break;

            default:
                AlignToEvenByte(ref byteOffset, ref bitOffset);
                assignedByte = byteOffset;
                byteOffset += 2;
                break;
        }

        tags.Add(new TagConfig
        {
            TagName = tagName,
            PlcName = plcName,
            DbNumber = dbNumber,
            ByteOffset = assignedByte,
            BitOffset = assignedBit,
            DataType = dataType,
            Scale = 1.0,
            Description = description
        });
    }

    private static void AlignToEvenByte(ref int byteOffset, ref int bitOffset)
    {
        if (bitOffset > 0)
        {
            byteOffset++;
            bitOffset = 0;
        }
        if (byteOffset % 2 != 0)
        {
            byteOffset++;
        }
    }

    private static string BuildFullName(Stack<string> prefixStack, string fieldName)
    {
        if (prefixStack.Count == 0) return fieldName;
        var prefixes = prefixStack.Reverse();
        return string.Join(".", prefixes) + "." + fieldName;
    }

    private static bool TryMapS7Type(string typeStr, out TagDataType dataType)
    {
        var upper = typeStr.Trim().ToUpperInvariant();
        switch (upper)
        {
            case "BOOL":
                dataType = TagDataType.Bool;
                return true;
            case "BYTE":
            case "SINT":
            case "USINT":
            case "CHAR":
                dataType = TagDataType.Byte;
                return true;
            case "WORD":
            case "UINT":
            case "S5TIME":
            case "DATE":
                dataType = TagDataType.Word;
                return true;
            case "INT":
                dataType = TagDataType.Int;
                return true;
            case "DWORD":
            case "UDINT":
                dataType = TagDataType.DWord;
                return true;
            case "DINT":
            case "TIME":
            case "TIME_OF_DAY":
            case "TOD":
                dataType = TagDataType.DInt;
                return true;
            case "REAL":
                dataType = TagDataType.Real;
                return true;
            default:
                dataType = default;
                return false;
        }
    }

    private static bool TryParseStringLength(string typeStr, out int maxLen)
    {
        maxLen = 254;
        var upper = typeStr.Trim().ToUpperInvariant();
        if (upper == "STRING") return true;
        var m = Regex.Match(upper, @"^STRING\s*\[\s*(\d+)\s*\]$");
        if (m.Success && int.TryParse(m.Groups[1].Value, out int len))
        {
            maxLen = len;
            return true;
        }
        return false;
    }
}
