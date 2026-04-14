# Design Document — XiaoPaw .NET 10

## Overview

XiaoPaw .NET 10 是对现有 Python 3.12 + CrewAI 实现的功能对等移植，目标框架 `net10.0`，语言版本 C# 14。整体业务流程与 Python 版保持一致：飞书 WebSocket 长连接接收消息 → Runner 串行队列调度 → Agent 推理 + MCP Skill 调用 → 飞书卡片回复。

两个版本完全独立，各自拥有独立的 `dotnet/skills/` 和 `dotnet/data/` 目录，互不干扰。飞书 WebSocket 接入采用自实现方式（`System.Net.WebSockets.ClientWebSocket`），无需 lark-oapi 依赖，约 300 行 C# 代码实现完整协议栈。

## Architecture

### High-Level 系统架构

```mermaid
graph TB
    subgraph 飞书云
        FW[飞书 WebSocket 服务]
        FAPI[飞书 REST API]
    end

    subgraph XiaoPaw .NET 10 进程
        subgraph XiaoPaw.Feishu
            FWC[FeishuWebSocketClient]
            FTP[FeishuTokenProvider]
            FSender[FeishuSender]
            FDL[FeishuDownloader]
            RKR[RoutingKeyResolver]
        end

        subgraph XiaoPaw.Host
            Runner[Runner\nper-routing_key Channel]
        end

        subgraph XiaoPaw.Session
            SM[SessionManager\nindex.json + JSONL]
        end

        subgraph XiaoPaw.Agents
            MAF[MainAgentFactory]
            SAF[SkillAgentFactory]
            DSC[DashScopeClient\nIChatClient]
        end

        subgraph XiaoPaw.Skills
            SL[SkillLoader]
            MCP[McpClient]
        end

        subgraph XiaoPaw.Cron
            CS[CronService\nQuartz.NET]
        end

        subgraph XiaoPaw.Cleanup
            CLS[CleanupService]
        end

        subgraph XiaoPaw.Observability
            OBS[ObservabilityService\nprometheus-net + ILogger]
        end

        subgraph XiaoPaw.Api
            TAS[TestApiServer\nMinimal API]
            CAP[CaptureSender]
        end
    end

    subgraph 外部服务
        DashScope[阿里云 DashScope\nQwen3-max]
        Sandbox[AIO-Sandbox\nMCP HTTP :8022]
    end

    FW -->|WebSocket 帧| FWC
    FWC -->|InboundMessage| Runner
    CS -->|合成 InboundMessage| Runner
    TAS -->|合成 InboundMessage| Runner
    Runner -->|agent_fn| MAF
    MAF -->|IChatClient| DSC
    DSC -->|HTTP| DashScope
    MAF -->|SkillLoaderTool| SL
    SL -->|MCP| MCP
    MCP -->|HTTP| Sandbox
    Runner -->|ISenderProtocol| FSender
    Runner -->|ISenderProtocol| CAP
    FSender -->|REST API| FAPI
    FDL -->|REST API| FAPI
    Runner -->|读写| SM
    CLS -->|清理| SM
    OBS -->|/metrics| 外部监控
```

### 消息处理主流程

```mermaid
sequenceDiagram
    participant 用户 as 飞书用户
    participant FWC as FeishuWebSocketClient
    participant R as Runner
    participant SM as SessionManager
    participant FS as FeishuSender
    participant MA as MainAgentFactory
    participant SL as SkillLoader
    participant SB as AIO-Sandbox

    用户->>FWC: WebSocket 帧 (type=2 Event)
    FWC->>FWC: 解析 InboundMessage + RoutingKeyResolver
    FWC->>R: DispatchAsync(InboundMessage)
    R->>R: Channel<InboundMessage> 入队
    R->>SM: GetOrCreateAsync(routing_key)
    R->>SM: LoadHistoryAsync(session_id)
    R->>FS: SendThinkingAsync → card_msg_id
    R->>MA: BuildAgentFnAsync → agent_fn
    MA->>MA: 构建新 Agent 实例（防状态污染）
    loop ReAct 循环
        MA->>SL: SkillLoaderTool(skill_name, task)
        SL->>SB: MCP 工具调用
        SB-->>SL: 执行结果
        SL-->>MA: SkillResult
    end
    MA-->>R: reply string
    R->>SM: AppendAsync(session_id, user, assistant)
    R->>FS: UpdateCardAsync(card_msg_id, reply)
    FS->>用户: 更新卡片内容
```

