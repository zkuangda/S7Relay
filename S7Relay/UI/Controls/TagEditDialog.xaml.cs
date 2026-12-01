using System.Windows;
using System.Windows.Controls;
using S7Relay.Core.Models;
using S7Relay.Core.Services;

namespace S7Relay.UI.Controls;

public partial class TagEditDialog
{
    private readonly IReadOnlyList<PlcConfig> _plcs;
    private readonly HashSet<string> _otherTagNames;
    private bool _syncingType;

    public TagConfig Result { get; private set; }
    public string? OriginalTagName { get; }

    public TagEditDialog(
        IReadOnlyList<string> plcNames,
        TagConfig? existing = null,
        IReadOnlyList<PlcConfig>? plcs = null,
        IEnumerable<string>? existingTagNames = null)
    {
        InitializeComponent();

        _plcs = plcs ?? Array.Empty<PlcConfig>();
        OriginalTagName = existing?.TagName;
        _otherTagNames = new HashSet<string>(
            (existingTagNames ?? Array.Empty<string>())
                .Where(n => !string.IsNullOrWhiteSpace(n) &&
                            (OriginalTagName is null || !n.Equals(OriginalTagName, StringComparison.OrdinalIgnoreCase))),
            StringComparer.OrdinalIgnoreCase);
        Result = existing is null
            ? new TagConfig { PlcName = plcNames.FirstOrDefault() ?? "PLC_1" }
            : new TagConfig
            {
                TagName = existing.TagName,
                PlcName = existing.PlcName,
                AddressingMode = existing.AddressingMode,
                SymbolPath = existing.SymbolPath,
                Area = existing.Area,
                DbNumber = existing.DbNumber,
                ByteOffset = existing.ByteOffset,
                BitOffset = existing.BitOffset,
                DataType = existing.DataType,
                StringLength = existing.StringLength,
                Scale = existing.Scale,
                ModbusAddress = existing.ModbusAddress,
                Description = existing.Description
            };

        foreach (var name in plcNames) PlcCombo.Items.Add(name);
        PlcCombo.SelectedItem = plcNames.FirstOrDefault(n => n.Equals(Result.PlcName, StringComparison.OrdinalIgnoreCase))
            ?? plcNames.FirstOrDefault();

        AddressingModeCombo.Items.Add(new ComboBoxItem
        {
            Content = "传统偏移地址（DB1.DBD0 / MW10，兼容传统 S7 与 S7CommPlus 非优化块）",
            Tag = TagAddressingMode.ClassicOffset
        });
        AddressingModeCombo.Items.Add(new ComboBoxItem
        {
            Content = "符号路径寻址（S7CommPlus 专用，支持优化 DB 块免偏移直采）",
            Tag = TagAddressingMode.Symbolic
        });
        AddressingModeCombo.SelectedIndex = Result.IsSymbolic ? 1 : 0;

        foreach (PlcMemoryArea area in Enum.GetValues(typeof(PlcMemoryArea)))
        {
            AreaCombo.Items.Add(area);
        }
        AreaCombo.SelectedItem = Result.Area;

        foreach (TagDataType dt in Enum.GetValues(typeof(TagDataType)))
        {
            TypeCombo.Items.Add(dt);
            SymbolicTypeCombo.Items.Add(dt);
        }
        _syncingType = true;
        TypeCombo.SelectedItem = Result.DataType;
        SymbolicTypeCombo.SelectedItem = Result.DataType;
        _syncingType = false;

        TagNameBox.Text = Result.TagName;
        DbBox.Text = Result.DbNumber.ToString();
        OffsetBox.Text = Result.IsSymbolic ? "0" : Result.OffsetText;
        SymbolPathBox.Text = Result.SymbolPath;
        ScaleBox.Text = Result.Scale.ToString("0.####");
        ModbusBox.Text = Result.ModbusAddress?.ToString() ?? string.Empty;
        StringLenBox.Text = Result.StringLength.ToString();
        DescBox.Text = Result.Description;

        UpdateAddressingModeUi();
        UpdateAreaControlState();
        UpdateAddressPreview();
    }

    private TagAddressingMode GetAddressingMode() =>
        AddressingModeCombo.SelectedItem is ComboBoxItem { Tag: TagAddressingMode m } ? m : TagAddressingMode.ClassicOffset;

