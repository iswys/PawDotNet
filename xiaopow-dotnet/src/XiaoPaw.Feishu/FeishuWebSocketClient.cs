using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using XiaoPaw.Core.Models;

namespace XiaoPaw.Feishu;

// ── 帧模型 ────────────────────────────────────────────────────────────────────

/// <summary>
/// 飞书 WebSocket 帧。
/// </summary>
/// <param name="Type">帧类型：1=Ping，2=Event，3=ConnAck。</param>
/// <param name="Data">帧数据（JSON 字符串），可为 null。</param>
/// <param name="Headers">帧头部（JSON 字符串），可为 null。</param>
public record FeishuFrame(
    [property: JsonPropertyName("type")] int Type,
    [property: JsonPropertyName("data")] string? Data,
    [property: JsonPropertyName("headers")] string? Headers);

// ── WebSocket 客户端 ──────────────────────────────────────────────────────────

/// <summary>
/// 飞书 WebSocket 长连接客户端，作为 <see cref="BackgroundService"/> 运行。
/// </summary>
/// <remarks>
/// 三步握手流程：
/// <list type="number">
///   <item><description>调用 <see cref="IFeishuTokenProvider.GetTokenAsync"/> 获取 token。</description></item>
///   <item><description>POST /open-apis/v1/connections/endpoint 获取 WebSocket URL。</description></item>
///   <item><description><see cref="ClientWebSocket.ConnectAsync"/> 建立连接。</description></item>
/// </list>
/// 帧路由：type=1 → Pong，type=2 → OnEvent，type=3 → OnConnAck。
/// 重连延迟序列：[1s, 5s, 30s]，超出后固定 30s。
/// </remarks>
public sealed class FeishuWebSocketClient : BackgroundService
{
    private const string EndpointApi = "https://open.feishu.cn/open-apis/v1/connections/endpoint";

    private static readonly TimeSpan[] ReconnectDelays =
    [
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(30),
    ];

    private readonly IFeishuTokenProvider _tokenProvider;
    private readonly HttpClient _httpClient;
    private readonly ILogger<FeishuWebSocketClient> _logger;
    private readonly IReadOnlyList<string>? _allowedChats;

    /// <summary>
    /// 收到 <see cref="InboundMessage"/> 时触发的回调委托。
    /// </summary>
    public Func<InboundMessage, Task>? OnMessageAsync { get; set; }

    /// <summary>
    /// Bot 被添加到群聊时触发的回调委托。参数为 (chatId, groupName)。
    /// </summary>
    public Func<string, string, Task>? OnBotAddedAsync { get; set; }

    /// <summary>
    /// 初始化 <see cref="FeishuWebSocketClient"/> 实例。
    /// </summary>
    /// <param name="tokenProvider">飞书 token 提供者。</param>
    /// <param name="httpClient">用于调用飞书 REST API 的 HTTP 客户端。</param>
    /// <param name="logger">日志记录器。</param>
    /// <param name="allowedChats">
    /// 群聊白名单（chat_id 列表）。为 null 或空时允许所有群聊；p2p 消息始终放行。
    /// </param>
    public FeishuWebSocketClient(
        IFeishuTokenProvider tokenProvider,
        HttpClient httpClient,
        ILogger<FeishuWebSocketClient> logger,
        IReadOnlyList<string>? allowedChats = null)
    {
        _tokenProvider = tokenProvider;
        _httpClient = httpClient;
        _logger = logger;
        _allowedChats = allowedChats;
    }

