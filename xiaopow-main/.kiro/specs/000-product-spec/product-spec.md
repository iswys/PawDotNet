# XiaoPaw（小爪子）产品规格文档

> 版本：1.0 | 生成方式：Discover 工作流逆向分析 | 日期：2026-04-14

---

## 执行摘要

XiaoPaw（小爪子）是基于飞书的本地工作助手，通过 Skills 生态让 AI Agent 接入大量工具能力，同时保证企业级安全隔离。核心特点：飞书 WebSocket 长连接（无需公网 IP）、AIO-Sandbox Docker 隔离执行、凭证不经过 LLM。

当前状态：全部功能模块已实现并通过测试（562 单元测试，86% 覆盖率；29 集成测试）。

---

## 产品概述

### 定位

企业内网 AI 工作助手，通过飞书接入，Skills 驱动能力扩展，Docker 沙盒保证安全隔离。

### 目标用户

- 企业内部团队成员（飞书日常用户）
- 需要 AI 辅助处理文档、搜索、定时任务的知识工作者
- 希望本地/内网部署、不愿数据出公网的企业

### 核心架构

```mermaid
graph TB
    subgraph 飞书平台
        FS_WS[飞书 WebSocket 事件]
        FS_API[飞书 REST API]
    end

    subgraph XiaoPaw 主进程
        FL[FeishuListener]
        Runner[Runner 执行引擎]
        MA[Main Agent]
        SLT[SkillLoaderTool]
        SC[Sub-Crew]
        FS[FeishuSender]
        CS[CronService]
        CLS[CleanupService]
    end

    subgraph AIO-Sandbox 容器
        SB[MCP Server]
        CFG[.config/feishu.json\n.config/baidu.json]
    end

    subgraph 存储层
        SESS[(sessions/)]
        TRACE[(traces/)]
        WS[(workspace/)]
        CRON[(cron/tasks.json)]
    end

    FS_WS --> FL --> Runner
    Runner --> MA --> SLT --> SC --> SB
    SB --> CFG
    Runner --> FS --> FS_API
    CS --> Runner
    CLS --> WS
    Runner --> SESS
    Runner --> TRACE
    SB --> WS
```

---

## 功能清单

### 核心功能

| 功能 | 状态 | 说明 |
|------|------|------|
| 飞书 WebSocket 接入 | ✅ 已实现 | 单聊、群聊、话题群三种场景 |
| 消息路由（routing_key） | ✅ 已实现 | p2p / group / thread 三种类型 |
| Session 管理 | ✅ 已实现 | index.json + JSONL，并发安全 |
| Main Agent（ReAct） | ✅ 已实现 | CrewAI + Qwen3-max，单工具原则 |
| SkillLoaderTool | ✅ 已实现 | 渐进式披露 + Sub-Crew 触发 |
| Sub-Crew + AIO-Sandbox | ✅ 已实现 | MCP 协议，全工具开放 |
| 卡片消息 + Loading 效果 | ✅ 已实现 | send_thinking + update_card |
| Markdown 富文本渲染 | ✅ 已实现 | lark_md 格式 interactive 卡片 |
| Slash 命令系统 | ✅ 已实现 | /new /verbose /status /help |
| Verbose 详细模式 | ✅ 已实现 | 实时推送 Agent 推理过程 |
| 附件下载 | ✅ 已实现 | 图片/文件下载到 session uploads/ |
| 定时任务（CronService） | ✅ 已实现 | at/every/cron 三种模式，热重载 |
| 存储清理（CleanupService） | ✅ 已实现 | 双触发，按策略清理 |
| TestAPI | ✅ 已实现 | HTTP 接口本地调试，仅 debug 模式 |
| Prometheus Metrics | ✅ 已实现 | /metrics 端点，多维度指标 |
| 结构化日志 | ✅ 已实现 | 控制台 + JSON 行文件 |

### 内置 Skills

| Skill | 类型 | 状态 | 核心能力 |
|-------|------|------|---------|
| `pdf` | 任务型 | ✅ | PDF 解析、文本提取、格式转换 |
| `docx` | 任务型 | ✅ | Word 文档读取与处理 |
| `pptx` | 任务型 | ✅ | PPT 文档读取与处理 |
| `xlsx` | 任务型 | ✅ | Excel 表格读取与处理 |
| `feishu_ops` | 任务型 | ✅ | 读取飞书云文档、向指定群/用户发消息 |
| `scheduler_mgr` | 任务型 | ✅ | 创建/查看/更新/删除定时任务 |
| `baidu_search` | 任务型 | ✅ | 百度千帆网络搜索 |
| `web_browse` | 任务型 | ✅ | 网页内容提取 + 浏览器自动化 |
| `history_reader` | 参考型 | ✅ | 分页读取历史对话记录（内联） |

