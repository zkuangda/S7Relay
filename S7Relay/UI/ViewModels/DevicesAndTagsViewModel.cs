using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using S7Relay.Acquisition;
using S7Relay.Acquisition.Parsers;
using S7Relay.Core;
using S7Relay.Core.Models;
using S7Relay.Core.Services;
using S7Relay.Forwarding;

namespace S7Relay.UI.ViewModels;

public sealed partial class PlcCardItem : ObservableObject
{
    public PlcConfig Model { get; }

    public string Name => Model.Name;
    public bool IsSimulator => Model.Model == PlcModel.Simulator;
    public string IpAddress => IsSimulator
        ? "本地模拟信号源（无需硬件）"
        : (Model.EffectiveProtocol == PlcProtocolMode.OpcUa
            ? Model.GetResolvedOpcUaEndpointUrl()
            : Model.IpAddress);
    public string ModelText => Model.Model.ToDisplayName();
    public string RackSlotText => IsSimulator
        ? $"周期 {Model.PollIntervalMs}ms"
        : Model.EffectiveProtocol switch
        {
            PlcProtocolMode.S7CommPlus => $"免 PUT/GET · {Model.PollIntervalMs}ms",
            PlcProtocolMode.OpcUa => $"OPC UA · {Model.OpcUaSecurityMode} · {Model.PollIntervalMs}ms",
            _ => $"Rack {Model.Rack} / Slot {Model.Slot} · {Model.PollIntervalMs}ms"
        };

    public bool IsEnabled
    {
        get => Model.IsEnabled;
        set
        {
            if (Model.IsEnabled != value)
            {
                Model.IsEnabled = value;
                OnPropertyChanged();
            }
        }
    }

    [ObservableProperty] private PlcConnectionState _connectionState = PlcConnectionState.Disconnected;
    [ObservableProperty] private string _stateText = "离线";
    [ObservableProperty] private string _statusMessage = "未启动";
    [ObservableProperty] private string _protocolBadge;
    [ObservableProperty] private bool _isTesting;
    [ObservableProperty] private string _simFaultButtonText = "模拟断线";

    public PlcCardItem(PlcConfig model)
    {
        Model = model;
        _protocolBadge = model.Model == PlcModel.Simulator
            ? "内置仿真"
            : model.EffectiveProtocol.ToShortBadge();
    }
}

public sealed partial class DevicesAndTagsViewModel : ObservableObject
{
    private const string AllPlcFilter = "全部 PLC";
    private readonly GatewayHost _host;

    public ObservableCollection<PlcCardItem> Plcs { get; } = new();
    public ObservableCollection<TagConfig> Tags { get; } = new();
    public ObservableCollection<string> PlcFilterOptions { get; } = new();

    [ObservableProperty] private string _selectedPlcFilter = AllPlcFilter;
    [ObservableProperty] private TagConfig? _selectedTag;
    [ObservableProperty] private string _statusNotice = string.Empty;
    [ObservableProperty] private bool _hasPendingHotReload;
    [ObservableProperty] private string _modbusConflictWarning = string.Empty;
    [ObservableProperty] private bool _hasModbusConflicts;

    public DevicesAndTagsViewModel(GatewayHost host)
    {
        _host = host;
        ReloadFromConfig();
    }

    partial void OnSelectedPlcFilterChanged(string value) => RefreshFilteredTags();

    public void ReloadFromConfig()
    {
        Plcs.Clear();
        PlcFilterOptions.Clear();
        PlcFilterOptions.Add(AllPlcFilter);

        foreach (var plc in _host.Config.Plcs)
        {
            Plcs.Add(new PlcCardItem(plc));
            PlcFilterOptions.Add(plc.Name);
        }

        if (!PlcFilterOptions.Contains(SelectedPlcFilter))
        {
            SelectedPlcFilter = AllPlcFilter;
        }

        RefreshFilteredTags();
        RefreshModbusConflicts();
    }

