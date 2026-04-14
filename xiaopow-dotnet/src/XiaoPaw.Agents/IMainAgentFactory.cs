using XiaoPaw.Core.Models;

namespace XiaoPaw.Agents;

/// <summary>
/// 主 Agent 工厂接口。
/// </summary>
public interface IMainAgentFactory
{
    /// <summary>
    /// 返回 agent_fn 委托，每次调用重建 Agent 实例（防状态污染）。
    /// </summary>
    /// <returns>
    /// 异步委托，参数依次为：
    /// <list type="bullet">
    ///   <item><description><c>userMessage</c>：用户消息内容</description></item>
    ///   <item><description><c>history</c>：历史消息列表</description></item>
    ///   <item><description><c>sessionId</c>：当前会话 ID</description></item>
    ///   <item><description><c>routingKey</c>：路由键</description></item>
    ///   <item><description><c>verbose</c>：是否输出中间推理步骤</description></item>
    /// </list>
    /// 返回 assistant 最终回复文本。
    /// </returns>
    Func<string, IReadOnlyList<MessageEntry>, string, string, bool, Task<string>> BuildAgentFn();
}
