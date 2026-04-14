---
inclusion: always
---

# Structure Steering — XiaoPaw（小爪子）

## 项目目录结构

```text
xiaopaw/                         # 主包
├── main.py                      # 进程入口，启动所有服务
├── models.py                    # 核心数据模型（InboundMessage, Attachment, SenderProtocol）
├── runner.py                    # 执行引擎（per-routing_key 队列、Slash 命令、Agent 调度）
├── llm/
│   └── aliyun_llm.py            # AliyunLLM：CrewAI BaseLLM 适配器（通义千问）
├── feishu/
│   ├── listener.py              # WebSocket 事件 → InboundMessage
│   ├── sender.py                # 消息发送（interactive 卡片 + 纯文本），含重试
│   ├── downloader.py            # 附件下载到 session uploads/
│   └── session_key.py           # routing_key 解析（纯函数）
├── agents/
│   ├── main_crew.py             # 主 Crew 工厂（build_agent_fn）
│   ├── skill_crew.py            # Sub-Crew 工厂（build_skill_crew）
│   ├── models.py                # MainTaskOutput Pydantic 输出模型
│   └── config/
│       ├── agents.yaml          # Agent 人设（role/goal/backstory/max_iter）
│       └── tasks.yaml           # Task 配置（description/expected_output）
├── tools/
│   ├── skill_loader.py          # SkillLoaderTool（渐进式披露 + Sub-Crew 触发）
│   ├── add_image_tool_local.py  # 本地图片 → base64 data URL
│   ├── baidu_search_tool.py     # 百度千帆 web_search 封装
│   └── intermediate_tool.py    # 中间产物保存（可观测性）
├── session/
│   ├── manager.py               # SessionManager（index.json + JSONL 读写）
│   └── models.py                # SessionEntry, RoutingEntry, MessageEntry
├── cron/
│   ├── service.py               # CronService（asyncio timer + mtime 热重载）
│   └── models.py                # CronJob, CronSchedule, CronPayload, CronState
├── cleanup/
│   └── service.py               # CleanupService（sweep + 凭证写入 + workspace 初始化）
├── api/
│   ├── test_server.py           # TestAPI（aiohttp，仅 debug 模式）
│   ├── capture_sender.py        # CaptureSender（测试用，捕获 Bot 回复）
│   └── schemas.py               # TestRequest, TestResponse（Pydantic）
├── observability/
│   ├── logging_config.py        # 日志初始化（控制台 + JSON 行文件）
│   ├── metrics.py               # Prometheus 指标定义与 helper 函数
│   └── metrics_server.py        # /metrics aiohttp 服务
└── skills/                      # Skills 生态（每个 Skill 独立目录）
    ├── pdf/
    ├── docx/
    ├── pptx/
    ├── xlsx/
    ├── feishu_ops/
    ├── scheduler_mgr/
    ├── baidu_search/
    ├── web_browse/
    └── history_reader/

tests/
├── unit/                        # 单元测试（Mock 所有外部依赖）
└── integration/                 # 集成测试（按 marker 分级）

data/                            # 运行时数据（.gitignore，不提交）
├── sessions/
│   ├── index.json               # routing_key → session 映射
│   └── {sid}.jsonl              # 对话历史（meta 行 + message 行）
├── traces/
│   └── {sid}/{ts}_{msg_id}/     # meta.json + main.jsonl + skills/*.jsonl
├── cron/
│   └── tasks.json               # 定时任务配置
├── logs/
│   └── xiaopaw.log              # JSON 行日志（滚动 50MB×5）
└── workspace/
    ├── .config/
    │   ├── feishu.json          # 飞书凭证（0o600）
    │   └── baidu.json           # 百度 API Key（0o600）
    └── sessions/
        └── {sid}/
            ├── uploads/         # 用户上传文件（7天清理）
            ├── outputs/         # Skill 产出文件（30天清理）
            └── tmp/             # 临时文件（1天清理）
```

