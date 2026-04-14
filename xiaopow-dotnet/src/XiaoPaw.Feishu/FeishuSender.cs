using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using XiaoPaw.Core;

namespace XiaoPaw.Feishu;

/// <summary>
/// 基于飞书 REST API 的消息发送实现。
/// </summary>
/// <remarks>
/// <list type="bullet">
///   <item><description>支持 p2p、group、thread 三种路由模式。</description></item>
///   <item><description>所有 API 调用最多重试 3 次，退避序列 1s/2s/4s。</description></item>
///   <item><description>每次请求携带 UUID 幂等键，防止网络重试重复发送。</description></item>
///   <item><description>凭证（token）绝不写入日志。</description></item>
/// </list>
/// </remarks>
public sealed class FeishuSender : ISenderProtocol
{
    private const string BaseUrl = "https://open.feishu.cn/open-apis/im/v1/messages";
    private static readonly int[] RetryDelaysSeconds = [1, 2, 4];

    private readonly IFeishuTokenProvider _tokenProvider;
    private readonly HttpClient _httpClient;
    private readonly ILogger<FeishuSender> _logger;

    /// <summary>
    /// 初始化 <see cref="FeishuSender"/> 实例。
    /// </summary>
    /// <param name="tokenProvider">飞书 token 提供者。</param>
    /// <param name="httpClient">用于调用飞书 API 的 HTTP 客户端。</param>
    /// <param name="logger">日志记录器。</param>
    public FeishuSender(
        IFeishuTokenProvider tokenProvider,
        HttpClient httpClient,
        ILogger<FeishuSender> logger)
    {
        _tokenProvider = tokenProvider;
        _httpClient = httpClient;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task SendAsync(string routingKey, string text, string rootId, CancellationToken ct = default)
    {
        var (prefix, id1, id2) = ParseRoutingKey(routingKey);
        var uuid = Guid.NewGuid().ToString("N");
        var textContent = JsonSerializer.Serialize(new { text });

        switch (prefix)
        {
            case "p2p":
                await ExecuteWithRetryAsync(
                    routingKey, "p2p",
                    () => PostMessageAsync($"{BaseUrl}?receive_id_type=open_id",
                        new CreateMessageBody(id1, "text", textContent, uuid), ct),
                    ct).ConfigureAwait(false);
                break;

            case "group":
                await ExecuteWithRetryAsync(
                    routingKey, "group",
                    () => PostMessageAsync($"{BaseUrl}?receive_id_type=chat_id",
                        new CreateMessageBody(id1, "text", textContent, uuid), ct),
                    ct).ConfigureAwait(false);
                break;

            case "thread":
                if (!string.IsNullOrEmpty(rootId))
                {
                    await ExecuteWithRetryAsync(
                        routingKey, "thread",
                        () => PostReplyAsync(rootId,
                            new ReplyMessageBody(textContent, "text", true, uuid), ct),
                        ct).ConfigureAwait(false);
                }
                else
                {
                    // 降级为 chat_id 发送
                    _logger.LogWarning(
                        "thread routing_key={RoutingKey} has empty rootId, falling back to chat_id send",
                        routingKey);
                    await ExecuteWithRetryAsync(
                        routingKey, "thread_fallback",
                        () => PostMessageAsync($"{BaseUrl}?receive_id_type=chat_id",
                            new CreateMessageBody(id1, "text", textContent, uuid), ct),
                        ct).ConfigureAwait(false);
                }
                break;

            default:
                _logger.LogWarning("SendAsync: unknown routing_key prefix={Prefix}, routing_key={RoutingKey}", prefix, routingKey);
                break;
        }
    }

    /// <inheritdoc />
    public async Task SendTextAsync(string routingKey, string text, string rootId, CancellationToken ct = default)
    {
        await SendAsync(routingKey, text, rootId, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<string?> SendThinkingAsync(string routingKey, string rootId, CancellationToken ct = default)
    {
        var (prefix, id1, _) = ParseRoutingKey(routingKey);
        var uuid = Guid.NewGuid().ToString("N");
        var cardContent = BuildLoadingCard();

        try
        {
            FeishuApiResponse? response = prefix switch
            {
                "p2p" => await ExecuteWithRetryAsync<FeishuApiResponse>(
                    routingKey, "p2p",
                    () => PostMessageAsync($"{BaseUrl}?receive_id_type=open_id",
                        new CreateMessageBody(id1, "interactive", cardContent, uuid), ct),
                    ct).ConfigureAwait(false),

                "group" => await ExecuteWithRetryAsync<FeishuApiResponse>(
                    routingKey, "group",
                    () => PostMessageAsync($"{BaseUrl}?receive_id_type=chat_id",
                        new CreateMessageBody(id1, "interactive", cardContent, uuid), ct),
                    ct).ConfigureAwait(false),

                "thread" when !string.IsNullOrEmpty(rootId) =>
                    await ExecuteWithRetryAsync<FeishuApiResponse>(
                        routingKey, "thread",
                        () => PostReplyAsync(rootId,
                            new ReplyMessageBody(cardContent, "interactive", true, uuid), ct),
                        ct).ConfigureAwait(false),

                "thread" => await ExecuteWithRetryAsync<FeishuApiResponse>(
                    routingKey, "thread_fallback",
                    () => PostMessageAsync($"{BaseUrl}?receive_id_type=chat_id",
                        new CreateMessageBody(id1, "interactive", cardContent, uuid), ct),
                    ct).ConfigureAwait(false),

                _ => null
            };

            var msgId = response?.Data?.MessageId;
            if (string.IsNullOrEmpty(msgId))
            {
                _logger.LogWarning("SendThinkingAsync: no message_id returned for routing_key={RoutingKey}", routingKey);
            }
            return msgId;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "SendThinkingAsync failed for routing_key={RoutingKey}, continuing without thinking card", routingKey);
            return null;
        }
    }

    /// <inheritdoc />
    public async Task UpdateCardAsync(string cardMsgId, string content, CancellationToken ct = default)
    {
        var cardContent = BuildCard(content);
        await ExecuteWithRetryAsync(
            cardMsgId, "update_card",
            () => PatchMessageAsync(cardMsgId, cardContent, ct),
            ct).ConfigureAwait(false);
    }

    // ── 内部辅助方法 ──────────────────────────────────────────────────────────

    /// <summary>
    /// 解析 routing_key，返回 (prefix, id1, id2?) 元组。
    /// </summary>
    /// <param name="routingKey">路由键，格式为 "p2p:id"、"group:id" 或 "thread:id1:id2"。</param>
    /// <returns>解析结果元组。</returns>
    internal static (string Prefix, string Id1, string? Id2) ParseRoutingKey(string routingKey)
    {
        var colonIdx = routingKey.IndexOf(':');
        if (colonIdx < 0)
            return (routingKey, string.Empty, null);

        var prefix = routingKey[..colonIdx];
        var rest = routingKey[(colonIdx + 1)..];

        if (prefix == "thread")
        {
            var secondColon = rest.IndexOf(':');
            if (secondColon >= 0)
                return (prefix, rest[..secondColon], rest[(secondColon + 1)..]);
            return (prefix, rest, null);
        }

        return (prefix, rest, null);
    }

    /// <summary>
    /// 构建飞书交互式卡片 JSON（lark_md 格式）。
    /// </summary>
    private static string BuildCard(string text)
    {
        var card = new
        {
            config = new { wide_screen_mode = true },
            elements = new[]
            {
                new
                {
                    tag = "div",
                    text = new { content = text, tag = "lark_md" }
                }
            }
        };
        return JsonSerializer.Serialize(card);
    }

    /// <summary>
    /// 构建 Loading 占位卡片 JSON。
    /// </summary>
    private static string BuildLoadingCard()
    {
        return BuildCard("⏳ 思考中，请稍候...");
    }

    /// <summary>
    /// 发送创建消息请求，返回 API 响应。
    /// </summary>
    private async Task<FeishuApiResponse> PostMessageAsync(string url, CreateMessageBody body, CancellationToken ct)
    {
        var token = await _tokenProvider.GetTokenAsync(ct).ConfigureAwait(false);
        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Content = JsonContent.Create(body);

        using var response = await _httpClient.SendAsync(request, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var result = await response.Content
            .ReadFromJsonAsync<FeishuApiResponse>(cancellationToken: ct)
            .ConfigureAwait(false);
        return result ?? throw new InvalidOperationException("Empty response from Feishu API");
    }

    /// <summary>
    /// 发送回复消息请求（thread 模式），返回 API 响应。
    /// </summary>
    private async Task<FeishuApiResponse> PostReplyAsync(string rootId, ReplyMessageBody body, CancellationToken ct)
    {
        var token = await _tokenProvider.GetTokenAsync(ct).ConfigureAwait(false);
        var url = $"{BaseUrl}/{Uri.EscapeDataString(rootId)}/reply";
        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Content = JsonContent.Create(body);

        using var response = await _httpClient.SendAsync(request, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var result = await response.Content
            .ReadFromJsonAsync<FeishuApiResponse>(cancellationToken: ct)
            .ConfigureAwait(false);
        return result ?? throw new InvalidOperationException("Empty response from Feishu API");
    }

    /// <summary>
    /// 发送 PATCH 更新卡片请求。
    /// </summary>
    private async Task PatchMessageAsync(string cardMsgId, string content, CancellationToken ct)
    {
        var token = await _tokenProvider.GetTokenAsync(ct).ConfigureAwait(false);
        var url = $"{BaseUrl}/{Uri.EscapeDataString(cardMsgId)}";
        using var request = new HttpRequestMessage(HttpMethod.Patch, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Content = JsonContent.Create(new PatchMessageBody(content));

        using var response = await _httpClient.SendAsync(request, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }

    /// <summary>
    /// 带重试逻辑执行异步操作（无返回值版本）。
    /// 触发条件：HTTP 5xx 或 <see cref="HttpRequestException"/>。
    /// 退避序列：1s / 2s / 4s，最多 3 次。
    /// </summary>
    private async Task ExecuteWithRetryAsync(
        string routingKey,
        string sessionType,
        Func<Task> operation,
        CancellationToken ct)
    {
        await ExecuteWithRetryAsync<object?>(
            routingKey, sessionType,
            async () => { await operation().ConfigureAwait(false); return null; },
            ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 带重试逻辑执行异步操作（有返回值版本）。
    /// 触发条件：HTTP 5xx 或 <see cref="HttpRequestException"/>。
    /// 退避序列：1s / 2s / 4s，最多 3 次。
    /// </summary>
    private async Task<T> ExecuteWithRetryAsync<T>(
        string routingKey,
        string sessionType,
        Func<Task<T>> operation,
        CancellationToken ct)
    {
        Exception? lastException = null;
        int errorCode = 0;

        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                return await operation().ConfigureAwait(false);
            }
            catch (HttpRequestException ex) when (IsRetryable(ex, out errorCode))
            {
                lastException = ex;
                _logger.LogWarning(
                    "Feishu API call failed (attempt {Attempt}/3), routing_key={RoutingKey}, error_code={ErrorCode}. Retrying...",
                    attempt + 1, routingKey, errorCode);
            }
            catch (HttpRequestException ex)
            {
                lastException = ex;
                errorCode = (int?)ex.StatusCode ?? 0;
                _logger.LogWarning(
                    "Feishu API call failed (attempt {Attempt}/3), routing_key={RoutingKey}, error_code={ErrorCode}. Retrying...",
                    attempt + 1, routingKey, errorCode);
            }

            if (attempt < RetryDelaysSeconds.Length)
            {
                await Task.Delay(TimeSpan.FromSeconds(RetryDelaysSeconds[attempt]), ct).ConfigureAwait(false);
            }
        }

        _logger.LogError(
            lastException,
            "Feishu API call failed after 3 attempts. routing_key={RoutingKey}, session_type={SessionType}, error_code={ErrorCode}",
            routingKey, sessionType, errorCode);

        throw lastException!;
    }

    /// <summary>
    /// 判断 HTTP 异常是否应触发重试（5xx 状态码）。
    /// </summary>
    private static bool IsRetryable(HttpRequestException ex, out int errorCode)
    {
        errorCode = (int?)ex.StatusCode ?? 0;
        return ex.StatusCode.HasValue && (int)ex.StatusCode.Value >= 500;
    }

    // ── 内部 JSON 模型 ────────────────────────────────────────────────────────

    private sealed record CreateMessageBody(
        [property: JsonPropertyName("receive_id")] string ReceiveId,
        [property: JsonPropertyName("msg_type")] string MsgType,
        [property: JsonPropertyName("content")] string Content,
        [property: JsonPropertyName("uuid")] string Uuid);

    private sealed record ReplyMessageBody(
        [property: JsonPropertyName("content")] string Content,
        [property: JsonPropertyName("msg_type")] string MsgType,
        [property: JsonPropertyName("reply_in_thread")] bool ReplyInThread,
        [property: JsonPropertyName("uuid")] string Uuid);

    private sealed record PatchMessageBody(
        [property: JsonPropertyName("content")] string Content);

    private sealed record FeishuApiResponse(
        [property: JsonPropertyName("code")] int Code,
        [property: JsonPropertyName("msg")] string? Msg,
        [property: JsonPropertyName("data")] FeishuMessageData? Data);

    private sealed record FeishuMessageData(
        [property: JsonPropertyName("message_id")] string? MessageId);
}