---

## 系统架构详解

### 消息处理时序

```mermaid
sequenceDiagram
    participant 用户 as 飞书用户
    participant FL as FeishuListener
    participant R as Runner
    participant DL as Downloader
    participant MA as Main Agent
    participant SLT as SkillLoaderTool
    participant SC as Sub-Crew
    participant SB as AIO-Sandbox
    participant FS as FeishuSender

    用户->>FL: WebSocket 消息事件
    FL->>R: InboundMessage{routing_key, content, attachment?}
    R->>R: 入队 per-routing_key Queue（串行）
    R->>R: get_or_create Session

    alt 有附件
        R->>DL: download(msg_id, attachment, session_id)
        DL->>用户: GET /messages/:id/resources/:key
        DL-->>R: 本地文件路径
        R->>R: 改写 content 为沙盒路径提示
    end

    R->>FS: send_thinking() → ⏳ 加载卡片
    FS-->>R: card_msg_id

    R->>MA: agent_fn(user_message, history, session_id)

    loop ReAct 循环（最多 50 次）
        MA->>MA: Thought 推理
        MA->>SLT: skill_loader(skill_name, task_context)
        alt 参考型 Skill
            SLT-->>MA: SKILL.md 指令文本
        else 任务型 Skill
            SLT->>SC: build_skill_crew(skill, instructions)
            SC->>SB: MCP 工具调用
            SB-->>SC: 执行结果
            SC-->>SLT: SkillResult{errcode, message, data}
            SLT-->>MA: 任务摘要
        end
    end

    MA-->>R: 最终回复（MainTaskOutput.reply）
    R->>R: session_append(user + assistant)
    R->>FS: update_card(card_msg_id, reply)
    FS->>用户: PATCH 更新卡片内容
```

### 数据流图

```mermaid
flowchart LR
    A[飞书 WebSocket] -->|InboundMessage| B[Runner]
    B -->|routing_key| C[SessionManager]
    C -->|history| B
    B -->|user_message + history| D[Main Agent]
    D -->|SkillLoaderTool| E[Sub-Crew]
    E -->|MCP| F[AIO-Sandbox]
    F -->|读写| G[workspace/sessions/sid/]
    D -->|reply| B
    B -->|append| C
    B -->|update_card| H[FeishuSender]
    H -->|REST API| A
```

---

## 技术规格

### 技术栈

| 层次 | 技术 | 版本 |
|------|------|------|
| 语言 | Python | 3.12+ |
| Agent 框架 | CrewAI | latest |
| LLM | 通义千问 Qwen3-max | - |
| 飞书 SDK | lark-oapi | ≥1.0.0 |
| 异步框架 | asyncio + aiohttp | ≥3.9 |
| 数据验证 | Pydantic | v2 |
| 定时任务 | croniter | ≥2.0.0 |
| 可观测性 | prometheus_client | latest |
| 测试 | pytest + pytest-asyncio | ≥8.0 |

### 关键配置参数

| 参数 | 默认值 | 说明 |
|------|--------|------|
| `agent.model` | `qwen3-max` | 主 Agent LLM 模型 |
| `agent.max_iter` | 50 | 主 Agent 最大迭代次数 |
| `agent.sub_agent_max_iter` | 20 | Sub-Agent 最大迭代次数 |
| `agent.timeout_s` | 300 | Agent 执行超时（秒） |
| `session.max_history_turns` | 20 | 注入 LLM 的最大历史轮数 |
| `runner.queue_idle_timeout_s` | 300 | Worker 空闲超时（秒） |
| `runner.max_queue_size` | 10 | 每个 routing_key 最大队列长度 |
| `sender.max_retries` | 3 | 消息发送最大重试次数 |
| `sandbox.url` | `http://localhost:8022/mcp` | AIO-Sandbox MCP 端点 |
| `sandbox.timeout_s` | 120 | Sandbox 执行超时（秒） |

---

## API 参考

### TestAPI（debug 模式）

**POST** `http://127.0.0.1:9090/api/test/message`

