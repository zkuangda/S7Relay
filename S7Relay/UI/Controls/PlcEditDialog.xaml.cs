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

        foreach (OpcUaSecurityMode secMode in Enum.GetValues(typeof(OpcUaSecurityMode)))
        {
            OpcUaSecurityCombo.Items.Add(new ComboBoxItem { Content = secMode.ToDisplayName(), Tag = secMode });
        }

        NameBox.Text = _editing.Name;
        IpBox.Text = _editing.IpAddress;
        RackBox.Text = _editing.Rack.ToString();
        SlotBox.Text = _editing.Slot.ToString();
        PollIntervalBox.Text = _editing.PollIntervalMs.ToString();
        TimeoutBox.Text = _editing.ReadTimeoutMs.ToString();
        OpcUaPortBox.Text = (_editing.OpcUaPort <= 0 ? 4840 : _editing.OpcUaPort).ToString();
        OpcUaEndpointBox.Text = _editing.OpcUaEndpointUrl;
        PlcUsernameBox.Text = _editing.PlcUsername;
        PlcPasswordBox.Password = _editing.PlcPassword;

        SelectComboByTag(ModelCombo, _editing.Model);
        SelectComboByTag(ProtocolCombo, _editing.EffectiveProtocol);
        SelectComboByTag(SecurityPolicyCombo, _editing.SecurityPolicy);
        SelectComboByTag(OpcUaSecurityCombo, _editing.OpcUaSecurityMode);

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

    private OpcUaSecurityMode GetSelectedOpcUaSecurityMode() =>
        OpcUaSecurityCombo.SelectedItem is ComboBoxItem { Tag: OpcUaSecurityMode s } ? s : OpcUaSecurityMode.Auto;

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

            if (model == PlcModel.GenericOpcUa)
            {
                SelectComboByTag(ProtocolCombo, PlcProtocolMode.OpcUa);
            }
            else if (model.SupportsS7CommPlus())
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
        bool isGenericOpcUa = model == PlcModel.GenericOpcUa;
        bool supportsPlus = model.SupportsS7CommPlus();

        if (isGenericOpcUa && GetSelectedProtocol() != PlcProtocolMode.OpcUa)
        {
            SelectComboByTag(ProtocolCombo, PlcProtocolMode.OpcUa);
        }
        else if (!supportsPlus && !isGenericOpcUa && !isSim && GetSelectedProtocol() != PlcProtocolMode.S7Classic)
        {
            SelectComboByTag(ProtocolCombo, PlcProtocolMode.S7Classic);
        }

        var protocol = model.NormalizeProtocol(GetSelectedProtocol());
        bool usesPlus = supportsPlus && protocol is PlcProtocolMode.Auto or PlcProtocolMode.S7CommPlus;
        bool usesOpcUa = !isSim && protocol == PlcProtocolMode.OpcUa;
        bool needsRackSlot = !isSim && protocol is not (PlcProtocolMode.S7CommPlus or PlcProtocolMode.OpcUa);

        ProtocolPanel.Visibility = isSim ? Visibility.Collapsed : Visibility.Visible;
        ProtocolCombo.IsEnabled = supportsPlus;
        OpcUaPanel.Visibility = usesOpcUa ? Visibility.Visible : Visibility.Collapsed;
        PasswordPanel.Visibility = (usesPlus || usesOpcUa) ? Visibility.Visible : Visibility.Collapsed;
        S7PlusAdvancedPanel.Visibility = usesPlus ? Visibility.Visible : Visibility.Collapsed;

        CredentialsHeaderText.Text = usesOpcUa
            ? "OPC UA 访问凭据（可选 · 匿名连接留空即可）"
            : "PLC 访问凭据（可选 · 仅保护级 PLC 需填写）";
        UsernameLabelText.Text = usesOpcUa ? "OPC UA 用户名（可选）" : "PLC 用户名（TIA V17+ 可选）";
        PasswordLabelText.Text = usesOpcUa ? "OPC UA 密码（可选）" : "PLC 访问密码（可选）";

        IpBox.IsEnabled = !isSim;
        RackBox.IsEnabled = needsRackSlot;
        SlotBox.IsEnabled = needsRackSlot;
        var noRackTip = usesOpcUa
            ? "OPC UA 协议通过 TCP 端点连接，无需设置机架/槽号"
            : "S7CommPlus 协议通过符号会话连接，无需设置机架/槽号";
        RackBox.ToolTip = needsRackSlot ? null : noRackTip;
        SlotBox.ToolTip = needsRackSlot ? null : noRackTip;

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
        bool usesOpcUa = model != PlcModel.Simulator && protocol == PlcProtocolMode.OpcUa;
        var opcUaEndpoint = OpcUaEndpointBox.Text.Trim();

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

        if (usesOpcUa)
        {
            if (!string.IsNullOrWhiteSpace(opcUaEndpoint))
            {
                if (!Uri.TryCreate(opcUaEndpoint, UriKind.Absolute, out var epUri) ||
                    !epUri.Scheme.Equals("opc.tcp", StringComparison.OrdinalIgnoreCase))
                {
                    ShowError("OPC UA 端点 URL 必须以 opc.tcp:// 开头（例如 opc.tcp://192.168.0.10:4840）。");
                    return;
                }
                if (string.IsNullOrWhiteSpace(ip))
                {
                    ip = epUri.Host;
                }
            }
            else if (string.IsNullOrWhiteSpace(ip))
            {
                ShowError("请输入 OPC UA 服务器 IP 地址或主机名，或填写完整端点 URL。");
                return;
            }
        }
        else if (model != PlcModel.Simulator && !IsValidIPv4(ip))
        {
            ShowError("请输入合法的 IPv4 地址（例如 192.168.0.1）。");
            return;
        }

        if (model == PlcModel.Simulator && string.IsNullOrWhiteSpace(ip))
        {
            ip = "127.0.0.1";
        }

        int opcUaPort = 4840;
        if (usesOpcUa && (!int.TryParse(OpcUaPortBox.Text.Trim(), out opcUaPort) || opcUaPort < 1 || opcUaPort > 65535))
        {
            ShowError("OPC UA 端口必须为 1~65535 之间的整数（默认 4840）。");
            return;
        }

        bool needsRackSlot = model != PlcModel.Simulator && protocol is not (PlcProtocolMode.S7CommPlus or PlcProtocolMode.OpcUa);
        short rack = _editing.Rack;
        short slot = _editing.Slot;
        if (needsRackSlot)
        {
            if (!short.TryParse(RackBox.Text.Trim(), out rack) || rack < 0)
            {
                ShowError("机架号 (Rack) 必须为非负整数。");
                return;
            }
            if (!short.TryParse(SlotBox.Text.Trim(), out slot) || slot < 0)
            {
                ShowError("槽号 (Slot) 必须为非负整数。");
                return;
            }
        }
        else
        {
            if (short.TryParse(RackBox.Text.Trim(), out short parsedRack) && parsedRack >= 0) rack = parsedRack;
            if (short.TryParse(SlotBox.Text.Trim(), out short parsedSlot) && parsedSlot >= 0) slot = parsedSlot;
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
        _editing.OpcUaPort = opcUaPort;
        _editing.OpcUaEndpointUrl = opcUaEndpoint;
        _editing.OpcUaSecurityMode = GetSelectedOpcUaSecurityMode();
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
