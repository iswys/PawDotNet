using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenAI;
using System.ClientModel;
using XiaoPaw.Agents;
using XiaoPaw.Api;
using XiaoPaw.Cleanup;
using XiaoPaw.Core;
using XiaoPaw.Cron;
using XiaoPaw.Feishu;
using XiaoPaw.Observability;
using XiaoPaw.Session;
using XiaoPaw.Skills;

namespace XiaoPaw.Host;

/// <summary>
/// XiaoPaw .NET 10 应用程序入口。
/// <para>
/// 使用 <see cref="Microsoft.Extensions.Hosting.Host.CreateDefaultBuilder"/> 构建 Generic Host，
/// 从 <c>config.yaml</c> 加载配置，按依赖顺序注册并启动所有服务。
/// </para>
/// <para>
/// 凭证（app_secret、api_key）绝不出现在日志中。
/// </para>
/// </summary>
internal static class Program
{
    /// <summary>
    /// 应用程序主入口。
    /// </summary>
    /// <param name="args">命令行参数。</param>
    public static async Task Main(string[] args)
    {
        var host = BuildHost(args);
        await host.RunAsync().ConfigureAwait(false);
    }

    // ── Host 构建 ─────────────────────────────────────────────────────────────

    /// <summary>
    /// 构建并配置 Generic Host。
    /// </summary>
    /// <param name="args">命令行参数。</param>
    /// <returns>已配置的 <see cref="IHost"/> 实例。</returns>
    internal static IHost BuildHost(string[] args)
    {
        return Microsoft.Extensions.Hosting.Host
            .CreateDefaultBuilder(args)
            .ConfigureAppConfiguration((ctx, config) =>
            {
                // 从可执行文件目录加载 config.yaml
                var exeDir = AppContext.BaseDirectory;
                var configPath = Path.Combine(exeDir, "config.yaml");

                // 开发时 fallback：向上查找 dotnet/ 目录下的 config.yaml
                if (!File.Exists(configPath))
                {
                    var dir = new DirectoryInfo(exeDir);
                    while (dir is not null)
                    {
                        var candidate = Path.Combine(dir.FullName, "config.yaml");
                        if (File.Exists(candidate))
                        {
                            configPath = candidate;
                            break;
                        }
                        dir = dir.Parent;
                    }
                }

                config.AddYamlFile(configPath, optional: false, reloadOnChange: false);
                config.AddEnvironmentVariables();
                config.AddCommandLine(args);
            })
            .ConfigureServices((ctx, services) =>
            {
                var config = ctx.Configuration;
                ConfigureServices(services, config);
            })
            .Build();
    }

    // ── 服务注册 ──────────────────────────────────────────────────────────────

