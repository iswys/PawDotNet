# Requirements Document

## Introduction

XiaoPaw .NET 10 版本是对现有 Python 3.12 + CrewAI 实现的功能对等移植，目标是在同一工作区下新建 `dotnet/` 目录，使用 C# 14 + .NET 10 LTS（2025-11 GA，支持至 2028-11）技术栈实现完整的飞书本地工作助手。两个版本完全独立，各自拥有独立的 Skills 目录（`dotnet/skills/`）和运行时数据目录（`dotnet/data/`），互不干扰。

`dotnet/skills/` 的初始内容从 `xiaopaw/skills/` 完整复制，后续各自独立演进。`dotnet/data/` 为全新空目录，运行时自动初始化。

核心业务流程与 Python 版保持一致：飞书 WebSocket 长连接接收消息 → Runner 串行队列调度 → Agent 推理 + MCP Skill 调用 → 飞书卡片回复。

飞书 WebSocket 接入采用**自实现方式**（方式一），使用 `System.Net.WebSockets.ClientWebSocket`，无需公网 IP，无需 lark-oapi 依赖，约 300 行 C# 代码实现完整协议栈。

## Glossary

- **System**：XiaoPaw .NET 10 整体系统
- **FeishuWebSocketClient**：自实现的飞书 WebSocket 长连接客户端（`XiaoPaw.Feishu`），使用 `System.Net.WebSockets.ClientWebSocket`，无需 lark-oapi
- **FeishuTokenProvider**：飞书 tenant_access_token 获取与自动刷新组件（有效期 2 小时，提前 5 分钟刷新）
- **FeishuFrame**：飞书 WebSocket 协议帧，包含 `type` 字段（1=Ping、2=Event、3=ConnAck）
- **FeishuSender**：飞书消息发送器，负责发送文本、交互卡片及更新卡片
- **FeishuDownloader**：飞书附件下载器，将文件保存至沙盒 session 目录
- **RoutingKeyResolver**：routing_key 解析纯函数，将飞书会话类型映射为 `{type}:{id}` 格式
- **InboundMessage**：框架内流转的标准化消息对象（`XiaoPaw.Core`）
- **Attachment**：飞书附件元信息（`XiaoPaw.Core`）
- **ISenderProtocol**：FeishuSender 与 CaptureSender 共同实现的接口（`XiaoPaw.Core`）
- **Runner**：执行引擎，per-routing_key Channel 串行队列 + Slash 命令 + Agent 调度（`XiaoPaw.Host`）
- **MainAgentFactory**：主 Agent 工厂，每次请求重建 Agent 实例（`XiaoPaw.Agents`）
- **SkillAgentFactory**：Skill Sub-Agent 工厂，每次 Skill 调用重建实例（`XiaoPaw.Agents`）
- **SessionManager**：会话管理器，index.json + JSONL 持久化（`XiaoPaw.Session`）
- **SessionEntry**：会话元数据（id、created_at、verbose、message_count）
- **MessageEntry**：单条对话历史记录（role、content、ts、feishu_msg_id）
- **CronService**：定时任务服务，Quartz.NET 调度 + FileSystemWatcher 热重载（`XiaoPaw.Cron`）
- **CronJob**：定时任务配置模型（id、name、enabled、schedule、payload）
- **CleanupService**：存储清理服务，负责过期文件清理与凭证写入（`XiaoPaw.Cleanup`）
- **SkillLoader**：SKILL.md 解析器，动态加载 Skill 元数据并触发 MCP 调用（`XiaoPaw.Skills`）
- **McpClient**：MCP C# SDK v1.0 客户端（`modelcontextprotocol/csharp-sdk`），连接 AIO-Sandbox HTTP 端点
- **DashScopeClient**：自定义 `IChatClient` 适配器，对接阿里云通义千问 Qwen3-max DashScope 兼容 OpenAI API（`XiaoPaw.Agents`）
- **MicrosoftAgentFramework**：Microsoft Agent Framework 1.0（合并 Semantic Kernel + AutoGen），NuGet 包 `Microsoft.Agents.Core` + `Microsoft.Agents.AI`
- **TestApiServer**：仅 debug 模式启用的 ASP.NET Core Minimal API 测试服务器（`XiaoPaw.Api`）
- **CaptureSender**：测试用 ISenderProtocol 实现，捕获 Bot 回复（`XiaoPaw.Api`）
- **ObservabilityService**：prometheus-net 指标 + Microsoft.Extensions.Logging JSON 结构化日志（`XiaoPaw.Observability`）
- **routing_key**：会话路由键，格式为 `{type}:{id}`，如 `p2p:ou_xxx`、`group:oc_xxx`、`thread:oc_xxx:ot_xxx`
- **session_id**：会话唯一标识，格式为 `s-{uuid12}`
- **SKILL.md**：Skill 元数据描述文件，包含 frontmatter（name/description/type/version）和执行指令
- **单聊（p2p）**：飞书一对一私聊，`chat_type == "p2p"`，routing_key 格式为 `p2p:{sender_open_id}`，发送时 `receive_id_type=open_id`
- **群聊（group）**：飞书普通群组，`chat_type == "group"` 且无 `thread_id`，routing_key 格式为 `group:{chat_id}`，发送时 `receive_id_type=chat_id`
- **话题群（thread）**：飞书话题群或消息串，`chat_type == "group"` 且存在 `thread_id`，routing_key 格式为 `thread:{chat_id}:{thread_id}`，回复时使用 `POST /im/v1/messages/{root_id}/reply` + `reply_in_thread=true`