### 服务启动顺序

```mermaid
graph LR
    OBS[ObservabilityService] --> CLS[CleanupService]
    CLS --> SM[SessionManager]
    SM --> Runner[Runner]
    Runner --> CS[CronService]
    CS --> FWC[FeishuWebSocketClient]
    FWC --> TAS[TestApiServer\n仅 debug]
```

## Components and Interfaces

### 项目依赖关系

```mermaid
graph TD
    Core[XiaoPaw.Core]
    Feishu[XiaoPaw.Feishu] --> Core
    Session[XiaoPaw.Session] --> Core
    Agents[XiaoPaw.Agents] --> Core
    Skills[XiaoPaw.Skills] --> Core
    Cron[XiaoPaw.Cron] --> Core
    Cleanup[XiaoPaw.Cleanup] --> Core
    Observability[XiaoPaw.Observability]
    Api[XiaoPaw.Api] --> Core
    Api --> Session
    Host[XiaoPaw.Host] --> Feishu
    Host --> Session
    Host --> Agents
    Host --> Skills
    Host --> Cron
    Host --> Cleanup
    Host --> Observability
    Host --> Api
```

### XiaoPaw.Core — 核心接口与模型

```csharp
// 核心数据模型
public record Attachment(string MsgType, string FileKey, string FileName);

public record InboundMessage(
    string RoutingKey,
    string Content,
    string MsgId,
    string RootId,
    string SenderId,
    long Ts,
    bool IsCron = false,
    Attachment? Attachment = null
);

public record SessionEntry(
    string Id,
    string CreatedAt,
    bool Verbose = false,
    int MessageCount = 0
);

public record MessageEntry(
    string Role,
    string Content,
    long Ts,
    string? FeishuMsgId = null
);

// ISenderProtocol — FeishuSender 与 CaptureSender 共同实现
public interface ISenderProtocol
{
    Task SendAsync(string routingKey, string text, string rootId);
    Task<string?> SendThinkingAsync(string routingKey, string rootId);
    Task UpdateCardAsync(string cardMsgId, string content);
    Task SendTextAsync(string routingKey, string text, string rootId);
}
```

### XiaoPaw.Feishu — 飞书协议层

```csharp
// Token 提供者（TTL 2h，提前 5min 刷新）
public interface IFeishuTokenProvider
{
    Task<string> GetTokenAsync(CancellationToken ct = default);
}

public class FeishuTokenProvider : IFeishuTokenProvider
{
    // 内部维护 _token, _expiresAt
    // 提前 5min 触发刷新：_expiresAt - TimeSpan.FromMinutes(5)
}

// WebSocket 帧模型
public record FeishuFrame(int Type, string? Data, string? Headers);
// Type: 1=Ping, 2=Event, 3=ConnAck

// WebSocket 客户端
public class FeishuWebSocketClient : IHostedService
{
    // 三步握手：GetToken → GetEndpoint → ConnectAsync
    // 帧路由：type=1→Pong, type=2→OnEvent, type=3→OnConnAck
    // 重连延迟：[1s, 5s, 30s]
    public Func<InboundMessage, Task>? OnMessageAsync { get; set; }
    public Func<string, string, Task>? OnBotAddedAsync { get; set; }
}

// routing_key 解析纯函数
public static class RoutingKeyResolver
{
    public static string Resolve(
        string chatType, string senderId, string chatId, string? threadId);
    // p2p → "p2p:{senderId}"
    // group (no threadId) → "group:{chatId}"
    // group + threadId → "thread:{chatId}:{threadId}"
}

// 消息发送器
public class FeishuSender : ISenderProtocol
{
    // p2p: POST /im/v1/messages, receive_id_type=open_id
    // group: POST /im/v1/messages, receive_id_type=chat_id
    // thread + rootId: POST /im/v1/messages/{rootId}/reply, reply_in_thread=true
    // thread + empty rootId: fallback to chat_id
    // UpdateCard: PATCH /im/v1/messages/{cardMsgId}
    // 重试：3次，指数退避 1s/2s/4s，UUID 幂等键
}

// 附件下载器
public class FeishuDownloader
{
    Task<string?> DownloadAsync(string msgId, Attachment attachment, string sessionId);
    // GET /im/v1/messages/{msgId}/resources/{fileKey}?type={image|file}
    // 保存至 dotnet/data/workspace/sessions/{sessionId}/uploads/{fileName}
}
```

