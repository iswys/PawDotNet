---
inclusion: always
---

# 技术治理文件 — XiaoPaw（小爪子）

## 技术栈

| 层次 | 技术选型 |
|------|---------|
| 运行时 | .NET 10 |
| 应用框架 | Microsoft.Extensions.Hosting（Generic Host） |
| AI 框架 | Microsoft Agents Framework (MAF) — `Microsoft.Agents.AI` |
| LLM 接入 | DashScope（阿里云）兼容 OpenAI API，模型：`qwen3-max` |
| AI 抽象层 | `Microsoft.Extensions.AI` + `Microsoft.Extensions.AI.OpenAI` |
| MCP 协议 | `ModelContextProtocol` 1.0.0（C# SDK） |
| 定时任务 | Quartz.NET 3.15 |
| 可观测性 | prometheus-net 8.0 |
| 配置格式 | YAML（`NetEscapades.Configuration.Yaml`） |
| 序列化 | System.Text.Json |
| 测试框架 | xUnit 2.9 + Moq 4.20 |
| Skill 脚本 | Python（运行于 AIO-Sandbox） |

## 项目结构与依赖关系

```mermaid
graph TD
    Host[XiaoPaw.Host] --> Agents
    Host --> Api
    Host --> Cleanup
    Host --> Cron
    Host --> Feishu
    Host --> Observability
    Host --> Session
    Host --> Skills
    Agents --> Core
    Agents --> Skills
    Feishu --> Core
    Session --> Core
    Cron --> Core
    Skills --> Core
    Api --> Core
    Cleanup --> Core
```

## 核心数据结构

```mermaid
erDiagram
    InboundMessage {
        string RoutingKey
        string Content
        string MsgId
        string RootId
        string SenderId
        long Ts
        bool IsCron
        Attachment Attachment
    }
    Attachment {
        string MsgType
        string FileKey
        string FileName
    }
    SessionEntry {
        string Id
        string CreatedAt
        bool Verbose
        int MessageCount
    }
    MessageEntry {
        string Role
        string Content
        long Ts
        string FeishuMsgId
    }
    CronJob {
        string Id
        string Name
        bool Enabled
        bool DeleteAfterRun
        long CreatedAtMs
        long UpdatedAtMs
        CronSchedule Schedule
        CronPayload Payload
        CronState State
    }
    CronSchedule {
        string Kind
        long AtMs
        long EveryMs
        string Expr
        string Tz
    }
    CronPayload {
        string RoutingKey
        string Message
    }
    SkillMetadata {
        string Name
        string Description
        string Type
        string Version
        string SkillDir
    }
    AgentConfig {
        string Role
        string Goal
        string Backstory
        int MaxIter
    }

    InboundMessage ||--o| Attachment : contains
    SessionEntry ||--o{ MessageEntry : has
    CronJob ||--|| CronSchedule : has
    CronJob ||--|| CronPayload : has
```

## 开发原则

- **凭证安全**：app_secret、api_key 绝不出现在日志、Agent 上下文或代码注释中（NON-NEGOTIABLE）
- **防状态污染**：每次请求重建 Agent 实例（`BuildAgentFn()` 返回新委托）
- **非破坏性**：Discover 工作流只读分析，不修改现有代码
- **原子写入**：所有持久化文件使用 write-then-rename（`.tmp` → 目标文件）
- **依赖注入**：所有服务通过 `IServiceCollection` 注册，构造函数注入

## 编码规范

- 文件、类、方法命名：PascalCase
- 私有字段：`_camelCase`
- 常量：`PascalCase`（静态只读）或 `UPPER_SNAKE_CASE`（const）
- 异步方法统一加 `Async` 后缀，使用 `.ConfigureAwait(false)`
- 所有公开 API 必须有 XML 文档注释（`<summary>`）
- 日志只记录 key 名称，绝不记录凭证值

## 质量门禁

- 单元测试：`tests/XiaoPaw.Unit.Tests/`
- 集成测试：`tests/XiaoPaw.Integration.Tests/`
- 测试框架：xUnit + Moq + coverlet
- 启动时配置校验：`ConfigValidationService` 检查必填项，缺失则 `exit(1)`

## 依赖管理

- 使用 `Directory.Packages.props` 集中管理所有 NuGet 包版本（Central Package Management）
- 各项目 `.csproj` 只声明 `<PackageReference>`，不指定版本号