## Python → .NET 模块映射表

| Python 模块 | .NET 项目 | .NET 类型 | 说明 |
|---|---|---|---|
| `xiaopaw/models.py` | `XiaoPaw.Core` | `InboundMessage`, `Attachment`, `ISenderProtocol` | 核心数据模型与接口 |
| `xiaopaw/feishu/listener.py` | `XiaoPaw.Feishu` | `FeishuWebSocketClient` | 自实现 WebSocket 协议，替换 lark-oapi |
| `xiaopaw/feishu/sender.py` | `XiaoPaw.Feishu` | `FeishuSender` | 飞书消息发送，含指数退避重试 |
| `xiaopaw/feishu/downloader.py` | `XiaoPaw.Feishu` | `FeishuDownloader` | 附件下载到 session uploads/ |
| `xiaopaw/feishu/session_key.py` | `XiaoPaw.Feishu` | `RoutingKeyResolver` | 纯函数，routing_key 解析 |
| `xiaopaw/agents/main_crew.py` | `XiaoPaw.Agents` | `MainAgentFactory` | 每次请求重建，防状态污染 |
| `xiaopaw/agents/skill_crew.py` | `XiaoPaw.Agents` | `SkillAgentFactory` | 每次 Skill 调用重建 |
| `xiaopaw/llm/aliyun_llm.py` | `XiaoPaw.Agents` | `DashScopeClient` | IChatClient 适配通义千问 |
| `xiaopaw/session/manager.py` | `XiaoPaw.Session` | `SessionManager` | index.json + JSONL 持久化 |
| `xiaopaw/cron/service.py` | `XiaoPaw.Cron` | `CronService` | Quartz.NET + FileSystemWatcher |
| `xiaopaw/cleanup/service.py` | `XiaoPaw.Cleanup` | `CleanupService` | 过期文件清理 + 凭证写入 |
| `xiaopaw/api/test_server.py` | `XiaoPaw.Api` | `TestApiServer` | ASP.NET Core Minimal API，仅 debug |
| `xiaopaw/api/capture_sender.py` | `XiaoPaw.Api` | `CaptureSender` | 测试用 ISenderProtocol |
| `xiaopaw/observability/` | `XiaoPaw.Observability` | `ObservabilityService` | prometheus-net + ILogger JSON |
| `xiaopaw/main.py` | `XiaoPaw.Host` | `IHostedService` 组装 | Generic Host 启动编排 |
| `xiaopaw/skills/` | `XiaoPaw.Skills` | `SkillLoader`, `McpClient` | SKILL.md 解析 + MCP 调用（扫描 `dotnet/skills/`） |
| `xiaopaw/runner.py` | `XiaoPaw.Host` | `Runner` | Channel 串行队列 + Slash 命令 |

## Requirements

### Requirement 1：项目结构与解决方案组织

**User Story:** As a developer, I want a well-organized .NET 10 solution structure with fully independent skills and data directories, so that the .NET version can evolve independently from the Python version without any shared runtime state.

#### Acceptance Criteria

1. THE System SHALL create a `dotnet/` directory at the workspace root, parallel to the existing `xiaopaw/` directory, with the following top-level layout:
   ```
   dotnet/
   ├── XiaoPaw.sln
   ├── Directory.Packages.props
   ├── src/
   ├── tests/
   ├── skills/          ← 从 xiaopaw/skills/ 完整复制，后续独立演进
   └── data/            ← 全新空目录，运行时自动初始化
   ```
2. THE System SHALL organize source projects under `dotnet/src/` with projects: `XiaoPaw.Core`, `XiaoPaw.Feishu`, `XiaoPaw.Agents`, `XiaoPaw.Session`, `XiaoPaw.Cron`, `XiaoPaw.Cleanup`, `XiaoPaw.Observability`, `XiaoPaw.Api`, `XiaoPaw.Skills`, `XiaoPaw.Host`.
3. THE System SHALL organize test projects under `dotnet/tests/` with projects: `XiaoPaw.Unit.Tests` and `XiaoPaw.Integration.Tests`.
4. THE System SHALL copy the entire `xiaopaw/skills/` directory tree to `dotnet/skills/` as the initial state, preserving all subdirectories (`baidu_search/`, `docx/`, `feishu_ops/`, `history_reader/`, `pdf/`, `pptx/`, `scheduler_mgr/`, `web_browse/`, `xlsx/`) and all files (`SKILL.md`, `scripts/`, `load_skills.yaml`, etc.).
5. THE System SHALL create the `dotnet/data/` directory with the following empty subdirectory structure (mirroring the Python `data/` layout):
   ```
   dotnet/data/
   ├── sessions/
   ├── traces/
   ├── cron/
   ├── logs/
   └── workspace/
       ├── .config/
       └── sessions/
   ```
