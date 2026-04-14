using XiaoPaw.Core.Models;

namespace XiaoPaw.Session;

/// <summary>
/// 会话管理器接口，负责 Session 生命周期管理、index.json 路由映射与 JSONL 对话历史读写。
/// </summary>
public interface ISessionManager
{
    /// <summary>
    /// 获取 <paramref name="routingKey"/> 对应的当前活跃 Session；若不存在则创建新 Session。
    /// </summary>
    /// <param name="routingKey">路由键，格式为 p2p:{id}、group:{id} 或 thread:{chatId}:{threadId}。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>当前活跃的 <see cref="SessionEntry"/>。</returns>
    Task<SessionEntry> GetOrCreateAsync(string routingKey, CancellationToken ct = default);

    /// <summary>
    /// 为 <paramref name="routingKey"/> 创建新 Session 并将其设为活跃 Session。
    /// </summary>
    /// <param name="routingKey">路由键。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>新创建的 <see cref="SessionEntry"/>。</returns>
    Task<SessionEntry> CreateNewSessionAsync(string routingKey, CancellationToken ct = default);

    /// <summary>
    /// 更新 <paramref name="routingKey"/> 当前活跃 Session 的 Verbose 标志。
    /// </summary>
    /// <param name="routingKey">路由键。</param>
    /// <param name="verbose">是否开启详细模式。</param>
    /// <param name="ct">取消令牌。</param>
    Task UpdateVerboseAsync(string routingKey, bool verbose, CancellationToken ct = default);

    /// <summary>
    /// 读取指定 Session 的对话历史，跳过 meta 行，返回最近 <paramref name="maxTurns"/> 轮消息。
    /// </summary>
    /// <param name="sessionId">Session ID，格式为 s-{uuid12}。</param>
    /// <param name="maxTurns">最大轮数（每轮 = user + assistant），默认 20。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>消息列表（只读）。</returns>
    Task<IReadOnlyList<MessageEntry>> LoadHistoryAsync(string sessionId, int maxTurns = 20, CancellationToken ct = default);

    /// <summary>
    /// 向指定 Session 的 JSONL 文件追加一对 user/assistant 消息，并更新 index.json 中的 message_count。
    /// </summary>
    /// <param name="sessionId">Session ID。</param>
    /// <param name="userEntry">用户消息条目。</param>
    /// <param name="assistantEntry">助手消息条目。</param>
    /// <param name="ct">取消令牌。</param>
    Task AppendAsync(string sessionId, MessageEntry userEntry, MessageEntry assistantEntry, CancellationToken ct = default);

    /// <summary>
    /// 清空所有 Session 数据：删除所有 JSONL 文件并重置 index.json。
    /// </summary>
    /// <param name="ct">取消令牌。</param>
    Task ClearAllAsync(CancellationToken ct = default);
}