## Skill 目录结构规范

每个 Skill 必须包含：

```text
skills/{skill_name}/
├── SKILL.md          # 必须：frontmatter（name/description/type/version）+ 执行指令正文
└── scripts/          # 任务型 Skill 必须：可执行脚本
    └── *.py          # 每个操作一个脚本，输出 JSON 到 stdout，exit 0
```

SKILL.md frontmatter 规范：

```yaml
---
name: skill_name
description: 一句话描述 Skill 能力
type: task | reference
version: "1.0"
---
```

## 命名规范

| 类型 | 规范 | 示例 |
|------|------|------|
| Python 文件 | snake_case | `session_manager.py` |
| Python 类 | PascalCase | `SessionManager` |
| Python 函数/方法 | snake_case | `get_or_create()` |
| Python 常量 | UPPER_SNAKE_CASE | `_DEFAULT_SANDBOX_MCP_URL` |
| 私有属性/方法 | 单下划线前缀 | `_index_lock`, `_sync_sweep()` |
| Skill 目录 | snake_case | `baidu_search/`, `feishu_ops/` |
| routing_key | `{type}:{id}` | `p2p:ou_xxx`, `group:oc_xxx`, `thread:oc_xxx:ot_xxx` |
| session_id | `s-{uuid12}` | `s-a1b2c3d4e5f6` |

## 模块组织规则

- 每个子包有 `__init__.py`（可为空）
- 模块间依赖方向：`main.py` → 各服务模块 → `models.py`（禁止反向依赖）
- `runner.py` 依赖 `session/`、`feishu/`、`agents/`，但不依赖 `api/`
- `agents/` 不依赖 `feishu/`（通过 `SenderProtocol` 解耦）
- `tools/` 不依赖 `agents/`（工具是无状态的）
- 禁止循环依赖

## 外部服务接口清单

### 飞书消息接收
- 协议：WebSocket（lark-oapi `ws.Client`）
- 事件类型：`im.message.receive_v1`（消息）、`im.chat.member.bot.added_v1`（入群）
- 无需公网 IP

### 飞书消息发送
| 场景 | API | 说明 |
|------|-----|------|
| 单聊/群聊 | `POST /im/v1/messages` | `receive_id_type=open_id/chat_id` |
| 话题群 | `POST /im/v1/messages/{root_id}/reply` | `reply_in_thread=True` |
| 更新卡片 | `PATCH /im/v1/messages/{msg_id}` | 替换 Loading 卡片内容 |

### 飞书文件下载
- `GET /im/v1/messages/{msg_id}/resources/{file_key}?type=image|file`

### AIO-Sandbox MCP
- 端点：`http://localhost:8022/mcp`（docker-compose 映射 8022:8080）
- 协议：MCP over HTTP（CrewAI `MCPServerHTTP`）
- 挂载：`./data/workspace:/workspace`（读写）、`./xiaopaw/skills:/mnt/skills`（只读）

### TestAPI（仅 debug 模式）
- `POST http://127.0.0.1:9090/api/test/message` — 模拟飞书消息，同步返回 Bot 回复
- `DELETE http://127.0.0.1:9090/api/test/sessions` — 清空所有 session 数据

### Prometheus Metrics
- `GET http://127.0.0.1:9100/metrics` — Prometheus 格式指标

## 存储清理策略

| 路径 | 保留时长 |
|------|---------|
| `data/workspace/sessions/*/tmp/` | 1 天 |
| `data/workspace/sessions/*/uploads/` | 7 天 |
| `data/workspace/sessions/*/outputs/` | 30 天 |
| `data/traces/` | 30 天 |
| `data/sessions/*.jsonl` | 365 天 |
| `data/sessions/index.json` | 永久保留 |
| `data/cron/tasks.json` | 永久保留 |
| `data/workspace/.config/*.json` | 永久保留（随配置更新） |