6. THE System SHALL target `net10.0` and use C# 14 language version in all project files.
7. THE System SHALL use `<Nullable>enable</Nullable>` and `<ImplicitUsings>enable</ImplicitUsings>` in all project files.
8. THE System SHALL NOT modify or delete any files under `xiaopaw/`, `tests/`, or any existing Python project files.
9. THE System SHALL add `dotnet/data/` to `.gitignore` (runtime data, not committed), and add `dotnet/data/workspace/.config/` with a `.gitkeep` placeholder.
10. THE System SHALL declare the following NuGet package references with pinned major versions in `Directory.Packages.props`:
    - `Microsoft.Agents.Core` 1.0.*、`Microsoft.Agents.AI` 1.0.*
    - `Microsoft.Extensions.AI` 9.*
    - `ModelContextProtocol` 1.0.*（官方 MCP C# SDK v1.0，2026-03 GA）
    - `Quartz` 3.15.*、`Quartz.Extensions.Hosting` 3.15.*
    - `prometheus-net.AspNetCore` 8.*
    - `FluentValidation` 11.*
    - `NetEscapades.Configuration.Yaml` 3.*
    - `xunit` 2.*、`Moq` 4.*、`coverlet.collector` 6.*

---

### Requirement 2：核心数据模型（XiaoPaw.Core）

**User Story:** As a developer, I want strongly-typed core data models in .NET, so that all modules share a consistent message contract equivalent to the Python `models.py`.

#### Acceptance Criteria

1. THE System SHALL define an immutable `record Attachment(string MsgType, string FileKey, string FileName)` in `XiaoPaw.Core`.
2. THE System SHALL define a `record InboundMessage` with properties: `RoutingKey`, `Content`, `MsgId`, `RootId`, `SenderId`, `Ts` (long, milliseconds), `IsCron` (bool, default false), `Attachment?` in `XiaoPaw.Core`.
3. THE System SHALL define an `ISenderProtocol` interface in `XiaoPaw.Core` with methods: `SendAsync`, `SendThinkingAsync`, `UpdateCardAsync`, `SendTextAsync`, all returning `Task` or `Task<string?>`.
4. THE System SHALL define `SessionEntry` with properties: `Id`, `CreatedAt`, `Verbose` (bool), `MessageCount` (int) in `XiaoPaw.Core`.
5. THE System SHALL define `MessageEntry` with properties: `Role`, `Content`, `Ts` (long), `FeishuMsgId` in `XiaoPaw.Core`.
6. THE System SHALL define `CronJob`, `CronSchedule`, `CronPayload` models in `XiaoPaw.Core` equivalent to the Python `cron/models.py`.
7. WHEN a `CronSchedule` is deserialized from JSON, THE System SHALL support `kind` values: `"once"`, `"interval"`, `"cron"`.

---

### Requirement 3：飞书 WebSocket 客户端（XiaoPaw.Feishu — FeishuWebSocketClient）

**User Story:** As a developer, I want a self-implemented Feishu WebSocket client that supports p2p, group, and thread chat types, so that the system can receive events from all three Feishu session types without a public IP and without depending on lark-oapi.

#### Acceptance Criteria

1. THE FeishuWebSocketClient SHALL implement the following three-step connection protocol:
   - Step 1：调用 `POST /open-apis/v1/auth/tenant_access_token/internal` 获取 `tenant_access_token`
   - Step 2：调用 `POST /open-apis/v1/connections/endpoint`（携带 Bearer token）获取 WebSocket URL
   - Step 3：调用 `ClientWebSocket.ConnectAsync(wsUrl)` 建立长连接
2. THE FeishuTokenProvider SHALL automatically refresh `tenant_access_token` before expiry (token TTL is 2 hours; refresh SHALL be triggered at least 5 minutes before expiry).
3. WHEN a WebSocket frame is received with `type == 1` (Ping), THE FeishuWebSocketClient SHALL immediately respond with a Pong frame of the same structure.
4. WHEN a WebSocket frame is received with `type == 2` (Event), THE FeishuWebSocketClient SHALL parse the `data` field as a Feishu event payload and dispatch to the appropriate handler.
5. WHEN a WebSocket frame is received with `type == 3` (ConnAck), THE FeishuWebSocketClient SHALL log the connection confirmation and mark the connection as ready.
6. WHEN an `im.message.receive_v1` event is received, THE FeishuWebSocketClient SHALL parse the JSON payload and invoke the registered `OnMessageAsync` callback with an `InboundMessage`.
7. WHEN an `im.chat.member.bot.added_v1` event is received, THE FeishuWebSocketClient SHALL invoke the registered `OnBotAddedAsync` callback with `chat_id` and group name.
8. WHEN the WebSocket connection is dropped, THE FeishuWebSocketClient SHALL automatically reconnect with exponential backoff using delays `[1s, 5s, 30s]` (matching the Python `run_forever` retry pattern).
9. WHEN a message of type `text` is received, THE FeishuWebSocketClient SHALL extract the plain text from the `content` JSON field.
10. WHEN a message of type `post` is received, THE FeishuWebSocketClient SHALL extract text from all `tag == "text"` elements across all paragraphs, prepending the `zh_cn` title if present (falling back to root object if `zh_cn` is absent).
11. WHEN a message of type `image` or `file` is received, THE FeishuWebSocketClient SHALL populate the `Attachment` field of `InboundMessage` with `MsgType`, `FileKey`, and `FileName`.
12. WHERE an `allowed_chats` whitelist is configured, THE FeishuWebSocketClient SHALL discard events from chat IDs not in the whitelist, except for `p2p` messages which SHALL always be allowed.
13. THE RoutingKeyResolver SHALL be a pure static function that resolves routing_key according to the following rules:
    - WHEN `chat_type == "p2p"`, SHALL return `p2p:{sender_open_id}`
    - WHEN `chat_type == "group"` AND `thread_id` is null or empty, SHALL return `group:{chat_id}`
    - WHEN `chat_type == "group"` AND `thread_id` is non-empty, SHALL return `thread:{chat_id}:{thread_id}`
