using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using System.Net.Http;

namespace XiaoPaw.Skills;

/// <summary>
/// 通过 MCP C# SDK 调用 AIO-Sandbox HTTP 端点，执行指定 Skill 任务。
/// </summary>
public class McpSkillClient
{
    /// <summary>AIO-Sandbox MCP 端点的默认地址。</summary>
    private const string DefaultSandboxUrl = "http://localhost:8022/mcp";

    private readonly string _sandboxUrl;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<McpSkillClient> _logger;

    /// <summary>
    /// 初始化 <see cref="McpSkillClient"/>。
    /// </summary>
    /// <param name="sandboxUrl">AIO-Sandbox MCP 端点 URL，默认为 <c>http://localhost:8022/mcp</c>。</param>
    /// <param name="httpClientFactory">用于创建 <see cref="System.Net.Http.HttpClient"/> 实例的工厂，避免直接 new HttpClient。</param>
    /// <param name="logger">日志记录器。</param>
    public McpSkillClient(
        string sandboxUrl,
        IHttpClientFactory httpClientFactory,
        ILogger<McpSkillClient> logger)
    {
        _sandboxUrl = string.IsNullOrWhiteSpace(sandboxUrl) ? DefaultSandboxUrl : sandboxUrl;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    /// <summary>
    /// 通过 MCP 协议调用 AIO-Sandbox 执行指定 Skill 任务。
    /// </summary>
    /// <param name="skillName">要调用的 Skill 名称（如 <c>baidu_search</c>）。</param>
    /// <param name="task">传递给 Skill 的任务描述或参数。</param>
    /// <param name="sessionId">当前会话 ID，用于沙盒工作目录隔离。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>Skill 执行结果的文本内容。</returns>
    /// <exception cref="InvalidOperationException">MCP 连接或工具调用失败时抛出。</exception>
    public async Task<string> InvokeSkillAsync(
        string skillName,
        string task,
        string sessionId,
        CancellationToken ct = default)
    {
        _logger.LogInformation(
            "调用 Skill: {SkillName}, SessionId: {SessionId}, SandboxUrl: {SandboxUrl}",
            skillName, sessionId, _sandboxUrl);

        var httpClient = _httpClientFactory.CreateClient(nameof(McpSkillClient));

        var transportOptions = new HttpClientTransportOptions
        {
            Endpoint = new Uri(_sandboxUrl),
            Name = "aio-sandbox",
        };

        await using var transport = new HttpClientTransport(
            transportOptions,
            httpClient,
            loggerFactory: null,
            ownsHttpClient: false);

        await using var mcpClient = await McpClient.CreateAsync(
            transport,
            cancellationToken: ct);

        var arguments = new Dictionary<string, object?>
        {
            ["skill_name"] = skillName,
            ["task"] = task,
            ["session_id"] = sessionId,
        };

        CallToolResult result;
        try
        {
            result = await mcpClient.CallToolAsync(
                skillName,
                arguments,
                cancellationToken: ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "MCP 工具调用失败: skill={SkillName}", skillName);
            throw new InvalidOperationException($"MCP 工具调用失败: {skillName}", ex);
        }

        if (result.IsError == true)
        {
            var errorText = ExtractText(result.Content);
            _logger.LogWarning("Skill {SkillName} 返回错误: {Error}", skillName, errorText);
            return errorText;
        }

        var output = ExtractText(result.Content);
        _logger.LogInformation("Skill {SkillName} 执行完成，结果长度: {Length}", skillName, output.Length);
        return output;
    }

    /// <summary>
    /// 从 MCP <see cref="ContentBlock"/> 列表中提取所有文本内容并拼接。
    /// </summary>
    private static string ExtractText(IEnumerable<ContentBlock> content)
    {
        var parts = content
            .OfType<TextContentBlock>()
            .Select(b => b.Text);
        return string.Join("\n", parts);
    }
}
