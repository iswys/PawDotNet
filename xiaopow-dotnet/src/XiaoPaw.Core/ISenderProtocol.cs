namespace XiaoPaw.Core;

/// <summary>
/// 消息发送协议接口，由 <c>FeishuSender</c> 和 <c>CaptureSender</c> 共同实现。
/// </summary>
public interface ISenderProtocol
{
    /// <summary>
    /// 发送交互式卡片消息（通常用于展示 Agent 最终回复）。
    /// </summary>
    /// <param name="routingKey">目标路由键，格式为 "p2p:ou_xxx"、"group:oc_xxx" 或 "thread:oc_xxx:ot_xxx"。</param>
    /// <param name="text">消息内容（Markdown 或纯文本）。</param>
    /// <param name="rootId">话题根消息 ID（p2p/group 场景可传空字符串）。</param>
    /// <param name="ct">取消令牌。</param>
    Task SendAsync(string routingKey, string text, string rootId, CancellationToken ct = default);

    /// <summary>
    /// 发送"思考中"占位卡片，返回卡片消息 ID 供后续 <see cref="UpdateCardAsync"/> 使用。
    /// </summary>
    /// <param name="routingKey">目标路由键。</param>
    /// <param name="rootId">话题根消息 ID（p2p/group 场景可传空字符串）。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>卡片消息 ID，发送失败时返回 null。</returns>
    Task<string?> SendThinkingAsync(string routingKey, string rootId, CancellationToken ct = default);

    /// <summary>
    /// 更新已发送的卡片消息内容（将"思考中"卡片替换为最终回复）。
    /// </summary>
    /// <param name="cardMsgId">要更新的卡片消息 ID。</param>
    /// <param name="content">新的卡片内容。</param>
    /// <param name="ct">取消令牌。</param>
    Task UpdateCardAsync(string cardMsgId, string content, CancellationToken ct = default);

    /// <summary>
    /// 发送纯文本消息（不使用卡片格式，用于 Slash 命令回复等场景）。
    /// </summary>
    /// <param name="routingKey">目标路由键。</param>
    /// <param name="text">纯文本内容。</param>
    /// <param name="rootId">话题根消息 ID（p2p/group 场景可传空字符串）。</param>
    /// <param name="ct">取消令牌。</param>
    Task SendTextAsync(string routingKey, string text, string rootId, CancellationToken ct = default);
}
