using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using S7Relay.Acquisition;
using S7Relay.Core.Models;
using S7Relay.Core.Services;

namespace S7Relay.UI.Controls;

public partial class PlcSymbolBrowserDialog
{
    private const string AllBlocksLabel = "全部数据块";

    private readonly List<SelectableSymbolRow> _allRows = new();
    private readonly ObservableCollection<SelectableSymbolRow> _filteredRows = new();
    private CancellationTokenSource? _scanCts;
    private bool _isScanning;
    private bool _suppressFilterEvents;
    private string _scannedPlcName = string.Empty;

    public string SelectedPlcName { get; private set; } = string.Empty;
    public List<TagConfig> SelectedTags { get; } = new();

    public PlcSymbolBrowserDialog(IEnumerable<PlcConfig> plcs, string? preferredPlcName = null)
    {
        InitializeComponent();

        SymbolGrid.ItemsSource = _filteredRows;
        BlockFilterCombo.Items.Add(AllBlocksLabel);
        BlockFilterCombo.SelectedIndex = 0;

        var eligible = plcs
            .Where(p => p.Model.SupportsOnlineBrowse() || p.EffectiveProtocol == PlcProtocolMode.OpcUa)
            .ToList();

        foreach (var plc in eligible)
        {
            var label = plc.Model == PlcModel.Simulator
                ? $"{plc.Name}（内置仿真符号演示）"
                : (plc.EffectiveProtocol == PlcProtocolMode.OpcUa
                    ? $"{plc.Name}（{plc.GetResolvedOpcUaEndpointUrl()} · OPC UA）"
                    : $"{plc.Name}（{plc.IpAddress} · {plc.Model.ToDisplayName()}）");
            PlcCombo.Items.Add(new ComboBoxItem { Content = label, Tag = plc });
        }

        if (PlcCombo.Items.Count > 0)
        {
            int preferredIdx = eligible.FindIndex(p =>
                !string.IsNullOrWhiteSpace(preferredPlcName) &&
                p.Name.Equals(preferredPlcName, StringComparison.OrdinalIgnoreCase));
            PlcCombo.SelectedIndex = preferredIdx >= 0 ? preferredIdx : 0;
        }
        else
        {
            ScanButton.IsEnabled = false;
            StatusText.Text = "当前尚无支持在线浏览的设备（S7-1200/1500 或 OPC UA 设备），请先点击「添加 PLC」配置目标设备。";
        }

        UpdateProtocolOptionControls();

        Closed += (_, _) =>
        {
            try { _scanCts?.Cancel(); } catch { }
            _scanCts?.Dispose();
        };
    }

    private PlcConfig? GetSelectedPlc() =>
        PlcCombo.SelectedItem is ComboBoxItem { Tag: PlcConfig plc } ? plc : null;

    private void UpdateProtocolOptionControls()
    {
        var plc = GetSelectedPlc();
        bool isOpcUa = plc is not null && plc.Model != PlcModel.Simulator && plc.EffectiveProtocol == PlcProtocolMode.OpcUa;
        ExpandArraysCheck.IsEnabled = !isOpcUa;
        if (isOpcUa)
        {
            ExpandArraysCheck.IsChecked = false;
            ExpandArraysCheck.ToolTip = "OPC UA 模式暂不支持自动展开数组元素，将跳过数组类型节点";
        }
        else
        {
            ExpandArraysCheck.ToolTip = null;
        }
    }

