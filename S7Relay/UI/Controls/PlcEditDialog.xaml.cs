using System.Net;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Controls;
using S7Relay.Core.Models;

namespace S7Relay.UI.Controls;

public partial class PlcEditDialog
{
    private readonly PlcConfig _editing;
    private readonly bool _isNew;
    private readonly HashSet<string> _otherPlcNames;
    private bool _initializing = true;

    public PlcConfig Result => _editing;
    public string? OriginalPlcName { get; }

    public PlcEditDialog(PlcConfig? existing = null, IEnumerable<string>? existingPlcNames = null)
    {
        InitializeComponent();

        _isNew = existing is null;
        OriginalPlcName = existing?.Name;
        _editing = existing?.Clone() ?? new PlcConfig();
        _otherPlcNames = new HashSet<string>(
            (existingPlcNames ?? Array.Empty<string>())
                .Where(n => !string.IsNullOrWhiteSpace(n) &&
                            (OriginalPlcName is null || !n.Equals(OriginalPlcName, StringComparison.OrdinalIgnoreCase))),
            StringComparer.OrdinalIgnoreCase);

        foreach (PlcModel model in Enum.GetValues(typeof(PlcModel)))
        {
            ModelCombo.Items.Add(new ComboBoxItem { Content = model.ToDisplayName(), Tag = model });
        }

        foreach (PlcProtocolMode proto in Enum.GetValues(typeof(PlcProtocolMode)))
        {
            ProtocolCombo.Items.Add(new ComboBoxItem { Content = proto.ToDisplayName(), Tag = proto });
        }

        foreach (S7PlusSecurityPolicy policy in Enum.GetValues(typeof(S7PlusSecurityPolicy)))
        {
            SecurityPolicyCombo.Items.Add(new ComboBoxItem { Content = policy.ToDisplayName(), Tag = policy });
        }

        NameBox.Text = _editing.Name;
        IpBox.Text = _editing.IpAddress;
        RackBox.Text = _editing.Rack.ToString();
        SlotBox.Text = _editing.Slot.ToString();
        PollIntervalBox.Text = _editing.PollIntervalMs.ToString();
        TimeoutBox.Text = _editing.ReadTimeoutMs.ToString();
        PlcUsernameBox.Text = _editing.PlcUsername;
        PlcPasswordBox.Password = _editing.PlcPassword;

        SelectComboByTag(ModelCombo, _editing.Model);
        SelectComboByTag(ProtocolCombo, _editing.EffectiveProtocol);
        SelectComboByTag(SecurityPolicyCombo, _editing.SecurityPolicy);

        UpdateUiState();
        _initializing = false;
    }

    private static void SelectComboByTag<TEnum>(System.Windows.Controls.ComboBox combo, TEnum value) where TEnum : struct
    {
        for (int i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem item && item.Tag is TEnum v && EqualityComparer<TEnum>.Default.Equals(v, value))
            {
                combo.SelectedIndex = i;
                return;
            }
        }
        if (combo.Items.Count > 0) combo.SelectedIndex = 0;
    }

    private PlcModel GetSelectedModel() =>
        ModelCombo.SelectedItem is ComboBoxItem { Tag: PlcModel m } ? m : PlcModel.S71200;

    private PlcProtocolMode GetSelectedProtocol() =>
        ProtocolCombo.SelectedItem is ComboBoxItem { Tag: PlcProtocolMode p } ? p : PlcProtocolMode.Auto;

    private S7PlusSecurityPolicy GetSelectedSecurityPolicy() =>
        SecurityPolicyCombo.SelectedItem is ComboBoxItem { Tag: S7PlusSecurityPolicy s } ? s : S7PlusSecurityPolicy.Auto;

    private void ModelCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var model = GetSelectedModel();
        if (!_initializing)
        {
            if (_isNew)
            {
                var (rack, slot) = model.GetDefaultRackSlot();
                RackBox.Text = rack.ToString();
                SlotBox.Text = slot.ToString();
            }

            if (model.SupportsS7CommPlus())
            {
                if (_isNew) SelectComboByTag(ProtocolCombo, PlcProtocolMode.Auto);
            }
            else if (model != PlcModel.Simulator)
            {
                SelectComboByTag(ProtocolCombo, PlcProtocolMode.S7Classic);
            }
        }

        UpdateUiState();
    }

    private void ProtocolCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_initializing)
        {
            UpdateUiState();
        }
    }

    private void UpdateUiState()
    {
        var model = GetSelectedModel();
        bool isSim = model == PlcModel.Simulator;
        bool supportsPlus = model.SupportsS7CommPlus();

        if (!supportsPlus && !isSim && GetSelectedProtocol() != PlcProtocolMode.S7Classic)
        {
            SelectComboByTag(ProtocolCombo, PlcProtocolMode.S7Classic);
        }

        var protocol = model.NormalizeProtocol(GetSelectedProtocol());
        bool usesPlus = supportsPlus && protocol is PlcProtocolMode.Auto or PlcProtocolMode.S7CommPlus;
        bool needsRackSlot = !isSim && protocol != PlcProtocolMode.S7CommPlus;

        ProtocolPanel.Visibility = isSim ? Visibility.Collapsed : Visibility.Visible;
        ProtocolCombo.IsEnabled = supportsPlus;
        PasswordPanel.Visibility = usesPlus ? Visibility.Visible : Visibility.Collapsed;
        S7PlusAdvancedPanel.Visibility = usesPlus ? Visibility.Visible : Visibility.Collapsed;

        IpBox.IsEnabled = !isSim;
        RackBox.IsEnabled = needsRackSlot;
        SlotBox.IsEnabled = needsRackSlot;
        RackBox.ToolTip = needsRackSlot ? null : "S7CommPlus 协议通过符号会话连接，无需设置机架号";
        SlotBox.ToolTip = needsRackSlot ? null : "S7CommPlus 协议通过符号会话连接，无需设置槽号";

        if (isSim && string.IsNullOrWhiteSpace(IpBox.Text))
        {
            IpBox.Text = "127.0.0.1";
        }

        HintText.Text = model.GetSetupHint(protocol);
    }

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        var name = NameBox.Text.Trim();
        var ip = IpBox.Text.Trim();
        var model = GetSelectedModel();
        var protocol = model.NormalizeProtocol(GetSelectedProtocol());

        if (string.IsNullOrWhiteSpace(name))
        {
            ShowError("请输入设备名称。");
            return;
        }
        if (_otherPlcNames.Contains(name))
        {
            ShowError($"已存在名为“{name}”的 PLC 设备，请使用唯一名称。");
            return;
        }
        if (model != PlcModel.Simulator && !IsValidIPv4(ip))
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
        _editing.Model = model;
        _editing.Protocol = protocol;
        _editing.SecurityPolicy = GetSelectedSecurityPolicy();
        _editing.PlcUsername = PlcUsernameBox.Text.Trim();
        _editing.PlcPassword = PlcPasswordBox.Password ?? string.Empty;
        _editing.Rack = rack;
        _editing.Slot = slot;
        _editing.PollIntervalMs = pollMs;
        _editing.ReadTimeoutMs = timeoutMs;

        DialogResult = true;
        Close();
    }

    private static bool IsValidIPv4(string ip)
    {
        if (string.IsNullOrWhiteSpace(ip)) return false;
        var parts = ip.Split('.');
        if (parts.Length != 4) return false;
        return IPAddress.TryParse(ip, out var addr) && addr.AddressFamily == AddressFamily.InterNetwork;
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