    // ── BackgroundService ─────────────────────────────────────────────────────

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        int attemptIndex = 0;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunConnectionAsync(stoppingToken).ConfigureAwait(false);
                // 正常断开（不应发生），重置退避
                attemptIndex = 0;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                _logger.LogInformation("FeishuWebSocketClient stopping gracefully.");
                return;
            }
            catch (Exception ex)
            {
                var delay = GetReconnectDelay(attemptIndex);
                _logger.LogWarning(
                    ex,
                    "WebSocket connection lost. Reconnecting in {Delay}s (attempt #{Attempt}).",
                    delay.TotalSeconds,
                    attemptIndex + 1);

                try
                {
                    await Task.Delay(delay, stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                attemptIndex++;
            }
        }
    }

    // ── 三步握手 + 接收循环 ───────────────────────────────────────────────────

    /// <summary>
    /// 执行三步握手并进入帧接收循环，直到连接断开或取消。
    /// </summary>
    private async Task RunConnectionAsync(CancellationToken ct)
    {
        // 步骤 1：获取 token
        var token = await _tokenProvider.GetTokenAsync(ct).ConfigureAwait(false);

        // 步骤 2：获取 WebSocket endpoint URL
        var wsUrl = await GetEndpointUrlAsync(token, ct).ConfigureAwait(false);

        // 步骤 3：建立 WebSocket 连接
        using var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Authorization", $"Bearer {token}");
        await ws.ConnectAsync(new Uri(wsUrl), ct).ConfigureAwait(false);

        _logger.LogInformation("WebSocket connected to {Url}", wsUrl);

        await ReceiveLoopAsync(ws, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 调用飞书 endpoint API 获取 WebSocket URL。
    /// </summary>
    private async Task<string> GetEndpointUrlAsync(string token, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, EndpointApi);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        // 空 body，飞书 endpoint API 不需要请求体
        request.Content = new StringContent("{}", Encoding.UTF8, "application/json");

        using var response = await _httpClient.SendAsync(request, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var result = await response.Content
            .ReadFromJsonAsync<EndpointResponse>(cancellationToken: ct)
            .ConfigureAwait(false);

        if (result is null || result.Code != 0 || string.IsNullOrEmpty(result.Data?.Url))
        {
            throw new InvalidOperationException(
                $"Failed to get WebSocket endpoint. code={result?.Code}, msg={result?.Msg}");
        }

        return result.Data.Url;
    }

    // ── 帧接收循环 ────────────────────────────────────────────────────────────

    /// <summary>
    /// 持续接收 WebSocket 帧并路由到对应处理器。
    /// </summary>
    private async Task ReceiveLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];

        while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            var messageBytes = await ReceiveFullMessageAsync(ws, buffer, ct).ConfigureAwait(false);
            if (messageBytes is null)
            {
                break; // 连接已关闭
            }

            FeishuFrame? frame;
            try
            {
                frame = JsonSerializer.Deserialize<FeishuFrame>(messageBytes);
            }
            catch (JsonException ex)
            {
                _logger.LogWarning(ex, "Failed to deserialize WebSocket frame.");
                continue;
            }

            if (frame is null)
            {
                _logger.LogWarning("Received null frame from WebSocket.");
                continue;
            }

            await RouteFrameAsync(ws, frame, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 接收完整的 WebSocket 消息（可能跨多个帧）。
    /// </summary>
    /// <returns>完整消息字节，连接关闭时返回 null。</returns>
    private static async Task<byte[]?> ReceiveFullMessageAsync(
        ClientWebSocket ws,
        byte[] buffer,
        CancellationToken ct)
    {
        var messageBuffer = new System.IO.MemoryStream();

        while (true)
        {
            WebSocketReceiveResult result;
            try
            {
                result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct).ConfigureAwait(false);
            }
            catch (WebSocketException)
            {
                return null;
            }

            if (result.MessageType == WebSocketMessageType.Close)
            {
                return null;
            }

            messageBuffer.Write(buffer, 0, result.Count);

            if (result.EndOfMessage)
            {
                return messageBuffer.ToArray();
            }
        }
    }

    // ── 帧路由 ────────────────────────────────────────────────────────────────

    /// <summary>
    /// 将帧路由到对应处理器：type=1→Pong，type=2→OnEvent，type=3→OnConnAck。
    /// </summary>
    internal async Task RouteFrameAsync(ClientWebSocket ws, FeishuFrame frame, CancellationToken ct)
    {
        switch (frame.Type)
        {
            case 1: // Ping
                await SendPongAsync(ws, frame, ct).ConfigureAwait(false);
                break;

            case 2: // Event
                await HandleEventAsync(frame, ct).ConfigureAwait(false);
                break;

            case 3: // ConnAck
                _logger.LogInformation("WebSocket ConnAck received. Connection is ready.");
                break;

            default:
                _logger.LogWarning("Unknown frame type={Type}, ignoring.", frame.Type);
                break;
        }
    }

    /// <summary>
    /// 回复 Pong 帧（与 Ping 帧结构相同）。
    /// </summary>
    private async Task SendPongAsync(ClientWebSocket ws, FeishuFrame pingFrame, CancellationToken ct)
    {
        var pong = new FeishuFrame(pingFrame.Type, pingFrame.Data, pingFrame.Headers);
        var json = JsonSerializer.SerializeToUtf8Bytes(pong);
        await ws.SendAsync(
            new ArraySegment<byte>(json),
            WebSocketMessageType.Text,
            endOfMessage: true,
            ct).ConfigureAwait(false);

        _logger.LogDebug("Pong sent.");
    }

    // ── 事件处理（Task 4.2）──────────────────────────────────────────────────

    /// <summary>
    /// 处理 type=2 的事件帧，解析事件类型并分发。
    /// </summary>
    internal async Task HandleEventAsync(FeishuFrame frame, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(frame.Data))
        {
            _logger.LogWarning("Event frame has empty Data, skipping.");
            return;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(frame.Data);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Failed to parse event frame Data as JSON.");
            return;
        }

        using (doc)
        {
            var root = doc.RootElement;

            // 事件类型可能在 header.event_type 或 event.type
            var eventType = GetString(root, "header", "event_type")
                         ?? GetString(root, "event", "type")
                         ?? string.Empty;

            try
            {
                switch (eventType)
                {
                    case "im.message.receive_v1":
                        await HandleMessageReceiveAsync(root, ct).ConfigureAwait(false);
                        break;

                    case "im.chat.member.bot.added_v1":
                        await HandleBotAddedAsync(root, ct).ConfigureAwait(false);
                        break;

                    default:
                        _logger.LogDebug("Unhandled event type={EventType}, skipping.", eventType);
                        break;
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to handle event type={EventType}.", eventType);
            }
        }
    }

    /// <summary>
    /// 处理 im.message.receive_v1 事件，构造 <see cref="InboundMessage"/> 并触发回调。
    /// </summary>
    private async Task HandleMessageReceiveAsync(JsonElement root, CancellationToken ct)
    {
        var eventObj = GetElement(root, "event") ?? default;
        var message = GetElement(eventObj, "message") ?? default;
        var sender = GetElement(eventObj, "sender") ?? default;
        var senderIds = GetElement(sender, "sender_id") ?? default;

        var senderOpenId = GetString(senderIds, "open_id") ?? string.Empty;
        var chatType = GetString(message, "chat_type") ?? string.Empty;
        var chatId = GetString(message, "chat_id") ?? string.Empty;
        var threadId = GetString(message, "thread_id"); // null if absent
        var msgType = GetString(message, "message_type") ?? string.Empty;
        var contentJson = GetString(message, "content") ?? string.Empty;
        var msgId = GetString(message, "message_id") ?? string.Empty;
        var rootId = GetString(message, "root_id") ?? msgId;
        var tsStr = GetString(message, "create_time") ?? "0";
        long.TryParse(tsStr, out var ts);

        // allowed_chats 白名单过滤（p2p 始终放行）
        if (!IsChatAllowed(chatId, chatType))
        {
            _logger.LogDebug(
                "Message from chat_id={ChatId} (type={ChatType}) blocked by allowed_chats filter.",
                chatId, chatType);
            return;
        }

        var routingKey = RoutingKeyResolver.Resolve(chatType, senderOpenId, chatId, threadId);
        var content = ExtractContent(msgType, contentJson);
        var attachment = ExtractAttachment(msgType, contentJson);

        var inbound = new InboundMessage(
            RoutingKey: routingKey,
            Content: content,
            MsgId: msgId,
            RootId: rootId,
            SenderId: senderOpenId,
            Ts: ts,
            Attachment: attachment);

        if (OnMessageAsync is not null)
        {
            await OnMessageAsync(inbound).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 处理 im.chat.member.bot.added_v1 事件，触发 <see cref="OnBotAddedAsync"/> 回调。
    /// </summary>
    private async Task HandleBotAddedAsync(JsonElement root, CancellationToken ct)
    {
        var eventObj = GetElement(root, "event") ?? default;
        var chatId = GetString(eventObj, "chat_id") ?? string.Empty;
        var groupName = GetString(eventObj, "name") ?? string.Empty;

        if (!IsChatAllowed(chatId, "group"))
        {
            _logger.LogDebug(
                "Bot added event for chat_id={ChatId} blocked by allowed_chats filter.",
                chatId);
            return;
        }

        _logger.LogInformation("Bot added to group chat_id={ChatId}, name={GroupName}.", chatId, groupName);

        if (OnBotAddedAsync is not null)
        {
            await OnBotAddedAsync(chatId, groupName).ConfigureAwait(false);
        }
    }

    // ── 消息内容解析 ──────────────────────────────────────────────────────────

    /// <summary>
    /// 根据消息类型从 content JSON 中提取纯文本内容。
    /// </summary>
    /// <param name="msgType">消息类型（text/post/image/file 等）。</param>
    /// <param name="contentJson">content 字段的 JSON 字符串。</param>
    /// <returns>提取的纯文本，其他类型返回空字符串。</returns>
    internal static string ExtractContent(string msgType, string contentJson)
    {
        if (string.IsNullOrEmpty(contentJson))
        {
            return string.Empty;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(contentJson);
        }
        catch (JsonException)
        {
            return string.Empty;
        }

        using (doc)
        {
            var root = doc.RootElement;

            switch (msgType)
            {
                case "text":
                    return root.TryGetProperty("text", out var textProp)
                        ? textProp.GetString() ?? string.Empty
                        : string.Empty;

                case "post":
                    return ExtractPostText(root);

                default:
                    return string.Empty;
            }
        }
    }

    /// <summary>
    /// 从 post 消息的 content JSON 中提取纯文本。
    /// 优先取 zh_cn，不存在时取根对象；提取所有 tag=="text" 的 text 字段；title 非空时拼接在最前面。
    /// </summary>
    internal static string ExtractPostText(JsonElement root)
    {
        try
        {
            // 优先 zh_cn，fallback 到根对象
            var node = root.TryGetProperty("zh_cn", out var zhCn) ? zhCn : root;

            var title = node.TryGetProperty("title", out var titleProp)
                ? titleProp.GetString() ?? string.Empty
                : string.Empty;

            if (!node.TryGetProperty("content", out var contentArray)
                || contentArray.ValueKind != JsonValueKind.Array)
            {
                return string.Empty;
            }

            var paragraphs = new List<string>();
            foreach (var paragraph in contentArray.EnumerateArray())
            {
                if (paragraph.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                var words = new List<string>();
                foreach (var elem in paragraph.EnumerateArray())
                {
                    if (elem.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    if (elem.TryGetProperty("tag", out var tagProp)
                        && tagProp.GetString() == "text"
                        && elem.TryGetProperty("text", out var textProp))
                    {
                        words.Add(textProp.GetString() ?? string.Empty);
                    }
                }

                paragraphs.Add(string.Join(" ", words));
            }

            var body = string.Join(" ", paragraphs);

            if (!string.IsNullOrEmpty(title))
            {
                return $"{title}\n{body}".Trim();
            }

            return body.Trim();
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// 从 content JSON 中提取附件元信息（仅 image/file 类型）。
    /// </summary>
    /// <param name="msgType">消息类型。</param>
    /// <param name="contentJson">content 字段的 JSON 字符串。</param>
    /// <returns>附件元信息，非附件类型返回 null。</returns>
    internal static Attachment? ExtractAttachment(string msgType, string contentJson)
    {
        if (msgType is not ("image" or "file"))
        {
            return null;
        }

        if (string.IsNullOrEmpty(contentJson))
        {
            return null;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(contentJson);
        }
        catch (JsonException)
        {
            return null;
        }

        using (doc)
        {
            var root = doc.RootElement;

            if (msgType == "image")
            {
                var imageKey = root.TryGetProperty("image_key", out var kp)
                    ? kp.GetString() ?? string.Empty
                    : string.Empty;

                if (string.IsNullOrEmpty(imageKey))
                {
                    return null;
                }

                return new Attachment(
                    MsgType: "image",
                    FileKey: imageKey,
                    FileName: $"{imageKey}.jpg");
            }

            if (msgType == "file")
            {
                var fileKey = root.TryGetProperty("file_key", out var fkp)
                    ? fkp.GetString() ?? string.Empty
                    : string.Empty;

                if (string.IsNullOrEmpty(fileKey))
                {
                    return null;
                }

                var fileName = root.TryGetProperty("file_name", out var fnp)
                    ? fnp.GetString() ?? fileKey
                    : fileKey;

                return new Attachment(
                    MsgType: "file",
                    FileKey: fileKey,
                    FileName: fileName);
            }
        }

        return null;
    }

    // ── 白名单过滤 ────────────────────────────────────────────────────────────

    /// <summary>
    /// 检查 chat_id 是否在白名单中。p2p 消息始终放行。
    /// </summary>
    private bool IsChatAllowed(string chatId, string chatType)
    {
        if (chatType == "p2p")
        {
            return true;
        }

        if (_allowedChats is null || _allowedChats.Count == 0)
        {
            return true;
        }

        foreach (var allowed in _allowedChats)
        {
            if (allowed == chatId)
            {
                return true;
            }
        }

        return false;
    }

    // ── 重连退避 ──────────────────────────────────────────────────────────────

    /// <summary>
    /// 根据重试次数返回重连延迟，超出序列后固定 30s。
    /// </summary>
    internal static TimeSpan GetReconnectDelay(int attemptIndex)
    {
        if (attemptIndex < ReconnectDelays.Length)
        {
            return ReconnectDelays[attemptIndex];
        }

        return TimeSpan.FromSeconds(30);
    }

    // ── JSON 辅助方法 ─────────────────────────────────────────────────────────

    private static string? GetString(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var prop)
            ? prop.GetString()
            : null;
    }

    private static string? GetString(JsonElement element, string parent, string child)
    {
        if (!element.TryGetProperty(parent, out var parentProp))
        {
            return null;
        }

        return parentProp.TryGetProperty(child, out var childProp)
            ? childProp.GetString()
            : null;
    }

    private static JsonElement? GetElement(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var prop) ? prop : null;
    }

    // ── 内部 JSON 模型 ────────────────────────────────────────────────────────

    private sealed record EndpointData(
        [property: JsonPropertyName("url")] string? Url);

    private sealed record EndpointResponse(
        [property: JsonPropertyName("code")] int Code,
        [property: JsonPropertyName("msg")] string? Msg,
        [property: JsonPropertyName("data")] EndpointData? Data);
}
