---
inclusion: always
---

# 结构治理文件 — XiaoPaw（小爪子）

## 项目布局

```
dotnet/                          # 解决方案根目录
├── XiaoPaw.sln                  # Visual Studio 解决方案文件
├── Directory.Packages.props     # NuGet 中央包版本管理
├── config.yaml.template         # 配置文件模板（不含真实凭证）
├── config.yaml                  # 运行时配置（gitignore，含凭证）
├── src/
│   ├── XiaoPaw.Host/            # 应用入口，DI 注册，Generic Host
│   │   ├── Program.cs           # Main + BuildHost + ConfigureServices
│   │   └── Runner.cs            # 消息调度引擎（per-routing_key Channel）
│   ├── XiaoPaw.Core/            # 共享模型与接口（无外部依赖）
│   │   ├── ISenderProtocol.cs   # 消息发送抽象接口
│   │   └── Models/
│   │       ├── InboundMessage.cs
│   │       ├── SessionModels.cs
│   │       └── CronModels.cs
│   ├── XiaoPaw.Agents/          # Agent 工厂（MAF 封装）
│   │   ├── AgentConfig.cs       # 人设配置 record
│   │   ├── IMainAgentFactory.cs
│   │   ├── MainAgentFactory.cs  # 主 Agent（MAF ChatClientAgent）
│   │   └── SkillAgentFactory.cs # Sub-Agent + ISkillAgentFactory 接口
│   ├── XiaoPaw.Feishu/          # 飞书平台集成
│   │   ├── FeishuWebSocketClient.cs  # 长连接客户端（BackgroundService）
│   │   ├── FeishuSender.cs      # 消息发送（卡片/文本）
│   │   ├── FeishuDownloader.cs  # 附件下载
│   │   ├── FeishuTokenProvider.cs    # tenant_access_token 管理
│   │   └── RoutingKeyResolver.cs     # routing_key 生成规则
│   ├── XiaoPaw.Skills/          # Skill 加载与 MCP 调用
│   │   ├── SkillLoader.cs       # 扫描 SKILL.md frontmatter
│   │   ├── SkillMetadata.cs     # Skill 元数据 record
│   │   └── McpSkillClient.cs    # MCP C# SDK 封装
│   ├── XiaoPaw.Session/         # 会话生命周期管理
│   │   ├── ISessionManager.cs
│   │   └── SessionManager.cs    # index.json + JSONL 持久化
│   ├── XiaoPaw.Cron/            # 定时任务调度
│   │   ├── CronService.cs       # Quartz.NET + FileSystemWatcher
│   │   └── CronJobExecutor.cs   # Quartz IJob 实现
│   ├── XiaoPaw.Cleanup/         # 数据清理服务
│   │   └── CleanupService.cs
│   ├── XiaoPaw.Observability/   # Prometheus 指标
│   │   ├── MetricsServer.cs
│   │   └── XiaoPawMetrics.cs
│   └── XiaoPaw.Api/             # 调试用 TestApiServer
│       ├── TestApiServer.cs
│       ├── CaptureSender.cs
│       └── Schemas.cs
├── tests/
│   ├── XiaoPaw.Unit.Tests/
│   └── XiaoPaw.Integration.Tests/
├── skills/                      # Python Skill 脚本目录
│   ├── load_skills.yaml         # Skill 清单（enabled/type 配置）
│   ├── baidu_search/
│   │   ├── SKILL.md             # Skill 元数据（YAML frontmatter）
│   │   └── scripts/
│   ├── docx/
│   ├── feishu_ops/
│   ├── history_reader/
│   ├── pdf/
│   ├── pptx/
│   ├── scheduler_mgr/
│   ├── web_browse/
│   └── xlsx/
└── data/                        # 运行时数据目录（gitignore）
    ├── sessions/                # 会话数据（index.json + *.jsonl）
    ├── cron/                    # 定时任务（tasks.json）
    ├── logs/
    ├── traces/
    └── workspace/               # 沙盒工作目录挂载点
```

## 命名规范

| 类型 | 规范 | 示例 |
|------|------|------|
| 类 / 接口 / Record | PascalCase | `SessionManager`, `ISessionManager` |
| 方法 | PascalCase，异步加 `Async` | `LoadHistoryAsync` |
| 私有字段 | `_camelCase` | `_sessionManager` |
| 常量（const） | PascalCase | `IdleTimeoutSeconds` |
| 配置键 | `snake_case`（YAML） | `feishu:app_id` |
| routing_key | `{type}:{id}` | `p2p:ou_xxx`, `group:oc_xxx` |
| Session ID | `s-{uuid12}` | `s-a1b2c3d4e5f6` |
| Skill 名称 | `snake_case` | `baidu_search`, `feishu_ops` |

## 模块组织规则

- `XiaoPaw.Core` 不依赖任何其他 XiaoPaw 模块，只包含共享模型和接口
- 每个模块只暴露必要的 `public` 类型，内部实现用 `internal` 或 `private`
- `XiaoPaw.Host` 是唯一的组合根（Composition Root），负责所有 DI 注册
- Skill 脚本（Python）与 .NET 代码完全解耦，通过 MCP 协议通信

## Skill 文件规范

每个 Skill 目录必须包含 `SKILL.md`，frontmatter 格式：

```yaml
---
name: skill_name
description: "Skill 功能描述（供 Agent 渐进式披露）"
type: task        # task（需沙盒执行）或 reference（直接注入上下文）
version: "1.0.0"
---
```

## 外部服务接口

| 服务 | 协议 | 地址 | 用途 |
|------|------|------|------|
| 飞书 WebSocket | WSS | `open.feishu.cn/open-apis/v1/connections/endpoint` | 接收消息事件 |
| 飞书 REST API | HTTPS | `open.feishu.cn/open-apis/...` | 发送消息、下载附件、获取 Token |
| DashScope LLM | HTTPS | `dashscope.aliyuncs.com/compatible-mode/v1` | LLM 推理（OpenAI 兼容） |
| AIO-Sandbox MCP | HTTP | `localhost:8022/mcp`（可配置） | Skill 脚本执行 |
| Prometheus | HTTP | `localhost:9100`（可配置） | 指标采集 |
| TestApiServer | HTTP | `localhost:9090`（可配置，仅 debug） | 调试消息注入 |

## 数据持久化规范

- `data/sessions/index.json`：routing_key → session 路由映射，原子写入
- `data/sessions/{session_id}.jsonl`：对话历史，每行一条 JSON（meta 或 message）
- `data/cron/tasks.json`：定时任务列表，支持热重载
- 所有写入使用 write-then-rename 模式防止数据损坏