14. THE FeishuWebSocketClient SHALL extract `thread_id` from `event.message.thread_id` in the event payload; if the field is absent or null, it SHALL be treated as empty.
15. FOR ALL valid `(chat_type, sender_id, chat_id, thread_id)` input combinations, THE RoutingKeyResolver SHALL produce a routing_key that uniquely identifies the conversation scope.

---

### Requirement 4：飞书消息发送（XiaoPaw.Feishu — FeishuSender）

**User Story:** As a developer, I want a FeishuSender that implements ISenderProtocol and correctly handles all three Feishu session types (p2p, group, thread), so that the Runner can send text messages and interactive cards to the right target in every session context.

#### Acceptance Criteria

1. THE FeishuSender SHALL implement `ISenderProtocol` and send messages via Feishu REST API using `HttpClient`.
2. WHEN `SendAsync` is called with a `p2p:` routing_key, THE FeishuSender SHALL call `POST /im/v1/messages` with `receive_id_type=open_id` and `receive_id={open_id}`.
3. WHEN `SendAsync` is called with a `group:` routing_key, THE FeishuSender SHALL call `POST /im/v1/messages` with `receive_id_type=chat_id` and `receive_id={chat_id}`.
4. WHEN `SendAsync` is called with a `thread:` routing_key and a non-empty `root_id`, THE FeishuSender SHALL call `POST /im/v1/messages/{root_id}/reply` with `reply_in_thread=true`; IF `root_id` is empty, THE FeishuSender SHALL fall back to `POST /im/v1/messages` with `receive_id_type=chat_id`.
5. WHEN `SendThinkingAsync` is called:
   - FOR `p2p:` routing_key：SHALL call `POST /im/v1/messages` with `receive_id_type=open_id`, send a loading interactive card, and return the `card_msg_id`
   - FOR `group:` routing_key：SHALL call `POST /im/v1/messages` with `receive_id_type=chat_id`, send a loading interactive card, and return the `card_msg_id`
   - FOR `thread:` routing_key：SHALL call `POST /im/v1/messages/{root_id}/reply` with `reply_in_thread=true`, send a loading interactive card, and return the `card_msg_id`
6. WHEN `UpdateCardAsync` is called with a `card_msg_id` and reply content, THE FeishuSender SHALL call `PATCH /im/v1/messages/{card_msg_id}` to replace the loading card; this API is session-type agnostic (card_msg_id is sufficient).
7. WHEN a Feishu API call fails with a transient error (HTTP 5xx or network timeout), THE FeishuSender SHALL retry up to 3 times with exponential backoff (1s, 2s, 4s).
8. WHEN a message is sent, THE FeishuSender SHALL include a UUID idempotency key to prevent duplicate delivery on retry.
9. IF all 3 retry attempts fail, THEN THE FeishuSender SHALL log the error with structured fields (routing_key, session_type, error_code) and throw the exception to the caller.

---

### Requirement 5：飞书附件下载（XiaoPaw.Feishu — FeishuDownloader）

**User Story:** As a developer, I want a FeishuDownloader that saves attachments to the session sandbox directory, so that agents can process user-uploaded files.

#### Acceptance Criteria

1. WHEN `DownloadAsync` is called with a `msg_id`, `Attachment`, and `session_id`, THE FeishuDownloader SHALL call `GET /im/v1/messages/{msg_id}/resources/{file_key}?type={image|file}` and save the file to `dotnet/data/workspace/sessions/{session_id}/uploads/{file_name}`.
2. WHEN the download succeeds, THE FeishuDownloader SHALL return the local file path as a string.
3. IF the download fails after retries, THEN THE FeishuDownloader SHALL log the error and return `null`.
4. THE FeishuDownloader SHALL create the target directory if it does not exist before writing the file.

---

### Requirement 6：执行引擎（XiaoPaw.Host — Runner）

**User Story:** As a developer, I want a Runner that processes messages serially per routing_key using System.Threading.Channels, so that conversations are isolated and ordered correctly.

#### Acceptance Criteria

