using System.Globalization;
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
    private static readonly int[] RetryBackoffSeconds = [2, 5, 15, 30];

    private readonly TagHub _tagHub;
    private readonly Func<MySqlConfig> _configProvider;
    private readonly AppLogger _logger;
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);

    private CancellationTokenSource? _cts;
    private Task? _syncTask;
    private string? _ensuredTableKey;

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
        await _lifecycleLock.WaitAsync(ct);
        try
        {
            if (Status is ForwarderStatus.Running or ForwarderStatus.Starting || _cts is not null) return;

            var cfg = _configProvider();
            Status = ForwarderStatus.Starting;
            StatusMessage = "正在连接 MySQL...";

            var tableName = SanitizeTableName(cfg.TableName);
            bool initialFailed = false;
            try
            {
                await EnsureTableExistsAsync(cfg, tableName, ct);
                _ensuredTableKey = BuildTableKey(cfg, tableName);

                Status = ForwarderStatus.Running;
                StatusMessage = $"同步中（{cfg.Host}:{cfg.Port}/{cfg.Database}.{tableName}）";
                _logger.Info(Name, $"MySQL 实时表同步已启动，目标：{cfg.Host}:{cfg.Port}/{cfg.Database}.{tableName}");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                Status = ForwarderStatus.Stopped;
                StatusMessage = "已停止";
                return;
            }
            catch (Exception ex)
            {
                initialFailed = true;
                _ensuredTableKey = null;
                Status = ForwarderStatus.Error;
                var friendly = ErrorTranslator.TranslateMySqlError(ex);
                StatusMessage = $"{friendly}（将在后台自动重试）";
                _logger.Error(Name, StatusMessage, ex);
            }

            // Always start background sync loop so transient MySQL startup outages auto-recover
            _cts = new CancellationTokenSource();
            _syncTask = Task.Run(() => SyncLoopAsync(_cts.Token, startWithBackoff: initialFailed));
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task StopAsync()
    {
        await _lifecycleLock.WaitAsync();
        try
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

            _ensuredTableKey = null;
            Status = ForwarderStatus.Stopped;
            StatusMessage = "已停止";
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private static string BuildTableKey(MySqlConfig cfg, string tableName) =>
        $"{cfg.Host}:{cfg.Port}/{cfg.Database}.{tableName}";

    private async Task SyncLoopAsync(CancellationToken ct, bool startWithBackoff)
    {
        int consecutiveFailures = startWithBackoff ? 1 : 0;

        if (startWithBackoff)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(RetryBackoffSeconds[0]), ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }

        while (!ct.IsCancellationRequested)
        {
            var cfg = _configProvider();
            try
            {
                var tableName = SanitizeTableName(cfg.TableName);
                var tableKey = BuildTableKey(cfg, tableName);
                if (!string.Equals(_ensuredTableKey, tableKey, StringComparison.OrdinalIgnoreCase))
                {
                    await EnsureTableExistsAsync(cfg, tableName, ct);
                    _ensuredTableKey = tableKey;
                }

                var snapshot = _tagHub.GetSnapshot();
                if (snapshot.Count > 0)
                {
                    await UpsertBatchAsync(cfg, snapshot, ct);
                    Status = ForwarderStatus.Running;
                    StatusMessage = $"同步正常（最近写入 {snapshot.Count} 点 @ {DateTime.Now:HH:mm:ss}）";
                }
                else
                {
                    Status = ForwarderStatus.Running;
                    StatusMessage = $"同步中（{cfg.Host}:{cfg.Port}/{cfg.Database}.{tableName}）";
                }

                if (consecutiveFailures > 0)
                {
                    _logger.Info(Name, $"MySQL 实时表同步已恢复正常（{cfg.Host}:{cfg.Port}/{cfg.Database}.{tableName}）");
                    consecutiveFailures = 0;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _ensuredTableKey = null;
                consecutiveFailures++;
                var friendly = ErrorTranslator.TranslateMySqlError(ex);
                int waitSec = RetryBackoffSeconds[Math.Min(consecutiveFailures - 1, RetryBackoffSeconds.Length - 1)];
                Status = ForwarderStatus.Error;
                StatusMessage = $"{friendly}（{waitSec} 秒后重试）";

                if (consecutiveFailures == 1 || consecutiveFailures == 3 || consecutiveFailures % 10 == 0)
                {
                    _logger.Warn(Name, $"写入失败（连续第 {consecutiveFailures} 次，{waitSec} 秒后重试）：{friendly}");
                }
            }

            try
            {
                int delayMs = consecutiveFailures > 0
                    ? RetryBackoffSeconds[Math.Min(consecutiveFailures - 1, RetryBackoffSeconds.Length - 1)] * 1000
                    : Math.Clamp(cfg.SyncIntervalMs, 200, 60000);
                await Task.Delay(delayMs, ct);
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
                object safeValue;
                if (item.Value is null)
                {
                    safeValue = DBNull.Value;
                }
                else
                {
                    var formatted = FormatDbValue(item.Value);
                    safeValue = formatted.Length > 512 ? formatted[..512] : formatted;
                }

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

    internal static string FormatDbValue(object value) => value switch
    {
        bool b => b ? "True" : "False",
        float f => float.IsFinite(f) ? f.ToString("G7", CultureInfo.InvariantCulture) : f.ToString(CultureInfo.InvariantCulture),
        double d => double.IsFinite(d) ? d.ToString("G15", CultureInfo.InvariantCulture) : d.ToString(CultureInfo.InvariantCulture),
        IFormattable fmt => fmt.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty
    };
}
