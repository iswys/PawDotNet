using System.Text.Json.Serialization;

namespace XiaoPaw.Core.Models;

/// <summary>
/// index.json 中的单个 session 元数据快照。
/// </summary>
/// <param name="Id">Session ID，格式为 "s-{uuid12}"。</param>
/// <param name="CreatedAt">创建时间，ISO 8601 格式。</param>
/// <param name="Verbose">是否开启详细模式，默认为 false。</param>
/// <param name="MessageCount">消息数量，默认为 0。</param>
public record SessionEntry(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("created_at")] string CreatedAt,
    [property: JsonPropertyName("verbose")] bool Verbose = false,
    [property: JsonPropertyName("message_count")] int MessageCount = 0
);

/// <summary>
/// JSONL 中的一条对话消息。
/// </summary>
/// <param name="Role">角色，"user" 或 "assistant"。</param>
/// <param name="Content">消息内容。</param>
/// <param name="Ts">毫秒时间戳。</param>
/// <param name="FeishuMsgId">飞书消息 ID，可为 null。</param>
public record MessageEntry(
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("content")] string Content,
    [property: JsonPropertyName("ts")] long Ts,
    [property: JsonPropertyName("feishu_msg_id")] string? FeishuMsgId = null
);
