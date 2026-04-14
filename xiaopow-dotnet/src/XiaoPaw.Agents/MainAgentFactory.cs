using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using XiaoPaw.Core.Models;
using XiaoPaw.Skills;

namespace XiaoPaw.Agents;

/// <summary>
/// 主 Agent 工厂实现，使用 Microsoft Agent Framework (MAF) 的
/// <see cref="ChatClientAgent"/> 抽象替代直接调用 <see cref="IChatClient"/>。
/// 每次调用 <see cref="BuildAgentFn"/> 返回一个新的异步委托，
/// 委托内部重建 <see cref="ChatClientAgent"/> 实例（防状态污染）。
/// </summary>
/// <remarks>
/// 凭证绝不传入 Agent 上下文（NON-NEGOTIABLE）。
/// </remarks>
public sealed class MainAgentFactory : IMainAgentFactory
{
    private readonly AgentConfig _config;
    private readonly IChatClient _chatClient;
    private readonly SkillLoader _skillLoader;
    private readonly ILogger<MainAgentFactory> _logger;

    /// <summary>
    /// 初始化 <see cref="MainAgentFactory"/>。
    /// </summary>
    /// <param name="config">Agent 人设配置（role/goal/backstory）。</param>
    /// <param name="chatClient">
    /// LLM 聊天客户端，由 MAF 的 <see cref="ChatClientAgent"/> 内部使用。
    /// 通过 <c>Microsoft.Extensions.AI.OpenAI</c> 的 <c>AsIChatClient()</c> 适配 DashScope。
    /// </param>
    /// <param name="skillLoader">Skill 加载器，用于构建可用 Skill 列表注入 instructions。</param>
    /// <param name="logger">日志记录器。</param>
    public MainAgentFactory(
        AgentConfig config,
        IChatClient chatClient,
        SkillLoader skillLoader,
        ILogger<MainAgentFactory> logger)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(chatClient);
        ArgumentNullException.ThrowIfNull(skillLoader);
        ArgumentNullException.ThrowIfNull(logger);

        _config = config;
        _chatClient = chatClient;
        _skillLoader = skillLoader;
        _logger = logger;
    }

    /// <inheritdoc />
    public Func<string, IReadOnlyList<MessageEntry>, string, string, bool, Task<string>> BuildAgentFn()
    {
        // 每次调用 BuildAgentFn 捕获当前配置快照，返回全新委托（防状态污染）
        var config = _config;
        var chatClient = _chatClient;
        var skillLoader = _skillLoader;
        var logger = _logger;

        return async (userMessage, history, sessionId, routingKey, verbose) =>
        {
            logger.LogInformation(
                "MAF Agent 开始处理，SessionId: {SessionId}, RoutingKey: {RoutingKey}, Verbose: {Verbose}",
                sessionId, routingKey, verbose);

            // 1. 构建 instructions（包含 role/goal/backstory 和可用 Skill 列表，不包含任何凭证）
            var skillList = skillLoader.GetSkillList();
            var instructions = BuildInstructions(config, skillList);

            // 2. 每次请求重建 MAF ChatClientAgent 实例（防状态污染）
            //    ChatClientAgent(IChatClient, name, description, instructions, tools, loggerFactory, serviceProvider)
            var agent = new ChatClientAgent(
                chatClient,
                name: "XiaoPaw",
                description: config.Role,
                instructions: instructions,
                tools: null);

            // 3. 将历史消息转换为 ChatMessage 列表（MAF 使用 Microsoft.Extensions.AI 的 ChatMessage）
            var messages = new List<ChatMessage>();
            foreach (var entry in history)
            {
                var role = entry.Role == "assistant" ? ChatRole.Assistant : ChatRole.User;
                messages.Add(new ChatMessage(role, entry.Content));
            }
            // 追加当前用户消息
            messages.Add(new ChatMessage(ChatRole.User, userMessage));

            // 4. 通过 MAF 的 RunAsync 执行 Agent
            //    verbose=false 时通过 ChatClientAgentRunOptions 传入 enable_thinking=false 抑制 Qwen3 推理
            AgentResponse response;
            try
            {
                ChatClientAgentRunOptions? runOptions = null;
                if (!verbose)
                {
                    runOptions = new ChatClientAgentRunOptions(new ChatOptions
                    {
                        AdditionalProperties = new AdditionalPropertiesDictionary
                        {
                            ["enable_thinking"] = false
                        }
                    });
                }

                response = await agent.RunAsync(messages, options: runOptions).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "MAF Agent 调用失败，SessionId: {SessionId}", sessionId);
                throw;
            }

            // 5. 从 AgentResponse.Text 提取最终回复（MAF 聚合所有 TextContent）
            var reply = response.Text ?? string.Empty;

            logger.LogInformation(
                "MAF Agent 处理完成，SessionId: {SessionId}, 回复长度: {Length}",
                sessionId, reply.Length);

            return reply;
        };
    }

    // ── 私有辅助方法 ──────────────────────────────────────────────────────────

    /// <summary>
    /// 构建 Agent instructions（system prompt），包含人设和可用 Skill 列表。
    /// 绝不包含任何凭证信息。
    /// </summary>
    private static string BuildInstructions(AgentConfig config, string skillList)
    {
        return $"""
            角色：{config.Role}

            目标：
            {config.Goal}

            背景：
            {config.Backstory}

            {skillList}
            """;
    }
}
