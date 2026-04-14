using System.Text.Json.Serialization;

namespace XiaoPaw.Core.Models;

/// <summary>
/// 飞书附件元信息（Listener 解析，Runner 下载）。
/// </summary>
/// <param name="MsgType">消息类型，如 "image" 或 "file"。</param>
/// <param name="FileKey">飞书 file_key / image_key。</param>
/// <param name="FileName">文件名（image 无文件名时用 "{image_key}.jpg"）。</param>
public record Attachment(
    [property: JsonPropertyName("msg_type")] string MsgType,
    [property: JsonPropertyName("file_key")] string FileKey,
    [property: JsonPropertyName("file_name")] string FileName
);

/// <summary>
/// 框架内流转的标准化消息对象。
/// </summary>
/// <param name="RoutingKey">路由键，格式为 "p2p:ou_xxx"、"group:oc_xxx" 或 "thread:oc_xxx:ot_xxx"。</param>
/// <param name="Content">纯文本内容（附件消息时可为空）。</param>
/// <param name="MsgId">飞书 message_id。</param>
/// <param name="RootId">话题根消息 ID。</param>
/// <param name="SenderId">发送者 open_id。</param>
/// <param name="Ts">创建时间（毫秒时间戳）。</param>
/// <param name="IsCron">是否为定时任务触发的消息，默认为 false。</param>
/// <param name="Attachment">附件元信息，可为 null。</param>
public record InboundMessage(
    [property: JsonPropertyName("routing_key")] string RoutingKey,
    [property: JsonPropertyName("content")] string Content,
    [property: JsonPropertyName("msg_id")] string MsgId,
    [property: JsonPropertyName("root_id")] string RootId,
    [property: JsonPropertyName("sender_id")] string SenderId,
    [property: JsonPropertyName("ts")] long Ts,
    [property: JsonPropertyName("is_cron")] bool IsCron = false,
    [property: JsonPropertyName("attachment")] Attachment? Attachment = null
);
