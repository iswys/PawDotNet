---
inclusion: always
---

# 产品治理文件 — XiaoPaw（小爪子）

## 产品愿景

XiaoPaw（小爪子）是一款部署在飞书平台的企业内网 AI 工作助手，通过自然语言交互帮助员工完成文件处理、信息检索、飞书平台操作、定时任务管理等日常工作任务。

## 目标用户

- 企业内部员工（通过飞书 p2p 私聊或群聊与 Bot 交互）
- 需要处理 Office 文档（Word/Excel/PPT/PDF）的业务人员
- 需要定时提醒、自动化任务的团队

## 核心业务流程

### 消息接收与处理流程

```mermaid
sequenceDiagram
    participant U as 飞书用户
    participant WS as FeishuWebSocketClient
    participant R as Runner
    participant SM as SessionManager
    participant A as MainAgent (MAF)
    participant SK as McpSkillClient
    participant SB as AIO-Sandbox

    U->>WS: 发送消息（文本/文件/图片）
    WS->>WS: 解析事件帧，过滤白名单
    WS->>R: DispatchAsync(InboundMessage)
    R->>R: 路由到 per-routing_key Channel
    R->>SM: GetOrCreateAsync(routingKey)
    SM-->>R: SessionEntry
    R->>SM: LoadHistoryAsync(sessionId)
    SM-->>R: 历史消息列表
    R->>U: SendThinkingAsync（发送"思考中"卡片）
    R->>A: BuildAgentFn()(userMessage, history, ...)
    A->>SK: InvokeSkillAsync(skillName, task, sessionId)
    SK->>SB: MCP CallTool
    SB-->>SK: 执行结果
    SK-->>A: 结果文本
    A-->>R: 最终回复
    R->>SM: AppendAsync(userEntry, assistantEntry)
    R->>U: UpdateCardAsync（更新卡片为最终回复）
```

### Slash 命令处理流程

```mermaid
flowchart TD
    A[收到消息] --> B{以 / 开头？}
    B -- 否 --> C[进入 Agent 处理]
    B -- 是 --> D{已知命令？}
    D -- 否 --> C
    D -- 是 --> E{命令类型}
    E --> F[/new → 创建新 Session]
    E --> G[/verbose on|off → 切换详细模式]
    E --> H[/status → 查看当前会话信息]
    E --> I[/help → 显示帮助文本]
    F & G & H & I --> J[SendTextAsync 回复]
```

### 定时任务触发流程

```mermaid
sequenceDiagram
    participant CF as tasks.json
    participant CS as CronService (Quartz)
    participant R as Runner
    participant A as MainAgent

    CF->>CS: FileSystemWatcher 热重载
    CS->>CS: 解析 once/interval/cron 调度
    CS->>R: DispatchAsync(InboundMessage, IsCron=true)
    R->>A: 执行任务
    A-->>R: 回复
    R->>飞书: 发送结果到指定 routing_key
```

## 业务约束

- 凭证（app_secret、api_key）绝不出现在日志或 Agent 上下文中
- 群聊消息支持白名单过滤（`feishu:allowed_chats`），p2p 消息始终放行
- 同一 routing_key 的消息串行处理，不同 routing_key 并行执行
- Worker 空闲超时 300s 后自动释放内存

## 非功能性需求

- 可观测性：Prometheus 指标暴露（默认端口 9100），覆盖 Worker 数量、队列积压、错误计数
- 高可用：飞书 WebSocket 断线自动重连（退避序列：1s → 5s → 30s）
- 数据安全：会话历史以 JSONL 格式持久化，index.json 原子写入（write-then-rename）
- 调试支持：`debug:enable_test_api=true` 时启动 TestApiServer（默认端口 9090）替代飞书接入

## 成功指标

- 消息端到端延迟（接收到回复卡片更新）< 30s（正常网络 + 简单任务）
- Skill 执行成功率 > 95%
- 系统 7×24 小时稳定运行，WebSocket 断线后 30s 内自动恢复
