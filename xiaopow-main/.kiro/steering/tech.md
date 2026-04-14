---
inclusion: always
---

# Technology Steering — XiaoPaw（小爪子）

## 技术栈

| 层次 | 技术选型 |
|------|---------|
| 语言 | Python 3.12+，全异步（asyncio） |
| Agent 框架 | CrewAI（主 Crew + Sub-Crew 两层架构） |
| LLM | 阿里云通义千问 Qwen3-max（DashScope 兼容 API） |
| 飞书 SDK | lark-oapi（WebSocket 长连接 + REST API） |
| 沙盒执行 | AIO-Sandbox（Docker 容器，MCP 协议接入） |
| 定时任务 | croniter（cron 表达式解析）+ asyncio 精确 timer |
| 可观测性 | prometheus_client（Metrics）+ Python logging（JSON 行日志） |
| HTTP 服务 | aiohttp（TestAPI + Metrics Server） |
| 数据验证 | Pydantic v2 |
| 测试框架 | pytest + pytest-asyncio + pytest-cov |

## 核心数据结构

```mermaid
erDiagram
    InboundMessage {
        string routing_key
        string content
        string msg_id
        string root_id
        string sender_id
        int ts
        bool is_cron
        Attachment attachment
    }

    Attachment {
        string msg_type
        string file_key
        string file_name
    }

    SessionEntry {
        string id
        string created_at
        bool verbose
        int message_count
    }

    MessageEntry {
        string role
        string content
        int ts
        string feishu_msg_id
    }

    CronJob {
        string id
        string name
        bool enabled
        bool delete_after_run
        int created_at_ms
        int updated_at_ms
    }

    CronSchedule {
        string kind
        int at_ms
        int every_ms
        string expr
        string tz
    }

    CronPayload {
        string routing_key
        string message
    }

    InboundMessage ||--o| Attachment : "contains"
    SessionEntry ||--o{ MessageEntry : "has many"
    CronJob ||--|| CronSchedule : "has"
    CronJob ||--|| CronPayload : "has"
```

## 开发原则

### 异步优先
- 所有 I/O 操作使用 `async/await`
- 阻塞操作（文件清理等）通过 `loop.run_in_executor()` 在线程池执行
- 禁止在 async 函数中使用同步阻塞调用

### 工厂模式防状态污染
- CrewAI Agent/Crew 实例**每次请求重新构建**，禁止复用
- Sub-Crew 每次 Skill 调用构建新实例，确保上下文完全隔离

### 凭证安全（NON-NEGOTIABLE）
- 凭证绝不传入 LLM 上下文（不出现在 task description、inputs、history 中）
- 启动时写入沙盒 `.config/` 目录，文件权限 0o600
- Skill 脚本直接读文件，不经过 Agent

### 单工具原则
- 主 Agent 只有 `SkillLoaderTool` 一个能力扩展入口
- `IntermediateTool` 仅用于可观测性，不扩展领域能力

### YAML + Python 分离
- Agent 人设（role/goal/backstory）在 YAML 中定义
- 工具绑定、LLM 绑定、运行时参数在 Python 层注入
- 禁止在 YAML 中硬编码运行时路径或凭证

## 编码规范

- 文件编码：UTF-8
- 字符串：用户可见文本用中文，代码标识符用英文
- 类型注解：所有公开函数必须有类型注解
- 日志：使用 `logging.getLogger(__name__)`，禁止 `print()`
- 异常处理：捕获具体异常类型，记录 `exc_info=True`，不吞掉异常
- 原子写入：JSON 文件使用 write-then-rename 模式
- JSONL 追加：`flush() + fsync()` 确保持久化

## 并发控制规范

| 资源 | 保护方式 |
|------|---------|
| `index.json` | `asyncio.Lock`（`_index_lock`）+ write-then-rename |
| `{sid}.jsonl` | per-session `asyncio.Lock`（`_jsonl_locks`）|
| Runner 队列/Worker | `asyncio.Lock`（`_dispatch_lock`）|
| CleanupService.sweep | `asyncio.Lock`（`_lock`）|

## 测试策略

- **测试优先**：新功能先写测试，再实现
- **覆盖率要求**：`xiaopaw/` 包覆盖率 ≥ 80%（`pyproject.toml` 中 `fail_under = 80`）
- **单元测试**：`tests/unit/`，Mock 所有外部依赖（飞书 SDK、LLM、Sandbox）
- **集成测试**：`tests/integration/`，按 marker 分级（`not llm`、`not sandbox`）
- **测试隔离**：每个测试用例独立，不依赖全局状态

## 质量门禁

- [ ] 所有单元测试通过：`pytest tests/unit/ -v`
- [ ] 覆盖率 ≥ 80%：`pytest --cov=xiaopaw --cov-report=term-missing`
- [ ] 无 import 错误（模块可正常加载）
- [ ] 类型注解完整（公开 API）
- [ ] 凭证不出现在任何日志输出中

## 依赖管理规则

- 运行时依赖在 `requirements.txt` 中声明
- 开发/测试依赖在 `pyproject.toml` `[project.optional-dependencies].dev` 中声明
- 沙盒内依赖（pypdf、python-docx 等）由 AIO-Sandbox 镜像提供，不在主项目依赖中
- 新增依赖前评估：是否可用标准库替代？是否有安全漏洞？