    /// <summary>
    /// 注册所有服务到 DI 容器。
    /// </summary>
    /// <param name="services">服务集合。</param>
    /// <param name="config">应用配置。</param>
    private static void ConfigureServices(IServiceCollection services, IConfiguration config)
    {
        // ── 1. 校验必填配置项 ─────────────────────────────────────────────────
        // 注意：此处仅注册校验逻辑，实际校验在 IHostedService 启动前执行
        // 通过 IHostApplicationLifetime 在 ApplicationStarted 前校验
        services.AddSingleton<IHostedService>(sp =>
            new ConfigValidationService(config, sp.GetRequiredService<ILogger<ConfigValidationService>>()));

        // ── 2. HttpClient 工厂 ────────────────────────────────────────────────
        services.AddHttpClient();

        // ── 3. 读取配置值 ─────────────────────────────────────────────────────
        var feishuAppId = config["feishu:app_id"] ?? string.Empty;
        var feishuAppSecret = config["feishu:app_secret"] ?? string.Empty;
        var baiduApiKey = config["baidu:api_key"];
        var dashScopeApiKey = config["agent:api_key"] ?? config["dashscope:api_key"] ?? string.Empty;
        var dataDir = config["data_dir"] ?? "./data";
        var sandboxUrl = config["sandbox:url"] ?? "http://localhost:8022/mcp";
        var metricsHost = config["observability:metrics_host"] ?? "127.0.0.1";
        var metricsPort = int.TryParse(config["observability:metrics_port"], out var mp) ? mp : 9100;
        var allowedChats = config.GetSection("feishu:allowed_chats").Get<List<string>>();
        var debugEnabled = bool.TryParse(config["debug:enable_test_api"], out var de) && de;
        var testApiHost = config["debug:test_api_host"] ?? "127.0.0.1";
        var testApiPort = int.TryParse(config["debug:test_api_port"], out var tap) ? tap : 9090;

        // 解析 dataDir 相对路径（相对于可执行文件目录）
        if (!Path.IsPathRooted(dataDir))
        {
            dataDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, dataDir));
        }

        // ── 4. 可观测性（MetricsServer）───────────────────────────────────────
        services.AddSingleton(sp => new MetricsServer(
            metricsHost,
            metricsPort,
            sp.GetRequiredService<ILogger<MetricsServer>>()));
        services.AddHostedService(sp => sp.GetRequiredService<MetricsServer>());

        // ── 5. CleanupService ─────────────────────────────────────────────────
        var feishuCreds = new FeishuCredentials(feishuAppId, feishuAppSecret);
        var baiduCreds = string.IsNullOrWhiteSpace(baiduApiKey)
            ? null
            : new BaiduCredentials(baiduApiKey);

        services.AddSingleton(sp => new CleanupService(
            dataDir,
            feishuCreds,
            baiduCreds,
            sp.GetRequiredService<ILogger<CleanupService>>()));
        services.AddHostedService(sp => sp.GetRequiredService<CleanupService>());

        // ── 6. SessionManager ─────────────────────────────────────────────────
        services.AddSingleton<ISessionManager>(sp => new SessionManager(
            dataDir,
            sp.GetRequiredService<ILogger<SessionManager>>()));

        // ── 7. IFeishuTokenProvider ───────────────────────────────────────────
        services.AddSingleton<IFeishuTokenProvider>(sp => new FeishuTokenProvider(
            feishuAppId,
            feishuAppSecret,
            sp.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(FeishuTokenProvider)),
            sp.GetRequiredService<ILogger<FeishuTokenProvider>>()));

        // ── 8. ISenderProtocol ────────────────────────────────────────────────
        if (debugEnabled)
        {
            // debug 模式：使用 CaptureSender
            services.AddSingleton<CaptureSender>(sp => new CaptureSender(
                sp.GetRequiredService<ILogger<CaptureSender>>()));
            services.AddSingleton<ISenderProtocol>(sp => sp.GetRequiredService<CaptureSender>());
        }
        else
        {
            // 生产模式：使用 FeishuSender
            services.AddSingleton<ISenderProtocol>(sp => new FeishuSender(
                sp.GetRequiredService<IFeishuTokenProvider>(),
                sp.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(FeishuSender)),
                sp.GetRequiredService<ILogger<FeishuSender>>()));
        }

        // ── 9. FeishuDownloader ───────────────────────────────────────────────
        services.AddSingleton(sp => new FeishuDownloader(
            sp.GetRequiredService<IFeishuTokenProvider>(),
            sp.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(FeishuDownloader)),
            sp.GetRequiredService<ILogger<FeishuDownloader>>(),
            dataDir));

        // ── 10. IChatClient（通过 OpenAI SDK + Microsoft.Extensions.AI.OpenAI 接入 DashScope）────
        // DashScope 兼容 OpenAI Chat Completions API，用 OpenAIClient + base_url 接入
        // AsIChatClient() 扩展方法来自 Microsoft.Extensions.AI.OpenAI 包
        services.AddSingleton<IChatClient>(_ =>
        {
            var openAiClient = new OpenAIClient(
                new ApiKeyCredential(dashScopeApiKey),
                new OpenAIClientOptions
                {
                    Endpoint = new Uri("https://dashscope.aliyuncs.com/compatible-mode/v1")
                });
            return openAiClient.GetChatClient("qwen3-max").AsIChatClient();
        });

        // ── 11. SkillLoader ───────────────────────────────────────────────────
        var skillsDir = config["skills:local_dir"] ?? "./skills";
        if (!Path.IsPathRooted(skillsDir))
        {
            skillsDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, skillsDir));
        }

        services.AddSingleton(sp => new SkillLoader(
            skillsDir,
            sp.GetRequiredService<ILogger<SkillLoader>>()));

        // ── 12. McpSkillClient ────────────────────────────────────────────────
        services.AddSingleton(sp => new McpSkillClient(
            sandboxUrl,
            sp.GetRequiredService<IHttpClientFactory>(),
            sp.GetRequiredService<ILogger<McpSkillClient>>()));

        // ── 13. AgentConfig（从 agents/config/agents.yaml 加载）──────────────
        services.AddSingleton(sp => LoadAgentConfig(sp.GetRequiredService<ILogger<MainAgentFactory>>()));

        // ── 14. IMainAgentFactory ─────────────────────────────────────────────
        services.AddSingleton<IMainAgentFactory>(sp => new MainAgentFactory(
            sp.GetRequiredService<AgentConfig>(),
            sp.GetRequiredService<IChatClient>(),
            sp.GetRequiredService<SkillLoader>(),
            sp.GetRequiredService<ILogger<MainAgentFactory>>()));

        // ── 15. ISkillAgentFactory ────────────────────────────────────────────
        services.AddSingleton<ISkillAgentFactory>(sp => new SkillAgentFactory(
            sp.GetRequiredService<IChatClient>(),
            sp.GetRequiredService<McpSkillClient>(),
            sp.GetRequiredService<ILogger<SkillAgentFactory>>()));

        // ── 16. Runner ────────────────────────────────────────────────────────
        services.AddSingleton(sp => new Runner(
            sp.GetRequiredService<IMainAgentFactory>(),
            sp.GetRequiredService<ISessionManager>(),
            sp.GetRequiredService<ISenderProtocol>(),
            sp.GetRequiredService<FeishuDownloader>(),
            sp.GetRequiredService<ILogger<Runner>>()));
        services.AddHostedService(sp => sp.GetRequiredService<Runner>());

        // ── 17. CronService ───────────────────────────────────────────────────
        services.AddSingleton(sp => new CronService(
            dataDir,
            msg => sp.GetRequiredService<Runner>().DispatchAsync(msg),
            sp.GetRequiredService<ILogger<CronService>>()));
        services.AddHostedService(sp => sp.GetRequiredService<CronService>());

        // ── 18. FeishuWebSocketClient ─────────────────────────────────────────
        services.AddSingleton(sp =>
        {
            var client = new FeishuWebSocketClient(
                sp.GetRequiredService<IFeishuTokenProvider>(),
                sp.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(FeishuWebSocketClient)),
                sp.GetRequiredService<ILogger<FeishuWebSocketClient>>(),
                allowedChats?.Count > 0 ? allowedChats : null);

            // 连接 OnMessageAsync → Runner.DispatchAsync
            client.OnMessageAsync = msg => sp.GetRequiredService<Runner>().DispatchAsync(msg);

            return client;
        });
        services.AddHostedService(sp => sp.GetRequiredService<FeishuWebSocketClient>());

        // ── 19. TestApiServer（仅 debug 模式）────────────────────────────────
        if (debugEnabled)
        {
            services.AddSingleton(sp => new TestApiServer(
                testApiHost,
                testApiPort,
                enabled: true,
                dispatch: msg => sp.GetRequiredService<Runner>().DispatchAsync(msg),
                captureSender: sp.GetRequiredService<CaptureSender>(),
                sessionManager: sp.GetRequiredService<ISessionManager>(),
                logger: sp.GetRequiredService<ILogger<TestApiServer>>()));
            services.AddHostedService(sp => sp.GetRequiredService<TestApiServer>());
        }
    }

    // ── AgentConfig 加载 ──────────────────────────────────────────────────────

    /// <summary>
    /// 从 <c>agents/config/agents.yaml</c> 加载 Agent 人设配置。
    /// 文件不存在时使用内置默认值。
    /// </summary>
    /// <param name="logger">日志记录器（用于记录加载状态）。</param>
    /// <returns>已加载的 <see cref="AgentConfig"/>。</returns>
    private static AgentConfig LoadAgentConfig(ILogger logger)
    {
        // 查找 agents/config/agents.yaml（相对于可执行文件目录）
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "agents", "config", "agents.yaml"),
            Path.Combine(AppContext.BaseDirectory, "..", "agents", "config", "agents.yaml"),
            Path.Combine(AppContext.BaseDirectory, "..", "..", "agents", "config", "agents.yaml"),
        };

        string? yamlPath = null;
        foreach (var candidate in candidates)
        {
            if (File.Exists(candidate))
            {
                yamlPath = Path.GetFullPath(candidate);
                break;
            }
        }

        if (yamlPath is null)
        {
            logger.LogWarning(
                "agents/config/agents.yaml 未找到，使用内置默认 Agent 配置");
            return DefaultAgentConfig();
        }

        try
        {
            var yaml = File.ReadAllText(yamlPath);
            var config = ParseAgentConfigFromYaml(yaml);
            logger.LogInformation("AgentConfig 已从 {Path} 加载", yamlPath);
            return config;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "解析 agents.yaml 失败，使用内置默认 Agent 配置");
            return DefaultAgentConfig();
        }
    }

    /// <summary>
    /// 从 YAML 文本解析 <see cref="AgentConfig"/>（仅解析 orchestrator 节点）。
    /// 通过临时文件使用 NetEscapades.Configuration.Yaml 解析。
    /// </summary>
    private static AgentConfig ParseAgentConfigFromYaml(string yaml)
    {
        // 写入临时文件，通过 NetEscapades.Configuration.Yaml 解析
        var tmpFile = Path.Combine(Path.GetTempPath(), $"agents_{Guid.NewGuid():N}.yaml");
        try
        {
            File.WriteAllText(tmpFile, yaml);
            var agentConfig = new ConfigurationBuilder()
                .AddYamlFile(tmpFile, optional: false, reloadOnChange: false)
                .Build();

            var role = agentConfig["orchestrator:role"] ?? "XiaoPaw 工作助手";
            var goal = agentConfig["orchestrator:goal"] ?? "理解用户需求，通过 Skills 完成任务";
            var backstory = agentConfig["orchestrator:backstory"] ?? string.Empty;
            var maxIter = int.TryParse(agentConfig["orchestrator:max_iter"], out var mi) ? mi : 50;

            return new AgentConfig(role, goal, backstory, maxIter);
        }
        finally
        {
            try { File.Delete(tmpFile); } catch { /* 忽略清理失败 */ }
        }
    }

    /// <summary>
    /// 内置默认 Agent 配置（agents.yaml 不存在时使用）。
    /// </summary>
    private static AgentConfig DefaultAgentConfig() =>
        new(
            Role: "XiaoPaw 工作助手",
            Goal: "理解用户的工作需求，通过合理使用 Skills 完成任务，给出准确、有帮助的回复。",
            Backstory: "你是 XiaoPaw（小爪子），部署在飞书的本地工作助手，专为企业内网场景设计。",
            MaxIter: 50);
}

