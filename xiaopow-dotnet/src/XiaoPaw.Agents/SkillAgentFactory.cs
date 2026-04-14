using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using XiaoPaw.Skills;

namespace XiaoPaw.Agents;

/// <summary>
/// Skill Sub-Agent 工厂接口。
/// </summary>
public interface ISkillAgentFactory
{
    /// <summary>
    /// 重建 sub-agent 实例并执行指定 Skill 任务（防状态污染）。
    /// </summary>
    /// <param name="skillName">要执行的 Skill 名称（如 <c>baidu_search</c>）。</param>
    /// <param name="task">传递给 Skill 的任务描述。</param>
    /// <param name="sessionId">当前会话 ID，用于沙盒工作目录隔离。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>Skill 执行结果文本。</returns>
    Task<string> BuildSkillAgentAsync(
        string skillName,
        string task,
        string sessionId,
        CancellationToken ct = default);
}

/// <summary>
/// Skill Sub-Agent 工厂实现。
/// 每次调用 <see cref="BuildSkillAgentAsync"/> 重建 sub-agent 实例（防状态污染），
/// 实际执行通过 <see cref="McpSkillClient"/> 调用 AIO-Sandbox MCP 端点完成。
/// </summary>
public sealed class SkillAgentFactory : ISkillAgentFactory
{
    private readonly IChatClient _chatClient;
    private readonly McpSkillClient _mcpClient;
    private readonly ILogger<SkillAgentFactory> _logger;

    /// <summary>
    /// 初始化 <see cref="SkillAgentFactory"/>。
    /// </summary>
    /// <param name="chatClient">LLM 聊天客户端（用于 sub-agent 推理）。</param>
    /// <param name="mcpClient">MCP Skill 客户端，负责调用 AIO-Sandbox。</param>
    /// <param name="logger">日志记录器。</param>
    public SkillAgentFactory(
        IChatClient chatClient,
        McpSkillClient mcpClient,
        ILogger<SkillAgentFactory> logger)
    {
        ArgumentNullException.ThrowIfNull(chatClient);
        ArgumentNullException.ThrowIfNull(mcpClient);
        ArgumentNullException.ThrowIfNull(logger);

        _chatClient = chatClient;
        _mcpClient = mcpClient;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<string> BuildSkillAgentAsync(
        string skillName,
        string task,
        string sessionId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(skillName);
        ArgumentException.ThrowIfNullOrWhiteSpace(task);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);

        _logger.LogInformation(
            "Sub-Agent 开始执行 Skill: {SkillName}, SessionId: {SessionId}",
            skillName, sessionId);

        // 每次调用重建 sub-agent 上下文（防状态污染）
        // 实际执行委托给 McpSkillClient，通过 MCP 协议在 AIO-Sandbox 中运行
        string result;
        try
        {
            result = await _mcpClient.InvokeSkillAsync(skillName, task, sessionId, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Skill 执行失败: {SkillName}, SessionId: {SessionId}", skillName, sessionId);
            throw;
        }

        _logger.LogInformation(
            "Sub-Agent 执行完成: {SkillName}, SessionId: {SessionId}, 结果长度: {Length}",
            skillName, sessionId, result.Length);

        return result;
    }
}
