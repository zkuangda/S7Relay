using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using S7Relay.Core;
using S7Relay.Core.Models;
using S7Relay.Core.Services;

namespace S7Relay.Forwarding;

/// <summary>
/// 模块 2：基于内置 Kestrel (Minimal API) 的 HTTP GET 被动拉取服务。
/// 提供 GET /api/tags 与 GET /api/tags/{name}。
/// </summary>
public sealed class HttpApiForwarder : IForwarder
{
    private readonly TagHub _tagHub;
    private readonly Func<HttpApiConfig> _configProvider;
    private readonly AppLogger _logger;
    private WebApplication? _app;

    public string Name => "HTTP API";

    public bool IsEnabled
    {
        get => _configProvider().IsEnabled;
        set => _configProvider().IsEnabled = value;
    }

    public ForwarderStatus Status { get; private set; } = ForwarderStatus.Stopped;
    public string StatusMessage { get; private set; } = "已停止";

    public HttpApiForwarder(TagHub tagHub, Func<HttpApiConfig> configProvider, AppLogger logger)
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
        StatusMessage = "正在启动...";

        try
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.Services.AddCors(options =>
            {
                options.AddDefaultPolicy(policy =>
                    policy.AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader());
            });
            builder.WebHost.UseUrls($"http://{cfg.ListenAddress}:{cfg.Port}");

            var app = builder.Build();
            app.UseCors();

            app.MapGet("/api/health", () => Results.Ok(new
            {
                status = "ok",
                service = "S7Relay",
                tagCount = _tagHub.Count,
                timestamp = DateTime.Now
            }));

            app.MapGet("/api/tags", () =>
            {
                var snapshot = _tagHub.GetSnapshot().Select(MapTagDto).ToList();
                return Results.Ok(snapshot);
            });

            app.MapGet("/api/tags/{name}", (string name) =>
            {
                if (_tagHub.TryGet(name, out var data) && data is not null)
                {
                    return Results.Ok(MapTagDto(data));
                }
                return Results.NotFound(new { error = $"未找到点位：{name}" });
            });

            await app.StartAsync(ct);
            _app = app;
            Status = ForwarderStatus.Running;
            StatusMessage = $"监听中 (http://localhost:{cfg.Port}/api/tags)";
            _logger.Info(Name, $"HTTP API 服务已启动，端口：{cfg.Port}");
        }
        catch (Exception ex)
        {
            Status = ForwarderStatus.Error;
            StatusMessage = ErrorTranslator.TranslatePortError(cfg.Port, ex);
            _logger.Error(Name, StatusMessage, ex);
            await CleanupAppAsync();
        }
    }

    public async Task StopAsync()
    {
        var hadApp = _app is not null;
        await CleanupAppAsync();
        if (hadApp)
        {
            _logger.Info(Name, "HTTP API 服务已停止");
        }

        Status = ForwarderStatus.Stopped;
        StatusMessage = "已停止";
    }

    private async Task CleanupAppAsync()
    {
        var app = _app;
        _app = null;

        if (app is not null)
        {
            try
            {
                await app.StopAsync();
                await app.DisposeAsync();
            }
            catch
            {
                // ignore shutdown error
            }
        }
    }

    private static object MapTagDto(TagRuntimeData data) => new
    {
        tagName = data.TagName,
        plcName = data.PlcName,
        s7Address = data.S7Address,
        dataType = data.DataType.ToString(),
        value = data.Value,
        quality = data.Quality.ToString(),
        qualityText = data.Quality.ToChineseText(),
        updateTime = data.UpdateTime.ToString("yyyy-MM-dd HH:mm:ss.fff")
    };
}