// ── 配置校验服务 ──────────────────────────────────────────────────────────────

/// <summary>
/// 启动时校验必填配置项的 <see cref="IHostedService"/>。
/// <para>
/// 必填项缺失时记录 <c>LogCritical</c> 并调用 <see cref="Environment.Exit(int)"/> 以非零退出码退出。
/// </para>
/// </summary>
internal sealed class ConfigValidationService : IHostedService
{
    private static readonly string[] RequiredKeys =
    [
        "feishu:app_id",
        "feishu:app_secret",
    ];

    private readonly IConfiguration _config;
    private readonly ILogger<ConfigValidationService> _logger;

    /// <summary>
    /// 初始化 <see cref="ConfigValidationService"/>。
    /// </summary>
    /// <param name="config">应用配置。</param>
    /// <param name="logger">日志记录器。</param>
    public ConfigValidationService(IConfiguration config, ILogger<ConfigValidationService> logger)
    {
        _config = config;
        _logger = logger;
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        var missing = RequiredKeys
            .Where(key => string.IsNullOrWhiteSpace(_config[key]))
            .ToArray();

        if (missing.Length > 0)
        {
            foreach (var key in missing)
            {
                // 仅记录 key 名称，绝不记录值（凭证安全）
                _logger.LogCritical(
                    "必填配置项缺失：{Key}。请在 config.yaml 中配置后重启。",
                    key);
            }

            _logger.LogCritical("配置校验失败，应用程序退出（exit code 1）");
            Environment.Exit(1);
        }

        _logger.LogInformation("配置校验通过");
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
