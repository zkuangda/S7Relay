using System.Net;
using System.Windows;
using System.Windows.Controls;
using S7Relay.Core.Models;

namespace S7Relay.UI.Controls;

public partial class PlcEditDialog
{
    private readonly PlcConfig _editing;
    private readonly bool _isNew;
    private bool _initializing = true;

    public PlcConfig Result => _editing;

    public PlcEditDialog(PlcConfig? existing = null)
    {
        InitializeComponent();

        _isNew = existing is null;
        _editing = existing ?? new PlcConfig();

        foreach (PlcModel model in Enum.GetValues(typeof(PlcModel)))
        {
            ModelCombo.Items.Add(new ComboBoxItem { Content = model.ToDisplayName(), Tag = model });
        }

        NameBox.Text = _editing.Name;
        IpBox.Text = _editing.IpAddress;
        RackBox.Text = _editing.Rack.ToString();
        SlotBox.Text = _editing.Slot.ToString();
        PollIntervalBox.Text = _editing.PollIntervalMs.ToString();
        TimeoutBox.Text = _editing.ReadTimeoutMs.ToString();

        for (int i = 0; i < ModelCombo.Items.Count; i++)
        {
            if (ModelCombo.Items[i] is ComboBoxItem item && item.Tag is PlcModel m && m == _editing.Model)
            {
                ModelCombo.SelectedIndex = i;
                break;
            }
        }

        UpdateHint();
        _initializing = false;
    }

    private PlcModel GetSelectedModel()
    {
        if (ModelCombo.SelectedItem is ComboBoxItem { Tag: PlcModel m })
            return m;
        return PlcModel.S71200;
    }

    private void ModelCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var model = GetSelectedModel();
        UpdateHint();
        if (!_initializing && _isNew)
        {
            var (rack, slot) = model.GetDefaultRackSlot();
            RackBox.Text = rack.ToString();
            SlotBox.Text = slot.ToString();
        }
    }

    private void UpdateHint()
    {
        var model = GetSelectedModel();
        HintText.Text = model.GetSetupHint();
        bool isSim = model == PlcModel.Simulator;
        IpBox.IsEnabled = !isSim;
        RackBox.IsEnabled = !isSim;
        SlotBox.IsEnabled = !isSim;
        if (isSim && string.IsNullOrWhiteSpace(IpBox.Text))
        {
            IpBox.Text = "127.0.0.1";
        }
    }

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        var name = NameBox.Text.Trim();
        var ip = IpBox.Text.Trim();

        var model = GetSelectedModel();
        if (string.IsNullOrWhiteSpace(name))
        {
            ShowError("请输入设备名称。");
            return;
        }
        if (model != PlcModel.Simulator && !IPAddress.TryParse(ip, out _))
        {
            ShowError("请输入合法的 IPv4 地址（例如 192.168.0.1）。");
            return;
        }
        if (model == PlcModel.Simulator && string.IsNullOrWhiteSpace(ip))
        {
            ip = "127.0.0.1";
        }
        if (!short.TryParse(RackBox.Text.Trim(), out short rack) || rack < 0)
        {
            ShowError("机架号 (Rack) 必须为非负整数。");
            return;
        }
        if (!short.TryParse(SlotBox.Text.Trim(), out short slot) || slot < 0)
        {
            ShowError("槽号 (Slot) 必须为非负整数。");
            return;
        }
        if (!int.TryParse(PollIntervalBox.Text.Trim(), out int pollMs) || pollMs < 50)
        {
            ShowError("采集周期不能小于 50 毫秒。");
            return;
        }
        if (!int.TryParse(TimeoutBox.Text.Trim(), out int timeoutMs) || timeoutMs < 500)
        {
            ShowError("读取超时不能小于 500 毫秒。");
            return;
        }

        _editing.Name = name;
        _editing.IpAddress = ip;
        _editing.Model = GetSelectedModel();
        _editing.Rack = rack;
        _editing.Slot = slot;
        _editing.PollIntervalMs = pollMs;
        _editing.ReadTimeoutMs = timeoutMs;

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