    private void RefreshFilteredTags()
    {
        Tags.Clear();
        IEnumerable<TagConfig> query = _host.Config.Tags;
        if (!string.IsNullOrWhiteSpace(SelectedPlcFilter) && SelectedPlcFilter != AllPlcFilter)
        {
            query = query.Where(t => t.PlcName.Equals(SelectedPlcFilter, StringComparison.OrdinalIgnoreCase));
        }

        foreach (var tag in query)
        {
            Tags.Add(tag);
        }
    }

    private void RefreshModbusConflicts()
    {
        var conflicts = ModbusAddressHelper.DetectConflicts(_host.Config.Tags);
        HasModbusConflicts = conflicts.Count > 0;
        ModbusConflictWarning = conflicts.Count == 0
            ? string.Empty
            : $"检测到 {conflicts.Count} 处 Modbus 寄存器地址冲突（例如：{conflicts[0]}），建议点击「自动分配 Modbus」一键修复。";
    }

    private void MarkConfigChangedIfRunning()
    {
        if (_host.IsRunning)
        {
            HasPendingHotReload = true;
        }
    }

    [RelayCommand]
    private async Task HotReloadAsync()
    {
        await _host.Acquisition.HotReloadAsync(_host.Config);
        HasPendingHotReload = false;
        StatusNotice = "采集引擎已热重载，最新设备与点表已生效（转发服务未中断）。";
    }

    public void RefreshPlcStatuses()
    {
        var statuses = _host.Acquisition.GetPlcStatuses();
        foreach (var card in Plcs)
        {
            if (statuses.TryGetValue(card.Name, out var st))
            {
                card.ConnectionState = st.State;
                card.StateText = st.State.ToChineseText();
                card.StatusMessage = st.Message;
                card.ProtocolBadge = st.ActiveProtocol;
                if (card.IsSimulator)
                {
                    card.SimFaultButtonText = st.IsSimulatingDisconnect ? "恢复在线" : "模拟断线";
                }
            }
            else
            {
                card.ConnectionState = PlcConnectionState.Disconnected;
                card.StateText = card.IsEnabled ? "未启动" : "已禁用";
                card.StatusMessage = card.IsEnabled ? "等待启动采集" : "已禁用此设备";
                card.ProtocolBadge = card.IsSimulator ? "内置仿真" : card.Model.EffectiveProtocol.ToShortBadge();
                if (card.IsSimulator)
                {
                    card.SimFaultButtonText = "模拟断线";
                }
            }
        }
    }

    public void AddOrUpdatePlc(PlcConfig config, bool isNew, string? originalPlcName = null)
    {
        int migratedTags = 0;
        if (isNew)
        {
            _host.Config.Plcs.Add(config);
        }
        else
        {
            int idx = _host.Config.Plcs.FindIndex(p =>
                (!string.IsNullOrWhiteSpace(config.Id) && p.Id == config.Id) ||
                (!string.IsNullOrWhiteSpace(originalPlcName) && p.Name.Equals(originalPlcName, StringComparison.OrdinalIgnoreCase)));
            if (idx >= 0) _host.Config.Plcs[idx] = config;
            else _host.Config.Plcs.Add(config);

            if (!string.IsNullOrWhiteSpace(originalPlcName) &&
                !originalPlcName.Equals(config.Name, StringComparison.OrdinalIgnoreCase))
            {
                foreach (var tag in _host.Config.Tags)
                {
                    if (tag.PlcName.Equals(originalPlcName, StringComparison.OrdinalIgnoreCase))
                    {
                        tag.PlcName = config.Name;
                        migratedTags++;
                    }
                }
            }
        }

        _host.SaveConfig();
        ReloadFromConfig();
        MarkConfigChangedIfRunning();
        StatusNotice = isNew
            ? $"已添加设备 {config.Name}（{config.Model.ToDisplayName()} · {config.EffectiveProtocol.ToShortBadge()}）"
            : (migratedTags > 0
                ? $"已更新设备 {config.Name}，并自动同步 {migratedTags} 个关联点位的所属 PLC"
                : $"已更新设备 {config.Name}");
        _host.Logger.Info("设备配置", StatusNotice);
    }

    public int CountTagsForPlc(string plcName) =>
        _host.Config.Tags.Count(t => t.PlcName.Equals(plcName, StringComparison.OrdinalIgnoreCase));

