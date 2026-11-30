using System.Collections.Concurrent;
using S7Relay.Core.Models;

namespace S7Relay.Core;

/// <summary>
/// 全局内存数据总线：南向采集线程只写，北向转发与 UI 只读，彻底消除跨层阻塞。
/// </summary>
public sealed class TagHub
{
    private readonly ConcurrentDictionary<string, TagRuntimeData> _tags = new(StringComparer.OrdinalIgnoreCase);

    public int Count => _tags.Count;

    /// <summary>
    /// 同步注册当前配置的点位表（保留已有运行态值，移除已删除点位）。
    /// </summary>
    public void SyncTags(IEnumerable<TagConfig> tagConfigs)
    {
        var activeNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var cfg in tagConfigs)
        {
            if (string.IsNullOrWhiteSpace(cfg.TagName)) continue;
            activeNames.Add(cfg.TagName);

            _tags.AddOrUpdate(
                cfg.TagName,
                _ => new TagRuntimeData
                {
                    TagName = cfg.TagName,
                    PlcName = cfg.PlcName,
                    S7Address = cfg.S7Address,
                    DataType = cfg.DataType,
                    Value = null,
                    Quality = TagQuality.NotStarted,
                    UpdateTime = DateTime.Now
                },
                (_, existing) =>
                {
                    var updated = existing.Clone();
                    updated.PlcName = cfg.PlcName;
                    updated.S7Address = cfg.S7Address;
                    updated.DataType = cfg.DataType;
                    return updated;
                });
        }

        foreach (var key in _tags.Keys)
        {
            if (!activeNames.Contains(key))
            {
                _tags.TryRemove(key, out _);
            }
        }
    }

    public void UpdateTag(string tagName, string plcName, string s7Address, TagDataType dataType, object? value, TagQuality quality, string? errorMessage = null)
    {
        var now = DateTime.Now;
        var entry = new TagRuntimeData
        {
            TagName = tagName,
            PlcName = plcName,
            S7Address = s7Address,
            DataType = dataType,
            Value = value,
            Quality = quality,
            UpdateTime = now,
            ErrorMessage = errorMessage
        };
        _tags[tagName] = entry;
    }

    public void MarkPlcQuality(string plcName, TagQuality quality, string? errorMessage = null)
    {
        var now = DateTime.Now;
        foreach (var kvp in _tags)
        {
            if (string.Equals(kvp.Value.PlcName, plcName, StringComparison.OrdinalIgnoreCase))
            {
                var updated = kvp.Value.Clone();
                updated.Quality = quality;
                updated.UpdateTime = now;
                updated.ErrorMessage = errorMessage;
                _tags[kvp.Key] = updated;
            }
        }
    }

    public bool TryGet(string tagName, out TagRuntimeData? data) => _tags.TryGetValue(tagName, out data);

    public IReadOnlyList<TagRuntimeData> GetSnapshot()
    {
        return _tags.Values
            .OrderBy(t => t.PlcName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(t => t.TagName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public void Clear() => _tags.Clear();
}
