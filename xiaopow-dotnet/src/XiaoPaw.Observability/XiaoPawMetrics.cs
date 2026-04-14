using Prometheus;

namespace XiaoPaw.Observability;

/// <summary>
/// XiaoPaw 全局 Prometheus 指标定义与 helper 方法。
/// <para>
/// 所有指标均为静态字段，在进程生命周期内唯一存在。
/// 通过静态 helper 方法更新指标，避免调用方直接操作 Prometheus 对象。
/// </para>
/// </summary>
public static class XiaoPawMetrics
{
    // ── Gauges ────────────────────────────────────────────────────────────────

    /// <summary>
    /// 当前活跃 Worker 数量，按 routing_key 类型（p2p / group / thread）分组。
    /// </summary>
    public static readonly Gauge RunnerWorkersActive = Metrics.CreateGauge(
        "runner_workers_active",
        "当前活跃的 Runner Worker 数量",
        new GaugeConfiguration
        {
            LabelNames = ["routing_key_type"]
        });

    /// <summary>
    /// 各 routing_key 类型的消息队列积压数量。
    /// </summary>
    public static readonly Gauge RunnerQueueSize = Metrics.CreateGauge(
        "runner_queue_size",
        "Runner 消息队列当前积压数量",
        new GaugeConfiguration
        {
            LabelNames = ["routing_key_type"]
        });

    // ── Counters ──────────────────────────────────────────────────────────────

    /// <summary>
    /// 飞书事件总数，按事件类型和聊天类型分组。
    /// </summary>
    public static readonly Counter FeishuEventsTotal = Metrics.CreateCounter(
        "feishu_events_total",
        "接收到的飞书事件总数",
        new CounterConfiguration
        {
            LabelNames = ["event_type", "chat_type"]
        });

    /// <summary>
    /// 入站消息总数，按 routing_key 类型和是否含附件分组。
    /// </summary>
    public static readonly Counter InboundMessagesTotal = Metrics.CreateCounter(
        "inbound_messages_total",
        "处理的入站消息总数",
        new CounterConfiguration
        {
            LabelNames = ["routing_key_type", "has_attachment"]
        });

    /// <summary>
    /// 错误总数，按组件和错误类型分组。
    /// </summary>
    public static readonly Counter ErrorsTotal = Metrics.CreateCounter(
        "errors_total",
        "各组件发生的错误总数",
        new CounterConfiguration
        {
            LabelNames = ["component", "error_type"]
        });

    // ── Helper 方法 ───────────────────────────────────────────────────────────

    /// <summary>
    /// 记录一次飞书事件。
    /// </summary>
    /// <param name="eventType">事件类型，如 "im.message.receive_v1"。</param>
    /// <param name="chatType">聊天类型，如 "p2p" 或 "group"。</param>
    public static void RecordFeishuEvent(string eventType, string chatType)
        => FeishuEventsTotal.WithLabels(eventType, chatType).Inc();

    /// <summary>
    /// 记录一条入站消息。
    /// </summary>
    /// <param name="routingKey">完整 routing_key，用于提取类型前缀（p2p / group / thread）。</param>
    /// <param name="hasAttachment">是否含附件。</param>
    public static void RecordInboundMessage(string routingKey, bool hasAttachment)
    {
        var keyType = ExtractRoutingKeyType(routingKey);
        InboundMessagesTotal.WithLabels(keyType, hasAttachment ? "true" : "false").Inc();
    }

    /// <summary>
    /// 记录一次错误。
    /// </summary>
    /// <param name="component">发生错误的组件名称，如 "feishu_sender"、"runner"。</param>
    /// <param name="errorType">错误类型，如 "HttpRequestException"、"TimeoutException"。</param>
    public static void RecordError(string component, string errorType)
        => ErrorsTotal.WithLabels(component, errorType).Inc();

    /// <summary>
    /// 更新指定 routing_key 类型的活跃 Worker 数量。
    /// </summary>
    /// <param name="routingKey">完整 routing_key。</param>
    /// <param name="delta">变化量（+1 表示新增，-1 表示移除）。</param>
    public static void UpdateWorkerCount(string routingKey, int delta)
    {
        var keyType = ExtractRoutingKeyType(routingKey);
        RunnerWorkersActive.WithLabels(keyType).Inc(delta);
    }

    /// <summary>
    /// 设置指定 routing_key 类型的队列积压数量。
    /// </summary>
    /// <param name="routingKey">完整 routing_key。</param>
    /// <param name="size">当前队列大小。</param>
    public static void SetQueueSize(string routingKey, double size)
    {
        var keyType = ExtractRoutingKeyType(routingKey);
        RunnerQueueSize.WithLabels(keyType).Set(size);
    }

    /// <summary>
    /// 从 routing_key 中提取类型前缀（p2p / group / thread / unknown）。
    /// </summary>
    private static string ExtractRoutingKeyType(string routingKey)
    {
        if (routingKey.StartsWith("p2p:", StringComparison.Ordinal)) return "p2p";
        if (routingKey.StartsWith("group:", StringComparison.Ordinal)) return "group";
        if (routingKey.StartsWith("thread:", StringComparison.Ordinal)) return "thread";
        return "unknown";
    }
}
