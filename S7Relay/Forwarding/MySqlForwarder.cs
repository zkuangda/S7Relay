using System.Text;
using System.Text.RegularExpressions;
using MySqlConnector;
using S7Relay.Core;
using S7Relay.Core.Models;
using S7Relay.Core.Services;

namespace S7Relay.Forwarding;

/// <summary>
/// 模块 3：MySQL 实时表同步。
/// 仅维护单张实时表 plc_realtime_data，按可配置周期拼装单条批量 UPSERT 语句写入。
/// </summary>
public sealed partial class MySqlForwarder : IForwarder
{
    private readonly TagHub _tagHub;
    private readonly Func<MySqlConfig> _configProvider;
    private readonly AppLogger _logger;

    private CancellationTokenSource? _cts;
    private Task? _syncTask;

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex SafeTableNameRegex();

    public string Name => "MySQL 实时表";

    public bool IsEnabled
    {
        get => _configProvider().IsEnabled;
        set => _configProvider().IsEnabled = value;
    }

    public ForwarderStatus Status { get; private set; } = ForwarderStatus.Stopped;
    public string StatusMessage { get; private set; } = "已停止";

    public MySqlForwarder(TagHub tagHub, Func<MySqlConfig> configProvider, AppLogger logger)
    {
        _tagHub = tagHub;
        _configProvider = configProvider;
        _logger = logger;
    }

    public async Task StartAsync(CancellationToken ct = default)
    {
        if (Status == ForwarderStatus.Running) return;

        var cfg = _configProvider();
        Status = ForwarderStatus.Starting;
        StatusMessage = "正在连接 MySQL...";

        try
        {
            var tableName = SanitizeTableName(cfg.TableName);
            await EnsureTableExistsAsync(cfg, tableName, ct);

            _cts = new CancellationTokenSource();
            _syncTask = Task.Run(() => SyncLoopAsync(_cts.Token));

            Status = ForwarderStatus.Running;
            StatusMessage = $"同步中（{cfg.Host}:{cfg.Port}/{cfg.Database}.{tableName}）";
            _logger.Info(Name, $"MySQL 实时表同步已启动，目标：{cfg.Host}:{cfg.Port}/{cfg.Database}.{tableName}");
        }
        catch (Exception ex)
        {
            Status = ForwarderStatus.Error;
            StatusMessage = ErrorTranslator.TranslateMySqlError(ex);
            _logger.Error(Name, StatusMessage, ex);
        }
    }

    public async Task StopAsync()
    {
        if (_cts is not null)
        {
            try
            {
                await _cts.CancelAsync();
                if (_syncTask is not null)
                {
                    await _syncTask.WaitAsync(TimeSpan.FromSeconds(5));
                }
            }
            catch
            {
                // ignore
            }
            _cts.Dispose();
            _cts = null;
            _syncTask = null;
            _logger.Info(Name, "MySQL 实时表同步已停止");
        }

        Status = ForwarderStatus.Stopped;
        StatusMessage = "已停止";
    }

    private async Task SyncLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var cfg = _configProvider();
            try
            {
                var snapshot = _tagHub.GetSnapshot();
                if (snapshot.Count > 0)
                {
                    await UpsertBatchAsync(cfg, snapshot, ct);
                    Status = ForwarderStatus.Running;
                    StatusMessage = $"同步正常（最近写入 {snapshot.Count} 点 @ {DateTime.Now:HH:mm:ss}）";
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                var friendly = ErrorTranslator.TranslateMySqlError(ex);
                Status = ForwarderStatus.Error;
                StatusMessage = friendly;
                _logger.Warn(Name, $"写入失败：{friendly}");
            }

            try
            {
                await Task.Delay(Math.Clamp(cfg.SyncIntervalMs, 200, 60000), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private static async Task EnsureTableExistsAsync(MySqlConfig cfg, string tableName, CancellationToken ct)
    {
        await using var conn = new MySqlConnection(cfg.BuildConnectionString());
        await conn.OpenAsync(ct);

        var sql = $"""
            CREATE TABLE IF NOT EXISTS `{tableName}` (
                `tag_name` VARCHAR(191) NOT NULL,
                `tag_value` VARCHAR(512) NULL,
                `data_type` VARCHAR(32) NOT NULL,
                `quality` VARCHAR(32) NOT NULL,
                `update_time` DATETIME(3) NOT NULL,
                PRIMARY KEY (`tag_name`)
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;
            """;

        await using var cmd = new MySqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task UpsertBatchAsync(MySqlConfig cfg, IReadOnlyList<TagRuntimeData> items, CancellationToken ct)
    {
        var tableName = SanitizeTableName(cfg.TableName);
        await using var conn = new MySqlConnection(cfg.BuildConnectionString());
        await conn.OpenAsync(ct);

        // Chunk by 200 rows per batch statement to keep packet size clean
        const int batchSize = 200;
        for (int offset = 0; offset < items.Count; offset += batchSize)
        {
            int count = Math.Min(batchSize, items.Count - offset);
            var sb = new StringBuilder();
            sb.Append($"INSERT INTO `{tableName}` (`tag_name`, `tag_value`, `data_type`, `quality`, `update_time`) VALUES ");

            await using var cmd = new MySqlCommand { Connection = conn };
            for (int i = 0; i < count; i++)
            {
                var item = items[offset + i];
                if (i > 0) sb.Append(',');
                sb.Append($"(@n{i}, @v{i}, @t{i}, @q{i}, @u{i})");

                var safeTagName = item.TagName.Length > 191 ? item.TagName[..191] : item.TagName;
                object safeValue = item.Value is null
                    ? DBNull.Value
                    : (item.FormattedValue.Length > 512 ? item.FormattedValue[..512] : item.FormattedValue);

                cmd.Parameters.AddWithValue($"@n{i}", safeTagName);
                cmd.Parameters.AddWithValue($"@v{i}", safeValue);
                cmd.Parameters.AddWithValue($"@t{i}", item.DataType.ToString());
                cmd.Parameters.AddWithValue($"@q{i}", item.Quality.ToString());
                cmd.Parameters.AddWithValue($"@u{i}", item.UpdateTime);
            }

            sb.Append(" ON DUPLICATE KEY UPDATE `tag_value`=VALUES(`tag_value`), `data_type`=VALUES(`data_type`), `quality`=VALUES(`quality`), `update_time`=VALUES(`update_time`);");
            cmd.CommandText = sb.ToString();
            await cmd.ExecuteNonQueryAsync(ct);
        }
    }

    public static async Task<(bool Success, string Message)> TestConnectionAsync(MySqlConfig cfg, CancellationToken ct = default)
    {
        try
        {
            var tableName = SanitizeTableName(cfg.TableName);
            await EnsureTableExistsAsync(cfg, tableName, ct);
            return (true, $"MySQL 连接成功！实时表 `{tableName}` 已就绪。");
        }
        catch (Exception ex)
        {
            return (false, ErrorTranslator.TranslateMySqlError(ex));
        }
    }

    public static string SanitizeTableName(string? tableName)
    {
        if (!string.IsNullOrWhiteSpace(tableName) && SafeTableNameRegex().IsMatch(tableName.Trim()))
            return tableName.Trim();
        return "plc_realtime_data";
    }
}
