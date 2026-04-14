# 产品规格文档 — XiaoPaw（小爪子）

## 执行摘要

XiaoPaw（小爪子）是一款基于 .NET 10 构建、部署在飞书平台的企业内网 AI 工作助手。通过飞书 WebSocket 长连接接收消息，借助 Microsoft Agents Framework（MAF）驱动 LLM 推理，并通过 MCP 协议调用 AIO-Sandbox 中的 Python Skill 脚本完成文件处理、信息检索、平台操作等任务。

---

## 产品概述

- 接入方式：飞书 Bot（p2p 私聊 + 群聊）
- 部署形态：企业内网自托管，.NET Generic Host 进程
- LLM 后端：阿里云 DashScope（qwen3-max），兼容 OpenAI API
- Skill 执行：AIO-Sandbox（Python 沙盒），通过 MCP 协议通信

---

## 功能清单

### 核心功能

| 功能 | 状态 | 说明 |
|------|------|------|
| 飞书消息接收 | 已实现 | WebSocket 长连接，支持文本/post/图片/文件 |
| 多会话管理 | 已实现 | per-routing_key 独立 Session，JSONL 持久化 |
| Agent 推理 | 已实现 | MAF ChatClientAgent，支持 verbose 模式 |
| Skill 调用 | 已实现 | MCP 协议，9 个内置 Skill |
| 定时任务 | 已实现 | Quartz.NET，支持 once/interval/cron，热重载 |
| 附件处理 | 已实现 | 图片/文件下载到沙盒工作目录 |
| Slash 命令 | 已实现 | /new /verbose /status /help |
| 卡片消息 | 已实现 | 先发"思考中"占位卡片，完成后更新内容 |

### 内置 Skill 清单

| Skill | 类型 | 功能 |
|-------|------|------|
| `pdf` | task | PDF 读取、表单填写、图片转换 |
| `docx` | task | Word 文档处理、批注、修订 |
| `pptx` | task | PPT 处理与内容提取 |
| `xlsx` | task | Excel 数据处理（pandas/openpyxl） |
| `feishu_ops` | task | 飞书文档/表格/多维表格/日历操作 |
| `scheduler_mgr` | task | 定时任务增删改查（读写 tasks.json） |
| `baidu_search` | task | 百度千帆搜索 API |
| `web_browse` | task | 网页浏览与 Markdown 内容提取 |
| `history_reader` | reference | 对话历史读取规范（直接注入 Agent 上下文） |

---

## 架构概览

```mermaid
graph LR
    飞书平台 -->|WebSocket| FeishuWebSocketClient
    FeishuWebSocketClient -->|InboundMessage| Runner
    Runner -->|per-routing_key Channel| Worker
    Worker --> SessionManager
    Worker --> MainAgentFactory
    MainAgentFactory -->|MAF ChatClientAgent| DashScope[DashScope LLM]
    MainAgentFactory --> SkillLoader
    Worker --> SkillAgentFactory
    SkillAgentFactory -->|MCP| AIOSandbox[AIO-Sandbox]
    AIOSandbox -->|Python Scripts| Skills
    Runner -->|ISenderProtocol| FeishuSender
    FeishuSender -->|REST API| 飞书平台
    CronService -->|Quartz.NET| Runner
    MetricsServer -->|Prometheus| 监控系统
```

---

## 技术摘要

- 运行时：.NET 10，C# 13
- AI 框架：Microsoft Agents Framework（MAF）
- LLM：DashScope qwen3-max（OpenAI 兼容接入）
- MCP：ModelContextProtocol C# SDK 1.0.0
- 定时：Quartz.NET 3.15
- 可观测：prometheus-net 8.0
- 配置：YAML（NetEscapades.Configuration.Yaml）
- 测试：xUnit 2.9 + Moq 4.20

---

## 并发模型

```mermaid
flowchart TD
    A[DispatchAsync] --> B{routing_key 已有 Channel？}
    B -- 是 --> C[写入已有 Channel]
    B -- 否 --> D[创建新 Channel + Worker Task]
    D --> C
    C --> E[Worker 串行消费]
    E --> F{空闲超时 300s？}
    F -- 是 --> G[Worker 退出，释放内存]
    F -- 否 --> E
```

- 同一 routing_key：串行处理（Channel + 单 Worker）
- 不同 routing_key：并行处理（独立 Channel + Worker）
- Worker 空闲 300s 自动退出

---

## 会话数据模型

```mermaid
erDiagram
    RoutingKey ||--o{ SessionEntry : "index.json 路由"
    SessionEntry ||--o{ MessageEntry : "*.jsonl 历史"
    SessionEntry {
        string id "s-{uuid12}"
        string created_at
        bool verbose
        int message_count
    }
    MessageEntry {
        string type "meta | message"
        string role "user | assistant"
        string content
        long ts
        string feishu_msg_id
    }
```

---

## 配置项说明

| 配置键 | 必填 | 默认值 | 说明 |
|--------|------|--------|------|
| `feishu:app_id` | 是 | — | 飞书应用 ID |
| `feishu:app_secret` | 是 | — | 飞书应用密钥 |
| `feishu:allowed_chats` | 否 | 空（全放行） | 群聊白名单 |
| `agent:api_key` | 是 | — | DashScope API Key |
| `agent:model` | 否 | `qwen3-max` | LLM 模型名 |
| `agent:max_iter` | 否 | `50` | Agent 最大迭代次数 |
| `sandbox:url` | 否 | `http://localhost:8022/mcp` | AIO-Sandbox MCP 地址 |
| `data_dir` | 否 | `./data` | 数据目录 |
| `observability:metrics_port` | 否 | `9100` | Prometheus 端口 |
| `debug:enable_test_api` | 否 | `false` | 启用调试 API |

---

## 已知问题与技术债

| 项目 | 类型 | 说明 |
|------|------|------|
| `SkillAgentFactory._chatClient` 未使用 | 代码异味 | `_chatClient` 字段注入但未读取，Sub-Agent 推理实际委托给 McpSkillClient |
| Logger 参数计算开销 | 性能提示 | 部分 `LogInformation` 调用未使用 `LoggerMessage` source generator |
| Agent 无工具调用 | 功能限制 | `MainAgentFactory` 中 `tools: null`，MAF 工具调用能力未启用 |
| Skill 类型未区分执行路径 | 架构 | `load_skills.yaml` 中 `type: reference` 的 Skill 与 `task` 类型在 .NET 侧处理逻辑相同 |

---

## 建议与 SDD 采纳路径

1. 为每个 Skill 创建独立的 Specify 规格文档（`.kiro/specs/{skill-name}/requirements.md`）
2. 针对 `SkillAgentFactory` 的 `_chatClient` 未使用问题，运行 Analyze 工作流做一致性检查
3. 考虑为 `MainAgentFactory` 的工具调用能力创建 Plan，启用 MAF 原生工具路由
4. 为 `CronService` 的热重载逻辑补充集成测试规格