1. THE Runner SHALL maintain a `Dictionary<string, Channel<InboundMessage>>` keyed by routing_key, creating a new channel and worker `Task` on first message for each key.
2. THE Runner SHALL protect the channel/worker dictionary with a `SemaphoreSlim(1,1)` lock (`_dispatch_lock`) to prevent race conditions when creating or removing workers.
3. WHEN `DispatchAsync` is called, THE Runner SHALL enqueue the `InboundMessage` to the corresponding routing_key channel.
4. WHILE a worker is processing messages for a routing_key, THE Runner SHALL process messages for that routing_key strictly serially (one at a time).
5. WHEN a worker channel has been idle for 300 seconds, THE Runner SHALL cancel and remove the worker and channel to free resources.
6. WHEN a message content starts with `/`, THE Runner SHALL intercept it as a Slash Command and handle it without invoking the Agent.
7. THE Runner SHALL support Slash Commands: `/new` (create new session), `/verbose on|off` (toggle verbose mode), `/verbose` (query verbose status), `/status` (show session info), `/help` (show help text).
8. WHEN `/new` is executed, THE Runner SHALL call `SessionManager.CreateNewSessionAsync` and reply with the new session ID.
9. WHEN a non-slash message is received, THE Runner SHALL call `SessionManager.GetOrCreateAsync`, load history, call `SendThinkingAsync` (passing `routing_key` and `root_id` from `InboundMessage`), invoke the agent function, append to session history, then update the card.
10. WHEN the routing_key prefix is `thread:`, THE Runner SHALL pass `InboundMessage.RootId` as the `root_id` argument to `SendThinkingAsync` and `SendAsync` to ensure replies stay within the thread.
10. WHEN an `Attachment` is present in the `InboundMessage` and a `FeishuDownloader` is configured, THE Runner SHALL download the attachment before invoking the agent, constructing a sandbox path message.
11. IF the agent function throws an exception, THEN THE Runner SHALL log the error and send a fallback error message to the user via `ISenderProtocol`.
12. IF `UpdateCardAsync` fails, THEN THE Runner SHALL fall back to calling `SendAsync` with the reply content.
13. WHEN `ShutdownAsync` is called, THE Runner SHALL cancel all active workers and log a warning for any unprocessed messages remaining in channels.

---

### Requirement 7：会话管理（XiaoPaw.Session — SessionManager）

**User Story:** As a developer, I want a SessionManager that persists conversation history using index.json and JSONL files, so that agents have access to conversation context across messages.

#### Acceptance Criteria

1. THE SessionManager SHALL store session metadata in `dotnet/data/sessions/index.json` as a JSON object mapping routing_key to `SessionEntry`.
2. THE SessionManager SHALL store conversation history in `dotnet/data/sessions/{session_id}.jsonl` as newline-delimited JSON, with a meta line followed by message lines.
3. WHEN `GetOrCreateAsync` is called with a routing_key that has no existing session, THE SessionManager SHALL create a new `SessionEntry` with a unique `s-{uuid12}` session_id and persist it atomically.
4. WHEN `index.json` is written, THE SessionManager SHALL use write-then-rename (write to a temp file, then `File.Move` with overwrite) to ensure atomicity.
5. WHEN `AppendAsync` is called, THE SessionManager SHALL append a `MessageEntry` to the JSONL file and call `Flush` + `fsync` equivalent (`FileStream.FlushAsync` with `flushToDisk: true`) to ensure durability.
6. WHEN `LoadHistoryAsync` is called, THE SessionManager SHALL read and parse all message lines from the JSONL file, returning them as `IReadOnlyList<MessageEntry>`.
7. THE SessionManager SHALL protect `index.json` writes with a `SemaphoreSlim(1,1)` lock and protect per-session JSONL writes with per-session `SemaphoreSlim(1,1)` locks.
8. WHEN `CreateNewSessionAsync` is called, THE SessionManager SHALL create a new session entry for the routing_key, replacing the previous active session mapping.
9. WHEN `UpdateVerboseAsync` is called, THE SessionManager SHALL update the `Verbose` flag in the active session entry and persist the change atomically.
10. FOR ALL valid session_id values, THE SessionManager SHALL produce JSONL files where parsing then re-serializing each line produces an equivalent object (round-trip property).

---

### Requirement 8：Agent 工厂（XiaoPaw.Agents — MainAgentFactory & SkillAgentFactory）

**User Story:** As a developer, I want Agent factories that rebuild agent instances on every request using Microsoft Agent Framework 1.0, so that no state leaks between conversations.

#### Acceptance Criteria