    private void AddressInput_Changed(object sender, TextChangedEventArgs e) => UpdateAddressPreview();

    private void PlcCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateProtocolWarning();

    private void AddressingModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateAddressingModeUi();
        UpdateAddressPreview();
    }

    private void TypeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_syncingType && TypeCombo.SelectedItem is TagDataType dt && SymbolicTypeCombo is not null)
        {
            _syncingType = true;
            SymbolicTypeCombo.SelectedItem = dt;
            _syncingType = false;
        }
        UpdateAddressPreview();
    }

    private void SymbolicTypeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_syncingType && SymbolicTypeCombo.SelectedItem is TagDataType dt && TypeCombo is not null)
        {
            _syncingType = true;
            TypeCombo.SelectedItem = dt;
            _syncingType = false;
        }
        UpdateAddressPreview();
    }

    private void AreaCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateAreaControlState();
        UpdateAddressPreview();
    }

    private void UpdateAddressingModeUi()
    {
        if (ClassicAddressGrid is null || SymbolicAddressGrid is null) return;
        bool isSymbolic = GetAddressingMode() == TagAddressingMode.Symbolic;
        ClassicAddressGrid.Visibility = isSymbolic ? Visibility.Collapsed : Visibility.Visible;
        SymbolicAddressGrid.Visibility = isSymbolic ? Visibility.Visible : Visibility.Collapsed;
        PreviewLabelText.Text = isSymbolic ? "符号访问路径：" : "自动生成 S7 地址：";
        UpdateProtocolWarning();
    }

    private void UpdateProtocolWarning()
    {
        if (ProtocolWarningText is null) return;
        bool isSymbolic = GetAddressingMode() == TagAddressingMode.Symbolic;

        var plcName = PlcCombo.SelectedItem?.ToString();
        var plc = _plcs.FirstOrDefault(p => p.Name.Equals(plcName, StringComparison.OrdinalIgnoreCase));

        if (!isSymbolic)
        {
            if (plc is not null && plc.Model != PlcModel.Simulator && plc.EffectiveProtocol == PlcProtocolMode.OpcUa)
            {
                ProtocolWarningText.Text = $"提示：设备 {plc.Name} 使用「OPC UA Client」协议，仅支持节点 ID（NodeId）寻址；请切换为「符号路径」并填写如 ns=3;s=\"DB1\".\"Temp\"，或使用「在线浏览」导入。";
                ProtocolWarningText.Visibility = Visibility.Visible;
                return;
            }

            ProtocolWarningText.Visibility = Visibility.Collapsed;
            return;
        }

        if (plc is not null && plc.Model != PlcModel.Simulator && plc.EffectiveProtocol == PlcProtocolMode.S7Classic)
        {
            ProtocolWarningText.Text = plc.Model.SupportsS7CommPlus()
                ? $"提示：设备 {plc.Name} 当前配置为「传统 S7 协议」，无法读取符号点位；请在「编辑设备」中切换为 S7CommPlus、OPC UA 或智能自动选择。"
                : $"提示：{plc.Name}（{plc.Model.ToDisplayName()}）仅支持传统偏移地址，不支持符号寻址。";
            ProtocolWarningText.Visibility = Visibility.Visible;
        }
        else
        {
            ProtocolWarningText.Visibility = Visibility.Collapsed;
        }
    }

    private void UpdateAreaControlState()
    {
        if (DbBox is null) return;
        var area = AreaCombo.SelectedItem is PlcMemoryArea a ? a : PlcMemoryArea.DB;
        DbBox.IsEnabled = area == PlcMemoryArea.DB;
    }

    private void UpdateAddressPreview()
    {
        if (AddressPreviewText is null) return;
        bool isSymbolic = GetAddressingMode() == TagAddressingMode.Symbolic;
        if (isSymbolic)
        {
            var sym = SymbolPathBox?.Text.Trim() ?? string.Empty;
            AddressPreviewText.Text = string.IsNullOrWhiteSpace(sym) ? "请输入 PLC 符号路径（如 DataBlock_1.Temp）" : sym;
            return;
        }

        if (TypeCombo.SelectedItem is not TagDataType dt) return;
        var area = AreaCombo.SelectedItem is PlcMemoryArea a ? a : PlcMemoryArea.DB;

        int db = 0;
        bool dbOk = area != PlcMemoryArea.DB || (int.TryParse(DbBox.Text.Trim(), out db) && db > 0);
        int strLen = int.TryParse(StringLenBox?.Text.Trim(), out int sl) && sl > 0 ? Math.Clamp(sl, 1, 254) : 32;

        if (dbOk && TagConfig.TryParseOffset(OffsetBox.Text.Trim(), dt, out int byteOff, out int bitOff))
        {
            AddressPreviewText.Text = TagConfig.FormatS7Address(area, db, byteOff, bitOff, dt, strLen);
        }
        else
        {
            AddressPreviewText.Text = "请输入有效的地址参数";
        }
    }

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        var tagName = TagNameBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(tagName))
        {
            ShowError("请输入变量名。");
            return;
        }
        if (_otherTagNames.Contains(tagName))
        {
            ShowError($"已存在名为“{tagName}”的变量，请使用唯一的变量名。");
            return;
        }

        var mode = GetAddressingMode();
        var dataType = (mode == TagAddressingMode.Symbolic ? SymbolicTypeCombo.SelectedItem : TypeCombo.SelectedItem) is TagDataType dt
            ? dt
            : TagDataType.Real;

        var area = AreaCombo.SelectedItem is PlcMemoryArea a ? a : PlcMemoryArea.DB;
        int dbNumber = 1;
        int byteOffset = 0;
        int bitOffset = 0;
        string symbolPath = string.Empty;

        if (mode == TagAddressingMode.Symbolic)
        {
            symbolPath = SymbolPathBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(symbolPath))
            {
                ShowError("请输入 PLC 符号路径（例如 DataBlock_1.Motor.Speed）。");
                return;
            }
        }
        else
        {
            dbNumber = 0;
            if (area == PlcMemoryArea.DB && (!int.TryParse(DbBox.Text.Trim(), out dbNumber) || dbNumber <= 0))
            {
                ShowError("DB 区点位的 DB 号必须为大于 0 的整数。");
                return;
            }

            if (!TagConfig.TryParseOffset(OffsetBox.Text.Trim(), dataType, out byteOffset, out bitOffset))
            {
                ShowError(dataType == TagDataType.Bool
                    ? "Bool 类型偏移量格式应为 字节.位（如 2.1，位范围 0~7）。"
                    : "偏移量必须为非负整数（如 0、2、4）。");
                return;
            }
        }

        double scale = 1.0;
        if (!string.IsNullOrWhiteSpace(ScaleBox.Text))
        {
            if (!double.TryParse(ScaleBox.Text.Trim(), out scale) || !double.IsFinite(scale) || scale == 0)
            {
                ShowError("缩放系数必须为有限的非零数字。");
                return;
            }
        }

        int? modbusAddr = null;
        if (!string.IsNullOrWhiteSpace(ModbusBox.Text))
        {
            if (!int.TryParse(ModbusBox.Text.Trim(), out int m) || m < 0)
            {
                ShowError("Modbus 映射地址必须为非负整数（如 40001 或 0）。");
                return;
            }
            if (dataType != TagDataType.String && !ModbusAddressHelper.IsValidHoldingRegisterAddress(m, dataType))
            {
                ShowError("Modbus 映射地址超出保持寄存器范围（有效范围：0~40000 或 40001~105536）。");
                return;
            }
            modbusAddr = m;
        }

        int stringLen = 32;
        if (dataType == TagDataType.String)
        {
            if (!int.TryParse(StringLenBox.Text.Trim(), out stringLen) || stringLen < 1 || stringLen > 254)
            {
                ShowError("String 最大长度须在 1~254 之间。");
                return;
            }
        }

        Result = new TagConfig
        {
            TagName = tagName,
            PlcName = PlcCombo.SelectedItem?.ToString() ?? "PLC_1",
            AddressingMode = mode,
            SymbolPath = symbolPath,
            Area = area,
            DbNumber = dbNumber,
            ByteOffset = byteOffset,
            BitOffset = bitOffset,
            DataType = dataType,
            StringLength = stringLen,
            Scale = scale,
            ModbusAddress = modbusAddr,
            Description = DescBox.Text.Trim()
        };

        DialogResult = true;
        Close();
    }

    private void ShowError(string msg)
    {
        ErrorText.Text = msg;
        ErrorText.Visibility = Visibility.Visible;
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