请求体：
```json
{
  "routing_key": "p2p:ou_test001",
  "content": "你好",
  "attachment": {
    "file_path": "/path/to/file.pdf"
  }
}
```

响应体：
```json
{
  "msg_id": "test_xxx",
  "reply": "Agent 回复内容",
  "session_id": "s-uuid-001",
  "duration_ms": 2345,
  "skills_called": ["baidu_search"]
}
```

**DELETE** `http://127.0.0.1:9090/api/test/sessions` — 清空所有 session 数据

### Prometheus Metrics

**GET** `http://127.0.0.1:9100/metrics`

主要指标：

| 指标名 | 类型 | 说明 |
|--------|------|------|
| `xiaopaw_feishu_events_total` | Counter | 飞书事件总数（按 event_type/chat_type） |
| `xiaopaw_inbound_messages_total` | Counter | 入站消息总数（按 routing_key_type/has_attachment） |
| `xiaopaw_runner_workers_active` | Gauge | 活跃 Worker 数（按 routing_key_type） |
| `xiaopaw_runner_queue_size` | Gauge | 队列长度（按 routing_key_type） |
| `xiaopaw_http_requests_total` | Counter | HTTP 请求总数（按 path/method/status_code） |
| `xiaopaw_errors_total` | Counter | 错误总数（按 component/error_type） |

---

## 质量与测试

### 测试覆盖（2026-03-10）

| 类型 | 数量 | 覆盖率 |
|------|------|--------|
| 单元测试 | 562 | 86% |
| 集成测试（no-llm） | 29 | - |

### 测试命令

```bash
# 单元测试（含覆盖率）
python3 -m pytest tests/unit/ -v --cov=xiaopaw --cov-report=term-missing

# 集成测试（无 LLM，无 Sandbox）
python3 -m pytest tests/integration/ -m "not llm and not sandbox" -v

# 集成测试（含 LLM）
python3 -m pytest tests/integration/test_e2e_conversation.py -m "llm and not sandbox" -v -s
```

---

## 部署与运维

### 部署架构

```mermaid
flowchart LR
    subgraph 主机
        XP[XiaoPaw 主进程\nPython]
        DATA[data/ 目录]
    end

    subgraph Docker
        SB[AIO-Sandbox\nMCP Server :8022]
    end

    XP -->|MCP HTTP| SB
    SB -->|挂载| DATA
    XP -->|读写| DATA
```

### 启动步骤

```bash
# 1. 启动 AIO-Sandbox
docker compose -f sandbox-docker-compose.yaml up -d

# 2. 配置环境变量
export QWEN_API_KEY=<阿里云千问 API Key>
export BAIDU_API_KEY=<百度千帆 API Key>

# 3. 复制并填写配置
cp config.yaml.template config.yaml

# 4. 启动 XiaoPaw
python3 -m xiaopaw.main
```

### 存储清理策略

```mermaid
flowchart TD
    A[XiaoPaw 启动] --> B[CleanupService.sweep]
    C[每日 3:00 协程] --> D[CleanupService.sweep]
    B & D --> E[_sync_sweep]
    E --> F[tmp/ → 1天]
    E --> G[uploads/ → 7天]
    E --> H[outputs/ → 30天]
    E --> I[traces/ → 30天]
    E --> J[sessions/*.jsonl → 365天]
```

---

## 已知问题与技术债务

| 编号 | 文件 | 问题 | 优先级 |
|------|------|------|--------|
| M1 | `aliyun_llm.py:110-139` | `_normalize_multimodal_tool_result` 用脆弱字符串匹配检测图片 URL，易被注入破坏 | MEDIUM |

---

## 后续规划

| 功能 | 计划课程 | 说明 |
|------|---------|------|
| 长记忆沉淀 | 第22课（记忆篇） | Entity Memory、向量库、上下文管理 |
| Bot 入群欢迎卡片 | 待排期 | `on_bot_added` 回调实现 |
| session.jsonl 归档压缩 | 第22课 | 移至 archive/，压缩为 .jsonl.gz |

---

## 建议与 SDD 采纳路径

1. 使用 **Specify** 工作流为每个新 Skill 创建功能规格
2. 使用 **Plan** 工作流设计新 Skill 的技术架构
3. 使用 **Analyze** 工作流定期检查各模块一致性
4. 使用 **Sync** 工作流在每次迭代后同步文档与实现
5. 优先修复 M1 技术债务（multimodal 图片 URL 检测逻辑）
