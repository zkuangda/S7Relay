using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using S7Relay.Core;
using S7Relay.Core.Models;

namespace S7Relay.UI.ViewModels;

public sealed partial class MonitorTagRow : ObservableObject
{
    public string TagName { get; init; } = string.Empty;

    [ObservableProperty] private string _plcName = string.Empty;
    [ObservableProperty] private string _s7Address = string.Empty;
    [ObservableProperty] private string _dataTypeText = string.Empty;
    [ObservableProperty] private string _displayValue = "--";
    [ObservableProperty] private TagQuality _quality = TagQuality.NotStarted;
    [ObservableProperty] private string _qualityText = "未启动";
    [ObservableProperty] private string _updateTimeText = "--";
    [ObservableProperty] private string? _errorTooltip;
}

public sealed partial class MonitorViewModel : ObservableObject
{
    private readonly GatewayHost _host;

    [ObservableProperty] private string _searchText = string.Empty;
    [ObservableProperty] private bool _onlyAbnormal;
    [ObservableProperty] private int _totalCount;
    [ObservableProperty] private int _goodCount;
    [ObservableProperty] private int _abnormalCount;

    public ObservableCollection<MonitorTagRow> Rows { get; } = new();

    public MonitorViewModel(GatewayHost host)
    {
        _host = host;
    }

    partial void OnSearchTextChanged(string value) => RefreshFromHub();
    partial void OnOnlyAbnormalChanged(bool value) => RefreshFromHub();

    /// <summary>
    /// 仅由 UI 线程的 DispatcherTimer（默认 500ms）定时调用，从 TagHub 拉取最新快照。
    /// </summary>
    public void RefreshFromHub()
    {
        var snapshot = _host.TagHub.GetSnapshot();
        TotalCount = snapshot.Count;
        GoodCount = snapshot.Count(t => t.Quality == TagQuality.Good);
        AbnormalCount = snapshot.Count(t => t.Quality is TagQuality.Bad or TagQuality.Disconnected);

        var filter = SearchText?.Trim() ?? string.Empty;
        var filtered = snapshot.Where(t =>
        {
            if (OnlyAbnormal && t.Quality is not (TagQuality.Bad or TagQuality.Disconnected))
                return false;

            if (string.IsNullOrEmpty(filter))
                return true;

            return t.TagName.Contains(filter, StringComparison.OrdinalIgnoreCase)
                || t.S7Address.Contains(filter, StringComparison.OrdinalIgnoreCase)
                || t.PlcName.Contains(filter, StringComparison.OrdinalIgnoreCase);
        }).ToList();

        // Update in place if same keys to preserve scroll & selection
        if (Rows.Count == filtered.Count && Rows.Select(r => r.TagName).SequenceEqual(filtered.Select(f => f.TagName)))
        {
            for (int i = 0; i < filtered.Count; i++)
            {
                var item = filtered[i];
                var row = Rows[i];
                row.PlcName = item.PlcName;
                row.S7Address = item.S7Address;
                row.DataTypeText = item.DataType.ToString();
                row.DisplayValue = item.FormattedValue;
                row.Quality = item.Quality;
                row.QualityText = item.Quality.ToChineseText();
                row.UpdateTimeText = item.UpdateTime.ToString("HH:mm:ss.fff");
                row.ErrorTooltip = string.IsNullOrWhiteSpace(item.ErrorMessage) ? null : item.ErrorMessage;
            }
            return;
        }

        Rows.Clear();
        foreach (var item in filtered)
        {
            Rows.Add(new MonitorTagRow
            {
                TagName = item.TagName,
                PlcName = item.PlcName,
                S7Address = item.S7Address,
                DataTypeText = item.DataType.ToString(),
                DisplayValue = item.FormattedValue,
                Quality = item.Quality,
                QualityText = item.Quality.ToChineseText(),
                UpdateTimeText = item.UpdateTime.ToString("HH:mm:ss.fff"),
                ErrorTooltip = string.IsNullOrWhiteSpace(item.ErrorMessage) ? null : item.ErrorMessage
            });
        }
    }
}
