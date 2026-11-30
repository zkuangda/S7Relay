using System.Windows;
using System.Windows.Controls;
using S7Relay.Core.Models;

namespace S7Relay.UI.Controls;

public partial class TagEditDialog
{
    public TagConfig Result { get; private set; }
    public string? OriginalTagName { get; }

    public TagEditDialog(IReadOnlyList<string> plcNames, TagConfig? existing = null)
    {
        InitializeComponent();

        OriginalTagName = existing?.TagName;
        Result = existing is null
            ? new TagConfig { PlcName = plcNames.FirstOrDefault() ?? "PLC_1" }
            : new TagConfig
            {
                TagName = existing.TagName,
                PlcName = existing.PlcName,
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

        foreach (PlcMemoryArea area in Enum.GetValues(typeof(PlcMemoryArea)))
        {
            AreaCombo.Items.Add(area);
        }
        AreaCombo.SelectedItem = Result.Area;

        foreach (TagDataType dt in Enum.GetValues(typeof(TagDataType)))
        {
            TypeCombo.Items.Add(dt);
        }
        TypeCombo.SelectedItem = Result.DataType;

        TagNameBox.Text = Result.TagName;
        DbBox.Text = Result.DbNumber.ToString();
        OffsetBox.Text = Result.OffsetText;
        ScaleBox.Text = Result.Scale.ToString("0.####");
        ModbusBox.Text = Result.ModbusAddress?.ToString() ?? string.Empty;
        StringLenBox.Text = Result.StringLength.ToString();
        DescBox.Text = Result.Description;

        UpdateAreaControlState();
        UpdateAddressPreview();
    }

    private void AddressInput_Changed(object sender, TextChangedEventArgs e) => UpdateAddressPreview();
    private void TypeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateAddressPreview();

    private void AreaCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateAreaControlState();
        UpdateAddressPreview();
    }

    private void UpdateAreaControlState()
    {
        if (DbBox is null) return;
        var area = AreaCombo.SelectedItem is PlcMemoryArea a ? a : PlcMemoryArea.DB;
        DbBox.IsEnabled = area == PlcMemoryArea.DB;
    }

    private void UpdateAddressPreview()
    {
        if (AddressPreviewText is null || TypeCombo.SelectedItem is not TagDataType dt) return;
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

        var area = AreaCombo.SelectedItem is PlcMemoryArea a ? a : PlcMemoryArea.DB;
        int dbNumber = 0;
        if (area == PlcMemoryArea.DB && (!int.TryParse(DbBox.Text.Trim(), out dbNumber) || dbNumber <= 0))
        {
            ShowError("DB 区点位的 DB 号必须为大于 0 的整数。");
            return;
        }

        var dataType = TypeCombo.SelectedItem is TagDataType dt ? dt : TagDataType.Real;
        if (!TagConfig.TryParseOffset(OffsetBox.Text.Trim(), dataType, out int byteOffset, out int bitOffset))
        {
            ShowError(dataType == TagDataType.Bool
                ? "Bool 类型偏移量格式应为 字节.位（如 2.1，位范围 0~7）。"
                : "偏移量必须为非负整数（如 0、2、4）。");
            return;
        }

        double scale = 1.0;
        if (!string.IsNullOrWhiteSpace(ScaleBox.Text))
        {
            if (!double.TryParse(ScaleBox.Text.Trim(), out scale) || scale == 0)
            {
                ShowError("缩放系数必须为非零数字。");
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
