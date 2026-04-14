using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using XiaoPaw.Core;
using XiaoPaw.Core.Models;
using XiaoPaw.Session;

namespace XiaoPaw.Api;

/// <summary>
/// 测试 API 服务器，仅在 <c>debug.enable_test_api=true</c> 时启动。
/// <para>
/// 使用 ASP.NET Core 10 Minimal API，绑定 <c>127.0.0.1:9090</c>，
/// 提供以下端点：
/// <list type="bullet">
///   <item><description><c>POST /api/test/message</c> — 模拟飞书消息，同步返回 Bot 回复。</description></item>
///   <item><description><c>DELETE /api/test/sessions</c> — 清空所有 Session 数据。</description></item>
/// </list>
/// </para>
/// <para>
/// 凭证绝不出现在日志或响应体中。
/// </para>
/// </summary>
public sealed class TestApiServer : BackgroundService
{
    private static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(30);

    private readonly string _host;
    private readonly int _port;
    private readonly bool _enabled;
    private readonly Func<InboundMessage, Task> _dispatch;
    private readonly CaptureSender _captureSender;
    private readonly ISessionManager _sessionManager;
    private readonly ILogger<TestApiServer> _logger;

    // ── 构造函数 ──────────────────────────────────────────────────────────────

    /// <summary>
    /// 初始化 <see cref="TestApiServer"/>。
    /// </summary>
    /// <param name="host">监听地址，通常为 <c>"127.0.0.1"</c>。</param>
    /// <param name="port">监听端口，通常为 <c>9090</c>。</param>
    /// <param name="enabled">是否启用测试 API；为 <c>false</c> 时服务立即退出。</param>
    /// <param name="dispatch">消息分发委托，通常为 <c>Runner.DispatchAsync</c>。</param>
    /// <param name="captureSender">捕获发送器，用于等待 Bot 回复。</param>
    /// <param name="sessionManager">会话管理器，用于 DELETE /api/test/sessions。</param>
    /// <param name="logger">日志记录器。</param>
    public TestApiServer(
        string host,
        int port,
        bool enabled,
        Func<InboundMessage, Task> dispatch,
        CaptureSender captureSender,
        ISessionManager sessionManager,
        ILogger<TestApiServer> logger)
    {
        _host = host;
        _port = port;
        _enabled = enabled;
        _dispatch = dispatch;
        _captureSender = captureSender;
        _sessionManager = sessionManager;
        _logger = logger;
    }

    // ── BackgroundService ─────────────────────────────────────────────────────

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_enabled)
        {
            _logger.LogInformation("TestApiServer: debug.enable_test_api=false，跳过启动");
            return;
        }

        var builder = WebApplication.CreateBuilder();

        // 禁用默认控制台日志（由 Generic Host 统一管理）
        builder.Logging.ClearProviders();

        // 绑定地址
        builder.WebHost.UseUrls($"http://{_host}:{_port}");

        var app = builder.Build();

        // ── POST /api/test/message ────────────────────────────────────────────
        app.MapPost("/api/test/message", async (TestRequest request, CancellationToken ct) =>
        {
            // FluentValidation 校验
            var validator = new TestRequestValidator();
            var validationResult = await validator.ValidateAsync(request, ct).ConfigureAwait(false);
            if (!validationResult.IsValid)
            {
                var errors = validationResult.Errors
                    .Select(e => e.ErrorMessage)
                    .ToArray();
                _logger.LogWarning(
                    "TestApiServer: 请求校验失败，routing_key={RoutingKey}, errors={Errors}",
                    request.RoutingKey, string.Join("; ", errors));
                return Results.BadRequest(new { errors });
            }

            // 构造合成 InboundMessage
            var inbound = new InboundMessage(
                RoutingKey: request.RoutingKey,
                Content: request.Content,
                MsgId: Guid.NewGuid().ToString("N"),
                RootId: string.Empty,
                SenderId: request.SenderId,
                Ts: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

            _logger.LogInformation(
                "TestApiServer: 分发合成消息，routing_key={RoutingKey}, sender_id={SenderId}",
                request.RoutingKey, request.SenderId);

            // 分发消息（不阻塞等待 Agent 完成）
            await _dispatch(inbound).ConfigureAwait(false);

            // 等待 CaptureSender 捕获回复（超时 30s）
            var reply = await _captureSender
                .WaitForReplyAsync(request.RoutingKey, ReplyTimeout, ct)
                .ConfigureAwait(false);

            if (reply is null)
            {
                _logger.LogWarning(
                    "TestApiServer: routing_key={RoutingKey} 等待回复超时（30s）",
                    request.RoutingKey);
                return Results.Ok(new TestResponse(string.Empty));
            }

            _logger.LogInformation(
                "TestApiServer: routing_key={RoutingKey} 收到回复，长度={Length}",
                request.RoutingKey, reply.Length);

            return Results.Ok(new TestResponse(reply));
        });

        // ── DELETE /api/test/sessions ─────────────────────────────────────────
        app.MapDelete("/api/test/sessions", async (CancellationToken ct) =>
        {
            _logger.LogInformation("TestApiServer: 清空所有 Session 数据");
            await _sessionManager.ClearAllAsync(ct).ConfigureAwait(false);
            return Results.Ok();
        });

        _logger.LogInformation(
            "TestApiServer: 启动，监听 http://{Host}:{Port}",
            _host, _port);

        try
        {
            await app.RunAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 正常停止
        }
        finally
        {
            _logger.LogInformation("TestApiServer: 已停止");
        }
    }
}