### XiaoPaw.Session — 会话管理

```csharp
public interface ISessionManager
{
    Task<SessionEntry> GetOrCreateAsync(string routingKey);
    Task<SessionEntry> CreateNewSessionAsync(string routingKey);
    Task UpdateVerboseAsync(string routingKey, bool verbose);
    Task<IReadOnlyList<MessageEntry>> LoadHistoryAsync(string sessionId, int maxTurns = 20);
    Task AppendAsync(string sessionId, string user, string feishuMsgId, string assistant);
    Task ClearAllAsync();
}

public class SessionManager : ISessionManager
{
    // _index_lock: SemaphoreSlim(1,1) 保护 index.json
    // _jsonl_locks: ConcurrentDictionary<string, SemaphoreSlim> per-session
    // write-then-rename: File.Move(tmp, target, overwrite: true)
    // JSONL flush: FileStream.FlushAsync(flushToDisk: true)
}
```

### XiaoPaw.Agents — Agent 工厂

```csharp
public interface IMainAgentFactory
{
    // 返回 agent_fn 委托，每次调用重建 Agent 实例
    Func<string, IReadOnlyList<MessageEntry>, string, string, string, bool, Task<string>>
        BuildAgentFn();
}

public interface ISkillAgentFactory
{
    Task<string> BuildSkillAgentAsync(string skillName, string task, string sessionId);
}

// DashScope IChatClient 适配器
public class DashScopeClient : IChatClient
{
    // 端点: https://dashscope.aliyuncs.com/compatible-mode/v1
    // 模型: qwen3-max
    // 实现 IChatClient (Microsoft.Extensions.AI)
}
```

### XiaoPaw.Host — Runner 执行引擎

```csharp
public class Runner : IHostedService
{
    // _channels: Dictionary<string, Channel<InboundMessage>>
    // _workers: Dictionary<string, Task>
    // _dispatch_lock: SemaphoreSlim(1,1)
    // 空闲超时: 300s

    Task DispatchAsync(InboundMessage inbound);
    Task ShutdownAsync();

    // Slash Commands: /new /verbose /status /help
}
```

### XiaoPaw.Cron — 定时任务

```csharp
public class CronService : IHostedService
{
    // Quartz.NET IScheduler
    // FileSystemWatcher 监听 dotnet/data/cron/tasks.json
    // 热重载：文件变更后 5s 内重新加载
    // 触发时构造 InboundMessage(IsCron=true) → Runner.DispatchAsync
}
```

### XiaoPaw.Cleanup — 存储清理

```csharp
public class CleanupService : IHostedService
{
    // _lock: SemaphoreSlim(1,1) 防止并发 sweep
    // Task.Run 在后台线程执行文件系统操作
    Task SweepAsync();
    void WriteFeishuCredentials(string appId, string appSecret);
    void WriteBaiduCredentials(string apiKey);
    // 文件权限: Unix 0o600 / Windows FileSecurity ACL
}
```

### XiaoPaw.Api — 测试 API

```csharp
// 仅 debug.enable_test_api=true 时启动
// 绑定 127.0.0.1:9090
public class TestApiServer : IHostedService
{
    // POST /api/test/message → TestRequest → TestResponse
    // DELETE /api/test/sessions → SessionManager.ClearAllAsync
    // FluentValidation: routing_key 非空, content 非空
}

public class CaptureSender : ISenderProtocol
{
    // ConcurrentDictionary<string, string> _captured
    // 供 TestApiServer 等待并获取回复
}
```

## Data Models