1. THE MainAgentFactory SHALL create a new agent instance on every call to `BuildAgentFnAsync`, using **Microsoft Agent Framework 1.0**（NuGet: `Microsoft.Agents.Core` + `Microsoft.Agents.AI`）with `DashScopeClient` as the `IChatClient`.
2. THE MainAgentFactory SHALL load agent persona (role, goal, backstory) from `agents/config/agents.yaml` at startup, not hardcoded in C#, mirroring the Python `agents/config/agents.yaml` structure.
3. THE MainAgentFactory SHALL inject `SkillLoaderTool` as the sole capability extension tool for the main agent; `IntermediateTool` MAY be injected for observability only.
4. THE SkillAgentFactory SHALL create a new sub-agent instance on every call to `BuildSkillAgentAsync`, with the MCP client configured for the specific skill.
5. WHEN the agent function is invoked, THE MainAgentFactory SHALL pass `user_message`, `history` (as `IReadOnlyList<ChatMessage>`), `session_id`, `routing_key`, and `verbose` flag to the agent.
6. THE DashScopeClient SHALL implement `IChatClient` from `Microsoft.Extensions.AI` and call the DashScope-compatible OpenAI API endpoint (`https://dashscope.aliyuncs.com/compatible-mode/v1`) for model `qwen3-max`.
7. WHEN `verbose` is false, THE MainAgentFactory SHALL suppress intermediate reasoning steps from the reply sent to the user.
8. THE MainAgentFactory SHALL NOT include any credential values (API keys, secrets) in agent task descriptions, history, or inputs. (NON-NEGOTIABLE)

---

### Requirement 9：Skills 加载与 MCP 调用（XiaoPaw.Skills — SkillLoader & McpClient）

**User Story:** As a developer, I want a SkillLoader that parses SKILL.md files and invokes skills via MCP C# SDK, so that agents can dynamically discover and use skills without framework changes.

#### Acceptance Criteria

1. THE SkillLoader SHALL scan the `dotnet/skills/` directory (independent copy, initialized from `xiaopaw/skills/`) and parse each `SKILL.md` file's YAML frontmatter to extract `name`, `description`, `type`, and `version`.
2. WHEN a skill is invoked, THE SkillLoader SHALL use **MCP C# SDK v1.0**（NuGet: `ModelContextProtocol`，2026-03 GA，支持 MCP 规范 2025-11-25）to call the AIO-Sandbox MCP endpoint at `http://localhost:8022/mcp`.
3. THE SkillLoader SHALL support progressive disclosure: first return a list of available skills, then accept a skill name and task description to execute.
4. WHEN a `SKILL.md` file has invalid or missing frontmatter, THE SkillLoader SHALL log a warning and skip that skill without crashing.
5. FOR ALL valid SKILL.md files, THE SkillLoader SHALL produce a `SkillMetadata` object where parsing the frontmatter twice produces an equivalent result (idempotence property).
6. THE McpClient SHALL reuse a single `HttpClient` instance per MCP session via `IHttpClientFactory` and NOT create a new `HttpClient` per request.

---

### Requirement 10：定时任务（XiaoPaw.Cron — CronService）

**User Story:** As a developer, I want a CronService using Quartz.NET that hot-reloads task configuration, so that users can add or modify scheduled tasks without restarting the service.

#### Acceptance Criteria

1. THE CronService SHALL use Quartz.NET 3.x to schedule and execute `CronJob` entries loaded from `dotnet/data/cron/tasks.json`.
2. WHEN `dotnet/data/cron/tasks.json` is modified on disk, THE CronService SHALL detect the change via `FileSystemWatcher` and reload the job configuration within 5 seconds.
3. WHEN a `CronJob` with `kind == "cron"` fires, THE CronService SHALL parse the cron expression using Quartz.NET's cron syntax and dispatch a synthetic `InboundMessage` with `IsCron = true` to the Runner.
4. WHEN a `CronJob` with `kind == "once"` fires at the scheduled `at_ms` timestamp, THE CronService SHALL dispatch the message and, if `delete_after_run` is true, remove the job from `tasks.json`.
5. WHEN a `CronJob` with `kind == "interval"` fires, THE CronService SHALL dispatch the message every `every_ms` milliseconds.
6. WHEN `enabled` is false on a `CronJob`, THE CronService SHALL skip scheduling that job.
7. IF `tasks.json` is malformed JSON, THEN THE CronService SHALL log the parse error and retain the previously loaded job configuration.

---

### Requirement 11：存储清理（XiaoPaw.Cleanup — CleanupService）

**User Story:** As a developer, I want a CleanupService that enforces retention policies and writes credentials to the sandbox, so that disk usage is bounded and credentials are securely available to skill scripts.

#### Acceptance Criteria

1. THE CleanupService SHALL delete files under `dotnet/data/workspace/sessions/*/tmp/` older than 1 day during each sweep.
2. THE CleanupService SHALL delete files under `dotnet/data/workspace/sessions/*/uploads/` older than 7 days during each sweep.
3. THE CleanupService SHALL delete files under `dotnet/data/workspace/sessions/*/outputs/` older than 30 days during each sweep.
4. THE CleanupService SHALL delete directories under `dotnet/data/traces/` older than 30 days during each sweep.
5. THE CleanupService SHALL delete `dotnet/data/sessions/*.jsonl` files older than 365 days during each sweep.
6. WHEN the service starts, THE CleanupService SHALL write Feishu credentials to `dotnet/data/workspace/.config/feishu.json` and Baidu credentials to `dotnet/data/workspace/.config/baidu.json` with file permissions restricted to owner read/write only (Unix 0o600 equivalent; on Windows use FileSecurity ACL to restrict to current user only).
7. WHEN the service starts, THE CleanupService SHALL create all required workspace subdirectories if they do not exist.
8. WHEN `SweepAsync` is called while a previous sweep is still running, THE CleanupService SHALL skip the new sweep using a `SemaphoreSlim(1,1)` lock (`_lock`) and log a warning.
9. THE CleanupService SHALL execute file system operations on a background thread via `Task.Run` to avoid blocking the async event loop.

