using System;

namespace XiaoPaw.Feishu;

/// <summary>
/// 将飞书事件字段映射为统一路由键的纯静态工具类。
/// </summary>
/// <remarks>
/// 路由规则：
/// <list type="bullet">
///   <item><description>单聊 (p2p)：<c>p2p:{senderId}</c></description></item>
///   <item><description>群聊 (group) 无话题：<c>group:{chatId}</c></description></item>
///   <item><description>群聊 (group) 有话题：<c>thread:{chatId}:{threadId}</c></description></item>
/// </list>
/// </remarks>
public static class RoutingKeyResolver
{
    /// <summary>
    /// 根据飞书消息字段解析出 routing_key 字符串。
    /// </summary>
    /// <param name="chatType">飞书消息的 chat_type，如 "p2p" 或 "group"。</param>
    /// <param name="senderId">发送者的 open_id（p2p 场景使用）。</param>
    /// <param name="chatId">群聊的 chat_id（group/thread 场景使用）。</param>
    /// <param name="threadId">话题 ID；为 null 或空字符串时视为无话题。</param>
    /// <returns>
    /// 格式化的 routing_key 字符串：
    /// <list type="bullet">
    ///   <item><description><c>p2p:{senderId}</c></description></item>
    ///   <item><description><c>group:{chatId}</c></description></item>
    ///   <item><description><c>thread:{chatId}:{threadId}</c></description></item>
    /// </list>
    /// </returns>
    /// <exception cref="ArgumentException">当 <paramref name="chatType"/> 不是 "p2p" 或 "group" 时抛出。</exception>
    public static string Resolve(string chatType, string senderId, string chatId, string? threadId)
    {
        if (chatType == "p2p")
        {
            return $"p2p:{senderId}";
        }

        if (chatType == "group")
        {
            if (string.IsNullOrEmpty(threadId))
            {
                return $"group:{chatId}";
            }
            return $"thread:{chatId}:{threadId}";
        }

        throw new ArgumentException($"Unsupported chatType: '{chatType}'. Expected 'p2p' or 'group'.", nameof(chatType));
    }
}
