using System.Text.Json;
using System.Text.Json.Serialization;

namespace XiaoPaw.Core.Models;

/// <summary>
/// 调度配置的类型（三选一）。
/// </summary>
public static class CronScheduleKind
{
    /// <summary>一次性触发（指定时刻）。</summary>
    public const string Once = "once";

    /// <summary>间隔触发（固定毫秒间隔）。</summary>
    public const string Interval = "interval";

    /// <summary>Cron 表达式触发。</summary>
    public const string Cron = "cron";
}

/// <summary>
/// 调度配置（三选一：once / interval / cron）。
/// </summary>
public sealed class CronSchedule
{
    /// <summary>
    /// 调度类型："once"、"interval" 或 "cron"。
    /// </summary>
    [JsonPropertyName("kind")]
    public string Kind { get; init; } = CronScheduleKind.Once;

    /// <summary>
    /// kind="once" 时：触发时刻（毫秒时间戳）。
    /// </summary>
    [JsonPropertyName("at_ms")]
    public long? AtMs { get; init; }

    /// <summary>
    /// kind="interval" 时：间隔毫秒数。
    /// </summary>
    [JsonPropertyName("every_ms")]
    public long? EveryMs { get; init; }

    /// <summary>
    /// kind="cron" 时：Cron 表达式，如 "0 9 * * 1-5"。
    /// </summary>
    [JsonPropertyName("expr")]
    public string? Expr { get; init; }

    /// <summary>
    /// kind="cron" 时：时区，如 "Asia/Shanghai"。
    /// </summary>
    [JsonPropertyName("tz")]
    public string? Tz { get; init; }
}

/// <summary>
/// 触发时的消息内容。
/// </summary>
public sealed class CronPayload
{
    /// <summary>
    /// 目标 routing_key，格式为 "p2p:ou_xxx"、"group:oc_xxx" 或 "thread:oc_xxx:ot_xxx"。
    /// </summary>
    [JsonPropertyName("routing_key")]
    public string RoutingKey { get; init; } = string.Empty;

    /// <summary>
    /// 注入为 InboundMessage.Content 的消息文本。
    /// </summary>
    [JsonPropertyName("message")]
    public string Message { get; init; } = string.Empty;
}

/// <summary>
/// 定时任务运行状态（由 CronService 维护）。
/// </summary>
public sealed class CronState
{
    /// <summary>
    /// 下次运行时刻（毫秒时间戳），可为 null。
    /// </summary>
    [JsonPropertyName("next_run_at_ms")]
    public long? NextRunAtMs { get; set; }

    /// <summary>
    /// 上次运行时刻（毫秒时间戳），可为 null。
    /// </summary>
    [JsonPropertyName("last_run_at_ms")]
    public long? LastRunAtMs { get; set; }

    /// <summary>
    /// 上次运行状态："ok" 或 "error"，可为 null。
    /// </summary>
    [JsonPropertyName("last_status")]
    public string? LastStatus { get; set; }

    /// <summary>
    /// 上次运行错误信息，可为 null。
    /// </summary>
    [JsonPropertyName("last_error")]
    public string? LastError { get; set; }
}

/// <summary>
/// 一个定时任务的完整定义。
/// </summary>
public sealed class CronJob
{
    /// <summary>
    /// 任务唯一标识符。
    /// </summary>
    [JsonPropertyName("id")]
    public string Id { get; init; } = string.Empty;

    /// <summary>
    /// 任务名称（人类可读）。
    /// </summary>
    [JsonPropertyName("name")]
    public string Name { get; init; } = string.Empty;

    /// <summary>
    /// 是否启用该任务。
    /// </summary>
    [JsonPropertyName("enabled")]
    public bool Enabled { get; init; }

    /// <summary>
    /// 运行一次后是否自动删除。
    /// </summary>
    [JsonPropertyName("delete_after_run")]
    public bool DeleteAfterRun { get; init; }

    /// <summary>
    /// 任务创建时间（毫秒时间戳）。
    /// </summary>
    [JsonPropertyName("created_at_ms")]
    public long CreatedAtMs { get; init; }

    /// <summary>
    /// 任务最后更新时间（毫秒时间戳）。
    /// </summary>
    [JsonPropertyName("updated_at_ms")]
    public long UpdatedAtMs { get; init; }

    /// <summary>
    /// 调度配置。
    /// </summary>
    [JsonPropertyName("schedule")]
    public CronSchedule Schedule { get; init; } = new();

    /// <summary>
    /// 触发时的消息内容。
    /// </summary>
    [JsonPropertyName("payload")]
    public CronPayload Payload { get; init; } = new();

    /// <summary>
    /// 运行状态（由 CronService 维护）。
    /// </summary>
    [JsonPropertyName("state")]
    public CronState State { get; set; } = new();
}
