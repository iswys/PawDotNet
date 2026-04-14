using System;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace XiaoPaw.Feishu;

/// <summary>
/// 飞书 tenant_access_token 提供者接口。
/// </summary>
public interface IFeishuTokenProvider
{
    /// <summary>
    /// 获取有效的 tenant_access_token。
    /// 内部自动处理缓存与刷新，调用方无需关心 TTL。
    /// </summary>
    /// <param name="ct">取消令牌。</param>
    /// <returns>有效的 tenant_access_token 字符串。</returns>
    Task<string> GetTokenAsync(CancellationToken ct = default);
}

/// <summary>
/// 飞书 tenant_access_token 提供者实现。
/// </summary>
/// <remarks>
/// <list type="bullet">
///   <item><description>TTL 2 小时，提前 5 分钟触发刷新。</description></item>
///   <item><description>使用 <see cref="SemaphoreSlim"/> 防止并发刷新。</description></item>
///   <item><description>凭证（appSecret）绝不写入日志。</description></item>
/// </list>
/// </remarks>
public sealed class FeishuTokenProvider : IFeishuTokenProvider, IDisposable
{
    private const string TokenEndpoint = "https://open.feishu.cn/open-apis/v1/auth/tenant_access_token/internal";

    private readonly string _appId;
    private readonly string _appSecret;
    private readonly HttpClient _httpClient;
    private readonly ILogger<FeishuTokenProvider> _logger;

    private readonly SemaphoreSlim _lock = new(1, 1);

    private string? _token;
    private DateTimeOffset _expiresAt = DateTimeOffset.MinValue;

    /// <summary>
    /// 初始化 <see cref="FeishuTokenProvider"/> 实例。
    /// </summary>
    /// <param name="appId">飞书应用 App ID。</param>
    /// <param name="appSecret">飞书应用 App Secret（不会写入日志）。</param>
    /// <param name="httpClient">用于调用飞书 API 的 HTTP 客户端。</param>
    /// <param name="logger">日志记录器。</param>
    public FeishuTokenProvider(
        string appId,
        string appSecret,
        HttpClient httpClient,
        ILogger<FeishuTokenProvider> logger)
    {
        _appId = appId;
        _appSecret = appSecret;
        _httpClient = httpClient;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<string> GetTokenAsync(CancellationToken ct = default)
    {
        // 快速路径：token 仍有效（提前 5 分钟判断）
        if (_token is not null && _expiresAt - TimeSpan.FromMinutes(5) > DateTimeOffset.UtcNow)
        {
            return _token;
        }

        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // 双重检查：进入锁后再次验证，避免重复刷新
            if (_token is not null && _expiresAt - TimeSpan.FromMinutes(5) > DateTimeOffset.UtcNow)
            {
                return _token;
            }

            _logger.LogInformation("Refreshing Feishu tenant_access_token for app_id={AppId}", _appId);

            var requestBody = new TokenRequest(_appId, _appSecret);
            using var response = await _httpClient
                .PostAsJsonAsync(TokenEndpoint, requestBody, ct)
                .ConfigureAwait(false);

            response.EnsureSuccessStatusCode();

            var result = await response.Content
                .ReadFromJsonAsync<TokenResponse>(cancellationToken: ct)
                .ConfigureAwait(false);

            if (result is null || result.Code != 0 || string.IsNullOrEmpty(result.TenantAccessToken))
            {
                // 不记录 appSecret，只记录错误码
                _logger.LogError(
                    "Failed to obtain Feishu token. code={Code}, msg={Msg}",
                    result?.Code,
                    result?.Msg);
                throw new InvalidOperationException(
                    $"Feishu token request failed with code={result?.Code}: {result?.Msg}");
            }

            _token = result.TenantAccessToken;
            // 飞书返回的 expire 单位为秒，TTL 通常为 7200s（2h）
            _expiresAt = DateTimeOffset.UtcNow.AddSeconds(result.Expire);

            _logger.LogInformation(
                "Feishu tenant_access_token refreshed successfully. ExpiresAt={ExpiresAt}",
                _expiresAt);

            return _token;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _lock.Dispose();
    }

    // ── 内部 JSON 模型 ────────────────────────────────────────────────────────

    /// <summary>请求体：不含 appSecret 的日志安全版本。</summary>
    private sealed record TokenRequest(
        [property: JsonPropertyName("app_id")] string AppId,
        [property: JsonPropertyName("app_secret")] string AppSecret);

    /// <summary>飞书 token 接口响应体。</summary>
    private sealed record TokenResponse(
        [property: JsonPropertyName("code")] int Code,
        [property: JsonPropertyName("msg")] string? Msg,
        [property: JsonPropertyName("tenant_access_token")] string? TenantAccessToken,
        [property: JsonPropertyName("expire")] int Expire);
}
