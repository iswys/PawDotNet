---
inclusion: always
---

# Product Steering — XiaoPaw（小爪子）

## 产品愿景

XiaoPaw 是基于飞书的**本地工作助手**，通过 Skills 生态让 AI Agent 接入大量工具能力，同时保证企业级安全隔离。无需公网 IP，适合本地/内网部署。

## 目标用户

- 企业内部团队成员（通过飞书沟通的日常用户）
- 需要 AI 辅助处理文档、搜索、定时任务的知识工作者
- 希望在本地/内网部署 AI 助手、不愿将数据发送到公网的企业

## 核心价值主张

| 维度 | 价值 |
|------|------|
| 安全隔离 | 所有代码执行在 Docker 沙盒中运行，凭证不经过 LLM |
| 无需公网 | 飞书 WebSocket 长连接，适合内网部署 |
| 能力可扩展 | Skills 生态驱动，新能力通过 SKILL.md 动态加载 |
| 多场景接入 | 支持单聊、群聊、话题群三种飞书会话类型 |

## 核心业务流程

### 消息处理主流程

```mermaid
sequenceDiagram
    participant 用户 as 飞书用户
    participant FL as FeishuListener
    participant R as Runner
    participant MA as Main Agent
    participant SC as Sub-Crew
    participant SB as AIO-Sandbox
    participant FS as FeishuSender

    用户->>FL: 发送消息（WebSocket）
    FL->>R: InboundMessage（routing_key）
    R->>R: 入队 per-routing_key Queue
    R->>R: 加载 Session 历史
    R->>FS: send_thinking() → ⏳ 加载卡片
    R->>MA: agent_fn(user_message, history)
    loop ReAct 循环
        MA->>MA: Thought（推理）
        MA->>SC: SkillLoaderTool(skill_name, task)
        SC->>SB: MCP 工具调用
        SB-->>SC: 执行结果
        SC-->>MA: SkillResult
    end
    MA-->>R: 最终回复
    R->>FS: update_card(card_msg_id, reply)
    FS->>用户: 更新卡片内容
```

### 定时任务触发流程

```mermaid
sequenceDiagram
    participant CS as CronService
    participant R as Runner
    participant MA as Main Agent

    CS->>CS: asyncio timer 到期
    CS->>CS: 热重载 tasks.json（mtime 检测）
    CS->>R: dispatch(fake InboundMessage)
    R->>MA: agent_fn(cron_message)
    MA-->>R: 执行结果
```

### Slash 命令处理流程

```mermaid
flowchart TD
    A[收到消息] --> B{以 / 开头？}
    B -- 否 --> C[进入 Agent 处理]
    B -- 是 --> D{命令类型}
    D --> E[/new → 创建新 Session]
    D --> F[/verbose on/off → 切换详细模式]
    D --> G[/status → 查看 Session 信息]
    D --> H[/help → 显示帮助]
    E & F & G & H --> I[send_text 直接回复]
```

## 内置 Skills 清单

| Skill | 类型 | 核心能力 |
|-------|------|---------|
| `pdf` | 任务型 | PDF 解析、文本提取、格式转换 |
| `docx` | 任务型 | Word 文档读取与处理 |
| `pptx` | 任务型 | PPT 文档读取与处理 |
| `xlsx` | 任务型 | Excel 表格读取与处理 |
| `feishu_ops` | 任务型 | 读取飞书云文档、向指定群/用户发消息 |
| `scheduler_mgr` | 任务型 | 创建/查看/更新/删除定时任务 |
| `baidu_search` | 任务型 | 百度千帆网络搜索，支持时间过滤与站点限定 |
| `web_browse` | 任务型 | 网页内容提取 + 浏览器自动化 |
| `history_reader` | 参考型 | 分页读取历史对话记录（内联，无需沙盒） |

## 业务约束

- 凭证（飞书 App Secret、百度 API Key）**绝不经过 LLM**，启动时写入沙盒 `.config/` 目录
- 每个飞书应用对应一个独立进程，技能/记忆/配置互不干扰
- Bot 回复不走 Skill，FeishuSender 在 Runner 层直接调用
- 消息发送使用 uuid 幂等控制，防止网络重试重复发送
- TestAPI（`debug.enable_test_api`）默认关闭，绑定 127.0.0.1，生产环境不暴露

## 成功指标

- 单元测试覆盖率 ≥ 80%（当前 86%，562 个单元测试）
- 消息处理端到端延迟 < 30s（含 Agent 推理 + Sandbox 执行）
- 沙盒执行失败率 < 1%（网络/超时异常）
- 存储清理策略保证磁盘不无限增长

## 非功能需求

- **安全**：凭证隔离（0o600 文件权限）、Session 隔离（routing_key 精确到用户/群/话题）、文件目录隔离
- **可观测性**：双输出日志（控制台 + JSON 行文件）、Prometheus Metrics（`/metrics`）
- **可靠性**：消息发送指数退避重试（最多 3 次）、index.json 原子写入（write-then-rename）
- **可扩展性**：Skills 通过 SKILL.md 动态加载，无需修改框架代码