### 核心数据模型 ER 图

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
    CronState {
        long NextRunAtMs
        long LastRunAtMs
        string LastStatus
        string LastError
    }

    InboundMessage ||--o| Attachment : "contains"
    SessionEntry ||--o{ MessageEntry : "has many"
    CronJob ||--|| CronSchedule : "has"
    CronJob ||--|| CronPayload : "has"
    CronJob ||--|| CronState : "has"
```

### index.json 结构

```json
{
  "p2p:ou_abc123": {
    "active_session_id": "s-a1b2c3d4e5f6",
    "sessions": [
      {
        "id": "s-a1b2c3d4e5f6",
        "created_at": "2025-01-01T00:00:00Z",
        "verbose": false,
        "message_count": 4
      }
    ]
  }
}
```

### {session_id}.jsonl 结构

```jsonl
{"type":"meta","session_id":"s-a1b2c3d4e5f6","routing_key":"p2p:ou_abc123","created_at":"2025-01-01T00:00:00Z"}
{"type":"message","role":"user","content":"你好","ts":1735689600000,"feishu_msg_id":"om_xxx"}
{"type":"message","role":"assistant","content":"你好！有什么可以帮你的？","ts":1735689600000}
```

### routing_key 格式规范

| 会话类型 | 条件 | routing_key 格式 | 发送方式 |
|---------|------|-----------------|---------|
| 单聊 p2p | `chat_type=="p2p"` | `p2p:{sender_open_id}` | `receive_id_type=open_id` |
| 群聊 group | `chat_type=="group"` && `thread_id` 为空 | `group:{chat_id}` | `receive_id_type=chat_id` |
| 话题群 thread | `chat_type=="group"` && `thread_id` 非空 | `thread:{chat_id}:{thread_id}` | `POST /reply` + `reply_in_thread=true` |

### 并发控制对照表

| 资源 | 保护方式 | .NET 实现 |
|------|---------|----------|
| `index.json` | `_index_lock` + write-then-rename | `SemaphoreSlim(1,1)` + `File.Move(overwrite:true)` |
| `{sid}.jsonl` | per-session `_jsonl_locks` | `ConcurrentDictionary<string, SemaphoreSlim>` |
| Runner 队列/Worker | `_dispatch_lock` | `SemaphoreSlim(1,1)` |
| CleanupService.sweep | `_lock` | `SemaphoreSlim(1,1)` |

## Correctness Properties

*A property is a characteristic or behavior that should hold true across all valid executions of a system — essentially, a formal statement about what the system should do. Properties serve as the bridge between human-readable specifications and machine-verifiable correctness guarantees.*

### Property 1: RoutingKeyResolver 输出格式与前缀唯一性

*For any* valid `(chatType, senderId, chatId, threadId)` input combination, `RoutingKeyResolver.Resolve` SHALL produce a routing_key that:
1. 以 `p2p:`、`group:`、`thread:` 三种前缀之一开头
2. 三种前缀互不重叠（同一输入只产生一种前缀）
3. 格式符合 `{type}:{id}` 规范（冒号后非空）

**Validates: Requirements 3.13, 3.15, 18.5**

### Property 2: SessionManager JSONL round-trip

*For any* valid `MessageEntry`（任意 role、content、ts、feishuMsgId 组合），将其序列化为 JSONL 行再反序列化，应得到与原始对象等价的 `MessageEntry`。

**Validates: Requirements 7.10, 18.5**

### Property 3: SkillLoader frontmatter 解析幂等性

*For any* 合法的 SKILL.md frontmatter 内容，对同一内容调用 `SkillLoader.ParseFrontmatter` 两次，应产生等价的 `SkillMetadata` 对象（name、description、type、version 字段相同）。

**Validates: Requirements 9.5, 18.5**

### Property 4: FeishuWebSocketClient 帧路由完备性

*For any* 合法的 WebSocket 帧（type ∈ {1, 2, 3}），`FeishuWebSocketClient` 的帧分发器应将其路由到且仅路由到对应的处理器（type=1→Pong、type=2→OnEvent、type=3→OnConnAck），不丢帧、不重复路由。

**Validates: Requirements 3.3, 3.4, 3.5, 18.5**

### Property 5: SessionManager index.json 与 JSONL 文件一致性

*For any* `GetOrCreateAsync` 调用序列（任意 routing_key 组合），执行后 `index.json` 中每个 `active_session_id` 所对应的 JSONL 文件必须存在于磁盘上（不变量：index 不指向不存在的文件）。

**Validates: Requirements 7.3, 7.4, 16.4**

### Property 6: TestApiServer 空输入拒绝

*For any* `TestRequest`，若 `routing_key` 为空字符串或 `content` 为空字符串，`TestApiServer` 应返回 HTTP 400，且响应体不包含任何凭证字段。

**Validates: Requirements 13.6, 15.5**

## Error Handling

### 飞书 WebSocket 重连策略

```
重连延迟序列: [1s, 5s, 30s]（与 Python 版一致）
超出序列后: 固定 30s 间隔
每次重连前: 重新执行三步握手（GetToken → GetEndpoint → Connect）
Token 刷新: TTL 2h，提前 5min 刷新，避免重连时 token 过期
```

### FeishuSender 重试策略

```
最大重试次数: 3
退避序列: 1s → 2s → 4s（指数退避）
触发条件: HTTP 5xx 或网络超时
幂等控制: 每次请求携带 UUID idempotency key
全部失败: 记录结构化错误日志（routing_key, session_type, error_code），向上抛出异常
```

### Runner 异常处理

```
Agent 抛出异常:
  1. 记录 ILogger.LogError（含 routing_key、session_id）
  2. 通过 ISenderProtocol 发送降级错误消息给用户
  3. 丢弃当前 Agent 实例，下次请求重建
UpdateCardAsync 失败:
  降级为 SendAsync（保证用户收到回复）
Worker 空闲超时 (300s):
  取消 Task，从 _channels/_workers 字典移除，释放内存
```

### SessionManager 异常处理

```
index.json 读取失败: 返回空 dict，重新初始化
JSONL 写入失败: 向上抛出，由 Runner 捕获并记录
write-then-rename 失败: 临时文件残留，下次启动时清理 .tmp 文件
```

### CronService 异常处理

```
tasks.json 解析失败: 记录错误，保留上次成功加载的 jobs 配置
Job 触发失败: 记录错误，更新 job.state.last_status = "error"，不影响其他 jobs
FileSystemWatcher 事件风暴: 防抖处理，5s 内多次变更只触发一次重载
```

### CleanupService 异常处理

```
并发 sweep: SemaphoreSlim(1,1) 跳过，记录 warning
文件删除失败: 记录 warning，继续处理其他文件（不中断整体 sweep）
凭证写入失败: 记录 fatal，阻止服务启动（凭证不可用则 Skill 无法工作）
```

## Testing Strategy

### 测试框架选型

| 框架 | 用途 |
|------|------|
| xUnit 2.x | 主测试框架 |
| Moq 4.x | Mock 外部依赖（HttpClient、ILogger 等） |
| Coverlet 6.x | 覆盖率收集，目标 ≥ 80% |
| FsCheck（推荐）或 CsCheck | 属性测试（PBT）库 |

### 属性测试配置

每个属性测试最少运行 100 次迭代。测试标注格式：

```csharp
// Feature: xiaopaw-dotnet10, Property 1: RoutingKeyResolver 输出格式与前缀唯一性
[Property(MaxTest = 100)]
public Property RoutingKey_Format_And_Prefix_Uniqueness(...)
```

### 单元测试覆盖范围

**XiaoPaw.Feishu**
- `RoutingKeyResolver`：三种 chat_type、thread_id null/empty/非空边界
- `FeishuWebSocketClient`：token 刷新时机、Ping/Pong 帧、重连退避序列 [1s,5s,30s]、allowed_chats 白名单过滤
- `FeishuSender`：p2p/group/thread 三种路由、thread+空 rootId 降级、重试退避、UpdateCard

**XiaoPaw.Session**
- `SessionManager`：GetOrCreate 创建/复用、CreateNew 切换 active、UpdateVerbose、LoadHistory 截断、Append 写入、ClearAll
- JSONL round-trip 属性测试

**XiaoPaw.Host**
- `Runner`：Slash Commands 全覆盖（/new /verbose on/off /verbose /status /help 及未知命令透传）、附件下载路径、UpdateCard 失败降级、Worker 空闲超时

**XiaoPaw.Skills**
- `SkillLoader`：frontmatter 解析幂等性属性测试、无效 frontmatter 跳过、progressive disclosure

**XiaoPaw.Api**
- `TestApiServer`：空 routing_key 返回 400、空 content 返回 400、正常请求返回 reply
- `CaptureSender`：并发写入安全性

### 集成测试覆盖范围

```csharp
[Trait("Category", "Integration")]
public class EndToEndTests
{
    // 使用 TestApiServer + CaptureSender（不连接真实飞书/LLM）
    // 发送消息 → 验证非空回复
    // SessionManager 真实文件系统（临时目录）
    // CleanupService sweep 真实文件删除
}
```

### 覆盖率门禁

```xml
<!-- Directory.Packages.props 或 CI 配置 -->
<CoverletThreshold>80</CoverletThreshold>
```

运行命令：
```bash
dotnet test --collect:"XPlat Code Coverage" -- DataCollectionRunSettings.DataCollectors.DataCollector.Configuration.Threshold=80
```