    [RelayCommand]
    private void DeletePlc(PlcCardItem? card) => DeletePlcWithOptions(card, removeAssociatedTags: false);

    public void DeletePlcWithOptions(PlcCardItem? card, bool removeAssociatedTags)
    {
        if (card is null) return;
        _host.Config.Plcs.Remove(card.Model);
        int removedTags = 0;
        if (removeAssociatedTags)
        {
            removedTags = _host.Config.Tags.RemoveAll(t => t.PlcName.Equals(card.Name, StringComparison.OrdinalIgnoreCase));
        }
        _host.SaveConfig();
        ReloadFromConfig();
        MarkConfigChangedIfRunning();
        StatusNotice = removedTags > 0
            ? $"已删除设备 {card.Name} 及关联的 {removedTags} 个点位"
            : $"已删除设备 {card.Name}";
        _host.Logger.Info("设备配置", StatusNotice);
    }

    [RelayCommand]
    private void ReconnectPlc(PlcCardItem? card)
    {
        if (card is null) return;
        if (!_host.Acquisition.IsRunning)
        {
            StatusNotice = "请先点击顶部「启动服务」后再执行操作。";
            return;
        }

        if (card.IsSimulator)
        {
            if (_host.Acquisition.ToggleSimulatorDisconnect(card.Name, out bool isDisconnected))
            {
                card.SimFaultButtonText = isDisconnected ? "恢复在线" : "模拟断线";
                StatusNotice = isDisconnected
                    ? $"已触发 {card.Name} 模拟断线，可在监控页/转发客户端观察断线报警与清零效果。"
                    : $"已恢复 {card.Name} 仿真在线运行。";
            }
            return;
        }

        if (_host.Acquisition.TriggerImmediateReconnect(card.Name))
        {
            StatusNotice = $"已向 {card.Name} 发送立即重连指令。";
        }
        else
        {
            StatusNotice = $"{card.Name} 当前未在采集通道中运行，请先启用或热重载采集。";
        }
    }