    private void PlcCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateProtocolOptionControls();
        if (_allRows.Count == 0) return;
        var current = GetSelectedPlc()?.Name ?? string.Empty;
        if (!current.Equals(_scannedPlcName, StringComparison.OrdinalIgnoreCase))
        {
            _allRows.Clear();
            _filteredRows.Clear();
            _scannedPlcName = string.Empty;
            _suppressFilterEvents = true;
            try
            {
                BlockFilterCombo.Items.Clear();
                BlockFilterCombo.Items.Add(AllBlocksLabel);
                BlockFilterCombo.SelectedIndex = 0;
            }
            finally
            {
                _suppressFilterEvents = false;
            }
            UpdateSelectionCountOnly();
            StatusText.Text = $"已切换至 {current}，请点击「连接并扫描」获取该设备的最新变量树。";
        }
    }

    private async void ScanButton_Click(object sender, RoutedEventArgs e)
    {
        var plc = GetSelectedPlc();
        if (plc is null || _isScanning) return;

        bool isOpcUa = plc.Model != PlcModel.Simulator && plc.EffectiveProtocol == PlcProtocolMode.OpcUa;

        _isScanning = true;
        ScanButton.IsEnabled = false;
        PlcCombo.IsEnabled = false;
        ImportButton.IsEnabled = false;
        StatusText.Text = isOpcUa
            ? $"正在通过 OPC UA 连接 {plc.Name}（{plc.GetResolvedOpcUaEndpointUrl()}）并浏览节点树..."
            : $"正在通过 S7CommPlus 连接 {plc.Name}（{plc.IpAddress}）并拉取变量目录...";

        _scanCts?.Cancel();
        _scanCts?.Dispose();
        _scanCts = new CancellationTokenSource();

        try
        {
            bool expandArrays = ExpandArraysCheck.IsChecked == true;
            bool loadComments = LoadCommentsCheck.IsChecked == true;
            var snapshot = isOpcUa
                ? await OpcUaBrowserService.BrowseAsync(plc, loadComments, _scanCts.Token)
                : await S7PlusBrowserService.BrowseAsync(plc, expandArrays, loadComments, _scanCts.Token);
            _scannedPlcName = plc.Name;

            _allRows.Clear();
            foreach (var sym in snapshot.Symbols)
            {
                _allRows.Add(new SelectableSymbolRow(sym));
            }

            _suppressFilterEvents = true;
            try
            {
                BlockFilterCombo.Items.Clear();
                BlockFilterCombo.Items.Add(AllBlocksLabel);
                foreach (var group in _allRows.Select(r => r.BlockGroup).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(g => g))
                {
                    BlockFilterCombo.Items.Add(group);
                }
                BlockFilterCombo.SelectedIndex = 0;
            }
            finally
            {
                _suppressFilterEvents = false;
            }

            ApplyFilter();
            UpdateSelectionSummary(snapshot);
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "已取消扫描。";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"扫描失败：{ErrorTranslator.TranslatePlcError(ex)}";
        }
        finally
        {
            _isScanning = false;
            ScanButton.IsEnabled = true;
            PlcCombo.IsEnabled = true;
            UpdateSelectionCountOnly();
        }
    }

    private void Filter_Changed(object sender, TextChangedEventArgs e)
    {
        if (!_suppressFilterEvents) ApplyFilter();
    }

    private void BlockFilterCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_suppressFilterEvents) ApplyFilter();
    }

    private void ApplyFilter()
    {
        var keyword = SearchBox?.Text.Trim() ?? string.Empty;
        var selectedBlock = BlockFilterCombo?.SelectedItem?.ToString();

        _filteredRows.Clear();
        IEnumerable<SelectableSymbolRow> query = _allRows;

        if (!string.IsNullOrWhiteSpace(selectedBlock) && selectedBlock != AllBlocksLabel)
        {
            query = query.Where(r => r.BlockGroup.Equals(selectedBlock, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(keyword))
        {
            query = query.Where(r =>
                r.SymbolPath.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                r.Comment.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                r.BlockGroup.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                r.PlcTypeName.Contains(keyword, StringComparison.OrdinalIgnoreCase));
        }

        foreach (var row in query)
        {
            _filteredRows.Add(row);
        }

        UpdateSelectionCountOnly();
    }

    private void SelectAllVisible_Click(object sender, RoutedEventArgs e)
    {
        foreach (var row in _filteredRows) row.IsSelected = true;
        UpdateSelectionCountOnly();
    }

    private void ClearSelection_Click(object sender, RoutedEventArgs e)
    {
        foreach (var row in _allRows) row.IsSelected = false;
        UpdateSelectionCountOnly();
    }

    private void ItemCheck_Click(object sender, RoutedEventArgs e) => UpdateSelectionCountOnly();

    private void UpdateSelectionSummary(PlcBrowseSnapshot snapshot)
    {
        var commentText = snapshot.CommentedCount > 0
            ? $"（含 {snapshot.CommentedCount} 条注释）"
            : string.Empty;
        var skippedText = snapshot.SkippedUnsupportedCount > 0
            ? $" · 已跳过 {snapshot.SkippedUnsupportedCount} 项数组/复合类型"
            : string.Empty;
        StatusText.Text = $"扫描成功 · {snapshot.ProtocolLabel} · {snapshot.CpuSummary} · 共 {snapshot.Symbols.Count} 个变量{commentText}{skippedText}";
        UpdateSelectionCountOnly();
    }

    private void UpdateSelectionCountOnly()
    {
        int selected = _allRows.Count(r => r.IsSelected);
        ImportButton.IsEnabled = selected > 0;
        ImportButton.Content = selected > 0 ? $"导入选中变量 ({selected})" : "导入选中变量";
    }

    private void ImportButton_Click(object sender, RoutedEventArgs e)
    {
        var plcName = !string.IsNullOrWhiteSpace(_scannedPlcName)
            ? _scannedPlcName
            : GetSelectedPlc()?.Name;
        if (string.IsNullOrWhiteSpace(plcName)) return;

        SelectedPlcName = plcName;
        SelectedTags.Clear();
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var row in _allRows.Where(r => r.IsSelected))
        {
            var tag = S7PlusBrowserService.ToTagConfig(row.Symbol, plcName);
            var uniqueName = tag.TagName;
            int suffix = 2;
            while (!usedNames.Add(uniqueName))
            {
                uniqueName = $"{tag.TagName}_{suffix++}";
            }
            tag.TagName = uniqueName;
            SelectedTags.Add(tag);
        }

        if (SelectedTags.Count == 0) return;
        DialogResult = true;
        Close();
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private sealed class SelectableSymbolRow : INotifyPropertyChanged
    {
        private bool _isSelected;
        public BrowsedPlcSymbol Symbol { get; }

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected != value)
                {
                    _isSelected = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
                }
            }
        }

        public string SymbolPath => Symbol.SymbolPath;
        public string Comment => Symbol.Comment;
        public string BlockGroup => Symbol.BlockGroup;
        public string PlcTypeName => Symbol.PlcTypeName;
        public TagDataType MappedDataType => Symbol.MappedDataType;
        public string OffsetHint => Symbol.OffsetHint;

        public event PropertyChangedEventHandler? PropertyChanged;

        public SelectableSymbolRow(BrowsedPlcSymbol symbol) => Symbol = symbol;
    }
}