---

### Requirement 12：可观测性（XiaoPaw.Observability — ObservabilityService）

**User Story:** As a developer, I want structured logging and Prometheus metrics, so that the system's health and performance can be monitored in production.

#### Acceptance Criteria

1. THE ObservabilityService SHALL configure `Microsoft.Extensions.Logging` to output JSON-structured log lines to both console and a rolling file at `dotnet/data/logs/xiaopaw.log` (max 50MB per file, 5 files retained).
2. THE ObservabilityService SHALL expose a Prometheus metrics endpoint at `http://127.0.0.1:9100/metrics` using `prometheus-net`.
3. THE ObservabilityService SHALL define and update the following metrics: `runner_workers_active` (Gauge, by routing_key_type), `runner_queue_size` (Gauge, by routing_key_type), `feishu_events_total` (Counter, by event_type and chat_type), `inbound_messages_total` (Counter, by routing_key_type and has_attachment), `errors_total` (Counter, by component and error_type).
4. WHEN a log message is written, THE ObservabilityService SHALL ensure no credential values (app_secret, api_key) appear in the log output.
5. THE ObservabilityService SHALL use `ILogger<T>` injection throughout all modules; direct `Console.WriteLine` calls are prohibited.

---

### Requirement 13：测试 API 服务器（XiaoPaw.Api — TestApiServer）

**User Story:** As a developer, I want a TestApiServer that simulates Feishu messages synchronously, so that end-to-end behavior can be tested without a real Feishu connection.

#### Acceptance Criteria

1. WHERE `debug.enable_test_api` is true in configuration, THE TestApiServer SHALL start an ASP.NET Core 10 Minimal API server bound to `127.0.0.1:9090`.
2. THE TestApiServer SHALL expose `POST /api/test/message` that accepts a `TestRequest` (routing_key, content, sender_id), dispatches a synthetic `InboundMessage` to the Runner, waits for the `CaptureSender` to capture the reply, and returns a `TestResponse` (reply content).
3. THE TestApiServer SHALL expose `DELETE /api/test/sessions` that clears all session data from `SessionManager`.
4. THE CaptureSender SHALL implement `ISenderProtocol` and store sent messages in a `ConcurrentDictionary` keyed by routing_key for retrieval by the test endpoint.
5. WHEN `debug.enable_test_api` is false or absent, THE TestApiServer SHALL NOT start and SHALL NOT bind any port.
6. THE TestApiServer SHALL validate `TestRequest` using FluentValidation; IF `routing_key` is empty or `content` is empty, THEN THE TestApiServer SHALL return HTTP 400 with a validation error message.

---

### Requirement 14：Generic Host 启动编排（XiaoPaw.Host）

**User Story:** As a developer, I want a Generic Host that wires all services together and manages their lifecycle, so that the application starts and shuts down cleanly.

#### Acceptance Criteria

1. THE System SHALL use `Microsoft.Extensions.Hosting.Host.CreateDefaultBuilder()` to build the application host in `XiaoPaw.Host`.
2. THE System SHALL register all services (`FeishuWebSocketClient`, `Runner`, `SessionManager`, `CronService`, `CleanupService`, `ObservabilityService`, `TestApiServer`) as `IHostedService` implementations via dependency injection.
3. WHEN the host starts, THE System SHALL start services in dependency order: `ObservabilityService` → `CleanupService` → `SessionManager` → `Runner` → `CronService` → `FeishuWebSocketClient` → `TestApiServer` (if enabled).
4. WHEN a `SIGTERM` or `SIGINT` signal is received, THE System SHALL gracefully stop all services, allowing the Runner to finish processing in-flight messages before shutdown.
5. THE System SHALL load configuration from `dotnet/config.yaml`（从 `config.yaml.template` 复制并填写 .NET 版凭证，与 Python 版 `config.yaml` 完全独立）using `NetEscapades.Configuration.Yaml` as the `IConfigurationProvider`.
6. WHEN a required configuration value (e.g., `feishu.app_id`, `feishu.app_secret`) is missing at startup, THE System SHALL log a fatal error and exit with a non-zero exit code.

---

### Requirement 15：非功能需求 — 安全

**User Story:** As a security-conscious operator, I want strict credential isolation, so that API keys and secrets never appear in logs, LLM context, or test output.

#### Acceptance Criteria

1. THE System SHALL NEVER include `app_secret`, `api_key`, or any credential value in any log message, LLM prompt, agent task description, session history, or test assertion output. (NON-NEGOTIABLE)
2. THE CleanupService SHALL write credential files with owner-only read/write permissions; group and other permissions SHALL be cleared.
3. THE System SHALL load credentials exclusively from `config.yaml` or environment variables at startup; credentials SHALL NOT be hardcoded in source code or committed to version control.
4. THE TestApiServer SHALL bind exclusively to `127.0.0.1` and SHALL NOT accept connections from external network interfaces.
5. WHEN FluentValidation rejects a request, THE TestApiServer SHALL return an error response that does not echo back any credential-like fields from the request body.

