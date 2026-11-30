using System.Collections.Concurrent;
using System.IO;
using Serilog;
using Serilog.Events;

namespace S7Relay.Core.Services;

public enum AppLogLevel
{
    Info,
    Warning,
    Error
}

public sealed record LogEntry(
    DateTime Timestamp,
    AppLogLevel Level,
    string Source,
    string Message)
{
    public string LevelText => Level switch
    {
        AppLogLevel.Info => "信息",
        AppLogLevel.Warning => "警告",
        AppLogLevel.Error => "错误",
        _ => "信息"
    };
}

/// <summary>
/// 统一日志服务：Serilog 按 10MB / 7天自动滚动清理，同时内存保留最近 200 条供 UI 实时查看。
/// </summary>
public sealed class AppLogger : IDisposable
{
    private const int MaxMemoryLogs = 200;
    private readonly ConcurrentQueue<LogEntry> _recentLogs = new();
    private readonly Serilog.Core.Logger _serilog;
    private long _sequence;

    public string LogDirectory { get; }
    public long Sequence => Interlocked.Read(ref _sequence);

    public AppLogger(string? logDirectory = null)
    {
        LogDirectory = string.IsNullOrWhiteSpace(logDirectory)
            ? Path.Combine(AppContext.BaseDirectory, "logs")
            : logDirectory;

        Directory.CreateDirectory(LogDirectory);

        var logFilePath = Path.Combine(LogDirectory, "s7relay-.log");
        _serilog = new LoggerConfiguration()
            .MinimumLevel.Information()
            .WriteTo.File(
                path: logFilePath,
                rollingInterval: RollingInterval.Day,
                fileSizeLimitBytes: 10 * 1024 * 1024, // 10MB
                rollOnFileSizeLimit: true,
                retainedFileCountLimit: 7,
                retainedFileTimeLimit: TimeSpan.FromDays(7),
                outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff} [{Level:u3}] {Message:lj}{NewLine}{Exception}")
            .CreateLogger();
    }

    public void Info(string source, string message) => Write(AppLogLevel.Info, source, message);
    public void Warn(string source, string message) => Write(AppLogLevel.Warning, source, message);
    public void Error(string source, string message, Exception? ex = null) => Write(AppLogLevel.Error, source, message, ex);

    private void Write(AppLogLevel level, string source, string message, Exception? ex = null)
    {
        var entry = new LogEntry(DateTime.Now, level, source, message);
        _recentLogs.Enqueue(entry);
        while (_recentLogs.Count > MaxMemoryLogs)
        {
            _recentLogs.TryDequeue(out _);
        }
        Interlocked.Increment(ref _sequence);

        switch (level)
        {
            case AppLogLevel.Info:
                _serilog.Information("[{Source:l}] {Message:l}", source, message);
                break;
            case AppLogLevel.Warning:
                _serilog.Warning("[{Source:l}] {Message:l}", source, message);
                break;
            case AppLogLevel.Error:
                if (ex is not null) _serilog.Error(ex, "[{Source:l}] {Message:l}", source, message);
                else _serilog.Error("[{Source:l}] {Message:l}", source, message);
                break;
        }
    }

    public IReadOnlyList<LogEntry> GetRecentLogs()
    {
        return _recentLogs.Reverse().ToList();
    }

    public void ClearMemoryLogs()
    {
        while (_recentLogs.TryDequeue(out _)) { }
        Interlocked.Increment(ref _sequence);
    }

    public void Dispose()
    {
        _serilog.Dispose();
    }
}
