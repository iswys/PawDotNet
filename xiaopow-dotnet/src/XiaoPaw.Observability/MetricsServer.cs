using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Prometheus;

namespace XiaoPaw.Observability;

/// <summary>
/// Prometheus 指标 HTTP 服务，暴露 <c>/metrics</c> 端点。
/// <para>
/// 使用 <c>prometheus-net</c> 的 <see cref="MetricServer"/> 在指定地址和端口监听，
/// 默认绑定 <c>127.0.0.1:9100</c>。
/// </para>
/// </summary>
public sealed class MetricsServer : BackgroundService
{
    private readonly string _host;
    private readonly int _port;
    private readonly ILogger<MetricsServer> _logger;
    private IMetricServer? _server;

    /// <summary>
    /// 初始化 <see cref="MetricsServer"/>。
    /// </summary>
    /// <param name="host">监听地址，默认 <c>127.0.0.1</c>。</param>
    /// <param name="port">监听端口，默认 <c>9100</c>。</param>
    /// <param name="logger">日志记录器。</param>
    public MetricsServer(
        string host = "127.0.0.1",
        int port = 9100,
        ILogger<MetricsServer>? logger = null)
    {
        _host = host;
        _port = port;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<MetricsServer>.Instance;
    }

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // MetricServer 绑定到指定 hostname:port，暴露 /metrics 端点
        _server = new MetricServer(hostname: _host, port: _port);

        try
        {
            _server.Start();
            _logger.LogInformation("MetricsServer: Prometheus /metrics 端点已启动，监听 http://{Host}:{Port}/metrics",
                _host, _port);

            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            // 正常停止
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "MetricsServer: 启动失败");
            throw;
        }
        finally
        {
            _server?.Stop();
            _logger.LogInformation("MetricsServer: 已停止");
        }
    }
}