---

### Requirement 16：非功能需求 — 性能与可靠性

**User Story:** As an operator, I want the .NET implementation to meet the same performance and reliability targets as the Python version, so that users experience consistent response times.

#### Acceptance Criteria

1. THE System SHALL process a Feishu message end-to-end (receive → agent reply → card update) within 30 seconds under normal operating conditions (excluding LLM inference time).
2. THE FeishuSender SHALL achieve a message delivery success rate of at least 99% under normal network conditions, using retry logic defined in Requirement 4.
3. THE Runner SHALL support at least 50 concurrent routing_key workers without degrading per-worker serial processing guarantees.
4. WHILE the system is running, THE SessionManager SHALL maintain `index.json` consistency such that no routing_key maps to a non-existent JSONL file.
5. THE System SHALL start up and be ready to receive Feishu events within 10 seconds on a standard development machine.

---

### Requirement 17：非功能需求 — 工厂模式防状态污染

**User Story:** As a developer, I want agent instances to be rebuilt on every request, so that no conversation state leaks between different users or sessions.

#### Acceptance Criteria

1. THE MainAgentFactory SHALL create a new agent object graph (agent + tools + LLM client binding) on every invocation of `BuildAgentFnAsync`; agent instances SHALL NOT be cached or reused across requests.
2. THE SkillAgentFactory SHALL create a new sub-agent instance on every invocation of `BuildSkillAgentAsync`; sub-agent instances SHALL NOT be cached or reused across skill calls.
3. WHEN two concurrent requests arrive for different routing_keys, THE System SHALL process them with completely independent agent instances sharing no mutable state.
4. IF an agent instance throws an unhandled exception, THEN THE Runner SHALL discard that instance and the next request SHALL receive a freshly constructed agent instance.

---

### Requirement 18：测试策略

**User Story:** As a developer, I want comprehensive unit and integration tests with ≥80% coverage, so that regressions are caught early and the implementation is verifiable.

#### Acceptance Criteria

1. THE System SHALL achieve ≥ 80% line coverage across all `src/` projects, measured by Coverlet and enforced in CI (matching the Python version's `fail_under = 80` policy).
2. THE XiaoPaw.Unit.Tests project SHALL mock all external dependencies (Feishu HTTP API, DashScope LLM API, MCP Sandbox, file system) using Moq; no real network calls SHALL be made in unit tests.
3. THE XiaoPaw.Integration.Tests project SHALL use real file system operations against a temporary directory and SHALL be tagged with `[Trait("Category", "Integration")]` to allow selective execution.
4. WHEN unit tests run, THE System SHALL ensure no credential values appear in test output, assertion messages, or captured log output.
5. THE XiaoPaw.Unit.Tests project SHALL include property-based tests (PBT) for:
   - `RoutingKeyResolver`：所有合法 `(chat_type, sender_id, chat_id, thread_id)` 组合均产生符合 `{type}:{id}` 格式的 routing_key，且三种前缀（`p2p:`、`group:`、`thread:`）互不重叠
   - `SessionManager` JSONL round-trip：序列化 → 反序列化 → 再序列化产生等价对象
   - `SkillLoader` SKILL.md frontmatter 幂等性：解析两次产生等价 `SkillMetadata`
   - `FeishuWebSocketClient` 帧解析：type=1/2/3 帧均能正确路由到对应处理器
6. THE XiaoPaw.Unit.Tests project SHALL include unit tests for all Slash Commands covering: `/new`, `/verbose on`, `/verbose off`, `/verbose` (query), `/status`, `/help`, and unknown commands (pass-through to agent).
7. THE XiaoPaw.Integration.Tests project SHALL include an end-to-end test using `TestApiServer` + `CaptureSender` that sends a message and verifies a non-empty reply is returned, without connecting to real Feishu or LLM services.
8. THE XiaoPaw.Unit.Tests project SHALL include unit tests for `FeishuWebSocketClient` covering: token refresh before expiry, Ping/Pong frame exchange, exponential backoff reconnect sequence `[1s, 5s, 30s]`, and `allowed_chats` whitelist filtering.
9. THE XiaoPaw.Unit.Tests project SHALL include unit tests for `FeishuSender` covering all three session types:
   - `p2p:` routing_key → `POST /im/v1/messages` with `receive_id_type=open_id`
   - `group:` routing_key → `POST /im/v1/messages` with `receive_id_type=chat_id`
   - `thread:` routing_key with non-empty `root_id` → `POST /im/v1/messages/{root_id}/reply` with `reply_in_thread=true`
   - `thread:` routing_key with empty `root_id` → fallback to `POST /im/v1/messages` with `receive_id_type=chat_id`
10. THE XiaoPaw.Unit.Tests project SHALL include unit tests for `RoutingKeyResolver` covering all three `chat_type` values (`p2p`, `group`, `thread`) and the boundary case where `thread_id` transitions from null/empty to non-empty.