    [RelayCommand]
    private async Task CreateSimulatorDemoAsync()
    {
        const string simPlcName = "Sim_PLC";
        var existingSim = _host.Config.Plcs.FirstOrDefault(p => p.Name.Equals(simPlcName, StringComparison.OrdinalIgnoreCase));
        if (existingSim is null)
        {
            _host.Config.Plcs.Add(new PlcConfig
            {
                Name = simPlcName,
                IpAddress = "127.0.0.1",
                Model = PlcModel.Simulator,
                PollIntervalMs = 500,
                IsEnabled = true
            });
        }
        else if (existingSim.Model == PlcModel.Simulator && !existingSim.IsEnabled)
        {
            existingSim.IsEnabled = true;
        }

        var demoTags = new List<TagConfig>
        {
            new() { TagName = "Sim_Motor_Run", PlcName = simPlcName, Area = PlcMemoryArea.DB, DbNumber = 1, ByteOffset = 0, BitOffset = 0, DataType = TagDataType.Bool, Description = "仿真：电机运行状态（周期翻转）" },
            new() { TagName = "Sim_Alarm_Flag", PlcName = simPlcName, Area = PlcMemoryArea.M, DbNumber = 0, ByteOffset = 0, BitOffset = 0, DataType = TagDataType.Bool, Description = "仿真：M 区报警标志位" },
            new() { TagName = "Sim_Tank_Temp", PlcName = simPlcName, Area = PlcMemoryArea.DB, DbNumber = 1, ByteOffset = 2, DataType = TagDataType.Real, Description = "仿真：水箱温度 ℃（正弦波）" },
            new() { TagName = "Sim_Line_Pressure", PlcName = simPlcName, Area = PlcMemoryArea.DB, DbNumber = 1, ByteOffset = 6, DataType = TagDataType.Real, Description = "仿真：管路压力 MPa（正弦波）" },
            new() { TagName = "Sim_Motor_Speed", PlcName = simPlcName, Area = PlcMemoryArea.DB, DbNumber = 1, ByteOffset = 10, DataType = TagDataType.Int, Description = "仿真：电机转速 RPM" },
            new() { TagName = "Sim_Product_Count", PlcName = simPlcName, Area = PlcMemoryArea.DB, DbNumber = 1, ByteOffset = 12, DataType = TagDataType.DInt, Description = "仿真：累计产量（递增计数）" },
            new() { TagName = "Sim_Heartbeat", PlcName = simPlcName, Area = PlcMemoryArea.M, DbNumber = 0, ByteOffset = 20, DataType = TagDataType.Word, Description = "仿真：M 区心跳字 MW20" },
            new() { TagName = "Sim_Batch_SN", PlcName = simPlcName, Area = PlcMemoryArea.DB, DbNumber = 1, ByteOffset = 24, DataType = TagDataType.String, StringLength = 32, Description = "仿真：工单条码字符串" }
        };

        var demoNames = demoTags.Select(t => t.TagName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        int neededRegs = demoTags
            .Where(t => t.DataType != TagDataType.String)
            .Sum(t => t.DataType.GetModbusRegisterCount());

        var occupied = new HashSet<int>();
        int nextFreeIdx = 0;
        foreach (var existing in _host.Config.Tags)
        {
            if (demoNames.Contains(existing.TagName)) continue;
            if (!existing.ModbusAddress.HasValue || existing.DataType == TagDataType.String) continue;
            int startIdx = ModbusTcpForwarder.NormalizeHoldingRegisterIndex(existing.ModbusAddress.Value);
            int regCount = existing.DataType.GetModbusRegisterCount();
            if (startIdx < 0 || startIdx + regCount > ModbusAddressHelper.MaxHoldingRegisters) continue;
            for (int i = 0; i < regCount; i++) occupied.Add(startIdx + i);
            if (startIdx + regCount > nextFreeIdx) nextFreeIdx = startIdx + regCount;
        }

        int assignStartIdx = nextFreeIdx;
        if (assignStartIdx + neededRegs > ModbusAddressHelper.MaxHoldingRegisters)
        {
            // Existing tags sit near the top of the register range; find first contiguous free gap from 0
            assignStartIdx = -1;
            int run = 0;
            for (int idx = 0; idx < ModbusAddressHelper.MaxHoldingRegisters; idx++)
            {
                if (occupied.Contains(idx))
                {
                    run = 0;
                    continue;
                }
                run++;
                if (run >= neededRegs)
                {
                    assignStartIdx = idx - neededRegs + 1;
                    break;
                }
            }
        }

        if (assignStartIdx >= 0)
        {
            ModbusAddressHelper.AutoAssign(demoTags, 40001 + assignStartIdx);
        }
        MergeTags(demoTags);
        _host.SaveConfig();
        ReloadFromConfig();

        if (_host.IsRunning)
        {
            await _host.Acquisition.HotReloadAsync(_host.Config);
            HasPendingHotReload = false;
            StatusNotice = "已创建仿真 PLC 与 8 个演示点位并完成热重载！切换到「实时监控」即可看到动态数据。";
        }
        else
        {
            StatusNotice = "已创建仿真 PLC 与 8 个演示点位（含自动 Modbus 地址映射），点击顶部「启动服务」即可开始联调！";
        }
        _host.Logger.Info("仿真演示", StatusNotice);
    }

    [RelayCommand]
    private async Task TestPlcConnectionAsync(PlcCardItem? card)
    {
        if (card is null || card.IsTesting) return;
        card.IsTesting = true;
        StatusNotice = $"正在测试连接 {card.Name}...";
        try
        {
            var (success, message) = await S7Poller.TestConnectionAsync(card.Model);
            StatusNotice = $"[{card.Name}] {message}";
            if (success) _host.Logger.Info("连接测试", StatusNotice);
            else _host.Logger.Warn("连接测试", StatusNotice);
        }
        finally
        {
            card.IsTesting = false;
        }
    }

    public void TogglePlcEnabled(PlcCardItem card)
    {
        _host.SaveConfig();
        MarkConfigChangedIfRunning();
        StatusNotice = $"设备 {card.Name} 已{(card.IsEnabled ? "启用" : "禁用")}";
    }

    public void AddOrUpdateTag(TagConfig tag, string? originalTagName = null)
    {
        if (!string.IsNullOrWhiteSpace(originalTagName))
        {
            var idx = _host.Config.Tags.FindIndex(t => t.TagName.Equals(originalTagName, StringComparison.OrdinalIgnoreCase));
            // Remove any other colliding entry with the new tag name to guarantee global uniqueness
            for (int i = _host.Config.Tags.Count - 1; i >= 0; i--)
            {
                if (i != idx && _host.Config.Tags[i].TagName.Equals(tag.TagName, StringComparison.OrdinalIgnoreCase))
                {
                    _host.Config.Tags.RemoveAt(i);
                    if (i < idx) idx--;
                }
            }

            if (idx >= 0) _host.Config.Tags[idx] = tag;
            else _host.Config.Tags.Add(tag);
        }
        else
        {
            var idx = _host.Config.Tags.FindIndex(t => t.TagName.Equals(tag.TagName, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0) _host.Config.Tags[idx] = tag;
            else _host.Config.Tags.Add(tag);
        }

        _host.SaveConfig();
        ReloadFromConfig();
        MarkConfigChangedIfRunning();
        StatusNotice = $"已保存点位 {tag.TagName}（{tag.S7Address}）";
    }

    [RelayCommand]
    private void DeleteTag(TagConfig? tag)
    {
        var target = tag ?? SelectedTag;
        if (target is null) return;
        _host.Config.Tags.Remove(target);
        _host.SaveConfig();
        ReloadFromConfig();
        MarkConfigChangedIfRunning();
        StatusNotice = $"已删除点位 {target.TagName}";
    }

    public int DeleteSelectedTags(IEnumerable<TagConfig> selected)
    {
        var list = selected.ToList();
        if (list.Count == 0) return 0;

        foreach (var tag in list)
        {
            _host.Config.Tags.Remove(tag);
        }
        _host.SaveConfig();
        ReloadFromConfig();
        MarkConfigChangedIfRunning();
        StatusNotice = $"已批量删除 {list.Count} 个点位";
        _host.Logger.Info("点表管理", StatusNotice);
        return list.Count;
    }

    public void ClearAllTags()
    {
        int count = _host.Config.Tags.Count;
        if (count == 0) return;

        _host.Config.Tags.Clear();
        _host.SaveConfig();
        ReloadFromConfig();
        MarkConfigChangedIfRunning();
        StatusNotice = $"已清空全部 {count} 个点位";
        _host.Logger.Info("点表管理", StatusNotice);
    }

    public bool IsFilteredToSinglePlc =>
        !string.IsNullOrWhiteSpace(SelectedPlcFilter) && SelectedPlcFilter != AllPlcFilter;

    public void ClearVisibleTags()
    {
        if (!IsFilteredToSinglePlc)
        {
            ClearAllTags();
            return;
        }

        var plcName = SelectedPlcFilter;
        int removed = _host.Config.Tags.RemoveAll(t => t.PlcName.Equals(plcName, StringComparison.OrdinalIgnoreCase));
        if (removed == 0) return;

        _host.SaveConfig();
        ReloadFromConfig();
        MarkConfigChangedIfRunning();
        StatusNotice = $"已清空 {plcName} 下的 {removed} 个点位";
        _host.Logger.Info("点表管理", StatusNotice);
    }

    [RelayCommand]
    private void AutoAssignModbus()
    {
        int count = ModbusAddressHelper.AutoAssign(_host.Config.Tags, 40001);
        _host.SaveConfig();
        ReloadFromConfig();
        StatusNotice = $"已为 {count} 个点位自动分配连续无冲突 Modbus 保持寄存器地址（从 40001 起始）";
        _host.Logger.Info("点表管理", StatusNotice);
    }

    public (int Imported, List<string> Warnings) ImportDbFile(string filePath, string plcName, int defaultDbNumber)
    {
        var result = DbSourceParser.ParseFile(filePath, plcName, defaultDbNumber);
        var normalized = NormalizeIncomingTagsForPlc(result.Tags, plcName);
        int count = MergeTags(normalized);
        _host.SaveConfig();
        ReloadFromConfig();
        MarkConfigChangedIfRunning();
        StatusNotice = $"从 .db 文件成功导入 {count} 个点位" + (result.Warnings.Count > 0 ? $"（{result.Warnings.Count} 条提示）" : string.Empty);
        _host.Logger.Info("点表导入", StatusNotice);
        return (count, result.Warnings);
    }

    public (int Imported, List<string> Warnings) ImportExcelFile(string filePath)
    {
        var fallbackPlc = _host.Config.Plcs.FirstOrDefault()?.Name ?? "PLC_1";
        var result = ExcelTagParser.Import(filePath, fallbackPlc);
        int count = MergeTags(result.Tags);
        _host.SaveConfig();
        ReloadFromConfig();
        MarkConfigChangedIfRunning();
        StatusNotice = $"从 Excel 成功导入 {count} 个点位" + (result.Warnings.Count > 0 ? $"（{result.Warnings.Count} 条警告）" : string.Empty);
        _host.Logger.Info("点表导入", StatusNotice);
        return (count, result.Warnings);
    }

    public void ExportExcelTemplate(string filePath)
    {
        var defaultPlc = _host.Config.Plcs.FirstOrDefault()?.Name ?? "PLC_1";
        ExcelTagParser.ExportTemplate(filePath, _host.Config.Tags, defaultPlc);
        StatusNotice = $"点表模板已导出至：{filePath}";
        _host.Logger.Info("点表导出", StatusNotice);
    }

    private List<TagConfig> NormalizeIncomingTagsForPlc(IEnumerable<TagConfig> incomingTags, string plcName)
    {
        // Prevent silently overwriting a tag belonging to a DIFFERENT PLC when two PLCs share identical DB/variable names
        var otherPlcNames = _host.Config.Tags
            .Where(existing => !existing.PlcName.Equals(plcName, StringComparison.OrdinalIgnoreCase))
            .Select(existing => existing.TagName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var safePrefix = S7PlusBrowserService.MakeSafeTagName(plcName);
        var batchUsed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var normalized = new List<TagConfig>();

        foreach (var incoming in incomingTags)
        {
            var candidate = incoming.TagName;
            if (otherPlcNames.Contains(candidate) || !batchUsed.Add(candidate))
            {
                var basePrefixed = $"{safePrefix}_{incoming.TagName}";
                candidate = basePrefixed;
                int suffix = 2;
                while (otherPlcNames.Contains(candidate) || !batchUsed.Add(candidate))
                {
                    candidate = $"{basePrefixed}_{suffix++}";
                }
                incoming.TagName = candidate;
            }
            normalized.Add(incoming);
        }

        return normalized;
    }

    private int MergeTags(IEnumerable<TagConfig> incoming)
    {
        int count = 0;
        foreach (var tag in incoming)
        {
            var idx = _host.Config.Tags.FindIndex(t => t.TagName.Equals(tag.TagName, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0) _host.Config.Tags[idx] = tag;
            else _host.Config.Tags.Add(tag);
            count++;
        }
        return count;
    }

    public int ImportBrowsedTags(IEnumerable<TagConfig> browsedTags, string plcName)
    {
        var normalized = NormalizeIncomingTagsForPlc(browsedTags, plcName);
        int count = MergeTags(normalized);
        _host.SaveConfig();
        ReloadFromConfig();
        MarkConfigChangedIfRunning();
        StatusNotice = $"已从 {plcName} 在线浏览并导入 {count} 个符号点位";
        _host.Logger.Info("在线浏览", StatusNotice);
        return count;
    }

    public IReadOnlyList<PlcConfig> GetPlcConfigs() => _host.Config.Plcs;

    public IReadOnlyList<string> GetTagNames() => _host.Config.Tags.Select(t => t.TagName).ToList();

    public IReadOnlyList<string> GetPlcNames()
    {
        var names = _host.Config.Plcs.Select(p => p.Name).ToList();
        if (names.Count == 0) names.Add("PLC_1");
        return names;
    }
}
