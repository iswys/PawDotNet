using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using XiaoPaw.Core.Models;

namespace XiaoPaw.Session;

/// <summary>
/// SessionManager 实现：管理 Session 生命周期、index.json 路由映射与 JSONL 对话历史。
/// </summary>
/// <remarks>
/// 并发控制：
/// <list type="bullet">
///   <item><description><c>_indexLock</c>（SemaphoreSlim(1,1)）保护 index.json 所有读写。</description></item>
///   <item><description><c>_jsonlLocks</c>（ConcurrentDictionary）per-session 保护 JSONL 文件。</description></item>
/// </list>
/// 原子写入：write-then-rename（写 .tmp 文件后 File.Move overwrite）防止写入中途崩溃导致文件损坏。
/// </remarks>
public sealed class SessionManager : ISessionManager
{
    // ── 私有字段 ──────────────────────────────────────────────

    private readonly string _sessionsDir;
    private readonly string _indexPath;
    private readonly ILogger<SessionManager> _logger;

    /// <summary>保护 index.json 所有读写操作的互斥锁。</summary>
    private readonly SemaphoreSlim _indexLock = new(1, 1);

    /// <summary>per-session JSONL 文件的互斥锁字典。</summary>
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _jsonlLocks = new();

    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly JsonSerializerOptions _jsonLineOptions = new()
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    // ── 构造函数 ──────────────────────────────────────────────

    /// <summary>
    /// 初始化 <see cref="SessionManager"/>。
    /// </summary>
    /// <param name="dataDir">数据根目录的绝对路径（对应 dotnet/data）。</param>
    /// <param name="logger">日志记录器。</param>
    public SessionManager(string dataDir, ILogger<SessionManager> logger)
    {
        _logger = logger;
        _sessionsDir = Path.Combine(dataDir, "sessions");
        _indexPath = Path.Combine(_sessionsDir, "index.json");

        EnsureDirectories();
    }

    // ── ISessionManager 实现 ─────────────────────────────────

    /// <inheritdoc/>
    public async Task<SessionEntry> GetOrCreateAsync(string routingKey, CancellationToken ct = default)
    {
        await _indexLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var index = ReadIndex();

            if (index.TryGetValue(routingKey, out var routing))
            {
                var activeId = routing.ActiveSessionId;
                var existing = routing.Sessions.FirstOrDefault(s => s.Id == activeId);
                if (existing is not null)
                {
                    _logger.LogDebug("GetOrCreate: 复用已有 session {SessionId} for {RoutingKey}", existing.Id, routingKey);
                    return existing;
                }

                // active_session_id 指向不存在的 session（兜底）
                _logger.LogWarning("GetOrCreate: active_session_id {ActiveId} 不存在，回退到最后一个 session", activeId);
                return routing.Sessions[^1];
            }

            // 创建新 session
            var entry = MakeNewSession();
            index[routingKey] = new IndexEntry
            {
                ActiveSessionId = entry.Id,
                Sessions = [entry],
            };

            WriteIndex(index);
            await WriteJsonlMetaAsync(entry.Id, routingKey, ct).ConfigureAwait(false);

            _logger.LogInformation("GetOrCreate: 创建新 session {SessionId} for {RoutingKey}", entry.Id, routingKey);
            return entry;
        }
        finally
        {
            _indexLock.Release();
        }
    }

    /// <inheritdoc/>
    public async Task<SessionEntry> CreateNewSessionAsync(string routingKey, CancellationToken ct = default)
    {
        SessionEntry entry;

        await _indexLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var index = ReadIndex();

            if (!index.TryGetValue(routingKey, out var routing))
            {
                routing = new IndexEntry { ActiveSessionId = string.Empty, Sessions = [] };
                index[routingKey] = routing;
            }

            entry = MakeNewSession();
            routing.Sessions.Add(entry);
            routing.ActiveSessionId = entry.Id;

            WriteIndex(index);
        }
        finally
        {
            _indexLock.Release();
        }

        await WriteJsonlMetaAsync(entry.Id, routingKey, ct).ConfigureAwait(false);

        _logger.LogInformation("CreateNewSession: 创建新 session {SessionId} for {RoutingKey}", entry.Id, routingKey);
        return entry;
    }

    /// <inheritdoc/>
    public async Task UpdateVerboseAsync(string routingKey, bool verbose, CancellationToken ct = default)
    {
        await _indexLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var index = ReadIndex();

            if (!index.TryGetValue(routingKey, out var routing))
            {
                _logger.LogWarning("UpdateVerbose: routing_key {RoutingKey} 不存在，跳过", routingKey);
                return;
            }

            var activeId = routing.ActiveSessionId;
            var session = routing.Sessions.FirstOrDefault(s => s.Id == activeId);
            if (session is null)
            {
                _logger.LogWarning("UpdateVerbose: active session {ActiveId} 不存在，跳过", activeId);
                return;
            }

            // record 不可变，替换为新实例
            var updated = session with { Verbose = verbose };
            var idx = routing.Sessions.IndexOf(session);
            routing.Sessions[idx] = updated;

            WriteIndex(index);
            _logger.LogDebug("UpdateVerbose: session {SessionId} verbose={Verbose}", activeId, verbose);
        }
        finally
        {
            _indexLock.Release();
        }
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<MessageEntry>> LoadHistoryAsync(
        string sessionId, int maxTurns = 20, CancellationToken ct = default)
    {
        var jsonlPath = GetJsonlPath(sessionId);
        if (!File.Exists(jsonlPath))
        {
            _logger.LogDebug("LoadHistory: JSONL 文件不存在 {Path}", jsonlPath);
            return [];
        }

        var semaphore = _jsonlLocks.GetOrAdd(sessionId, _ => new SemaphoreSlim(1, 1));
        await semaphore.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var messages = new List<MessageEntry>();
            var lines = await File.ReadAllLinesAsync(jsonlPath, ct).ConfigureAwait(false);

            foreach (var line in lines)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;

                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;

                if (!root.TryGetProperty("type", out var typeProp)) continue;
                if (typeProp.GetString() != "message") continue;

                var role = root.TryGetProperty("role", out var roleProp) ? roleProp.GetString() ?? "" : "";
                var content = root.TryGetProperty("content", out var contentProp) ? contentProp.GetString() ?? "" : "";
                var ts = root.TryGetProperty("ts", out var tsProp) ? tsProp.GetInt64() : 0L;
                string? feishuMsgId = root.TryGetProperty("feishu_msg_id", out var fmProp) ? fmProp.GetString() : null;

                messages.Add(new MessageEntry(role, content, ts, feishuMsgId));
            }

            // 每轮 = user + assistant，取最后 maxTurns*2 条消息
            var limit = maxTurns * 2;
            if (messages.Count > limit)
                messages = messages[^limit..];

            _logger.LogDebug("LoadHistory: session {SessionId} 加载 {Count} 条消息（maxTurns={MaxTurns}）",
                sessionId, messages.Count, maxTurns);
            return messages.AsReadOnly();
        }
        finally
        {
            semaphore.Release();
        }
    }

    /// <inheritdoc/>
    public async Task AppendAsync(
        string sessionId, MessageEntry userEntry, MessageEntry assistantEntry, CancellationToken ct = default)
    {
        var jsonlPath = GetJsonlPath(sessionId);
        var semaphore = _jsonlLocks.GetOrAdd(sessionId, _ => new SemaphoreSlim(1, 1));

        await semaphore.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var fs = new FileStream(
                jsonlPath, FileMode.Append, FileAccess.Write, FileShare.Read,
                bufferSize: 4096, useAsync: true);
            await using var writer = new StreamWriter(fs, leaveOpen: true);

            await writer.WriteLineAsync(SerializeMessageLine(userEntry)).ConfigureAwait(false);
            await writer.WriteLineAsync(SerializeMessageLine(assistantEntry)).ConfigureAwait(false);
            await writer.FlushAsync(ct).ConfigureAwait(false);
            await fs.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            semaphore.Release();
        }

        // 更新 index.json 中的 message_count（+2）
        await _indexLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var index = ReadIndex();
            foreach (var routing in index.Values)
            {
                var session = routing.Sessions.FirstOrDefault(s => s.Id == sessionId);
                if (session is null) continue;

                var idx = routing.Sessions.IndexOf(session);
                routing.Sessions[idx] = session with { MessageCount = session.MessageCount + 2 };
                WriteIndex(index);

                _logger.LogDebug("Append: session {SessionId} message_count={Count}",
                    sessionId, routing.Sessions[idx].MessageCount);
                return;
            }

            _logger.LogWarning("Append: session {SessionId} 在 index.json 中未找到，跳过 message_count 更新", sessionId);
        }
        finally
        {
            _indexLock.Release();
        }
    }

    /// <inheritdoc/>
    public async Task ClearAllAsync(CancellationToken ct = default)
    {
        await _indexLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // 删除所有 JSONL 文件
            foreach (var file in Directory.EnumerateFiles(_sessionsDir, "s-*.jsonl"))
            {
                try
                {
                    File.Delete(file);
                    _logger.LogDebug("ClearAll: 删除 {File}", file);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "ClearAll: 删除文件失败 {File}", file);
                }
            }

            // 清空 index.json
            WriteIndex(new Dictionary<string, IndexEntry>());
            _jsonlLocks.Clear();

            _logger.LogInformation("ClearAll: 所有 session 数据已清空");
        }
        finally
        {
            _indexLock.Release();
        }
    }

    // ── 私有辅助方法 ──────────────────────────────────────────

    /// <summary>确保 sessions 目录存在，并清理上次崩溃残留的 .tmp 文件。</summary>
    private void EnsureDirectories()
    {
        Directory.CreateDirectory(_sessionsDir);

        var tmpPath = _indexPath + ".tmp";
        if (File.Exists(tmpPath))
        {
            _logger.LogWarning("EnsureDirectories: 清理残留临时文件 {TmpPath}", tmpPath);
            File.Delete(tmpPath);
        }
    }

    /// <summary>读取 index.json；文件不存在或解析失败时返回空字典。</summary>
    private Dictionary<string, IndexEntry> ReadIndex()
    {
        if (!File.Exists(_indexPath))
            return new Dictionary<string, IndexEntry>();

        try
        {
            var json = File.ReadAllText(_indexPath);
            return JsonSerializer.Deserialize<Dictionary<string, IndexEntry>>(json, _jsonOptions)
                   ?? new Dictionary<string, IndexEntry>();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "ReadIndex: 读取 index.json 失败，返回空字典");
            return new Dictionary<string, IndexEntry>();
        }
    }

    /// <summary>
    /// 原子写入 index.json（write-then-rename）。
    /// 先写入 .tmp 文件，再通过 <see cref="File.Move"/> overwrite 替换目标文件。
    /// </summary>
    private void WriteIndex(Dictionary<string, IndexEntry> data)
    {
        var tmpPath = _indexPath + ".tmp";
        var json = JsonSerializer.Serialize(data, _jsonOptions);
        File.WriteAllText(tmpPath, json);
        File.Move(tmpPath, _indexPath, overwrite: true);
    }

    /// <summary>获取指定 session 的 JSONL 文件路径。</summary>
    private string GetJsonlPath(string sessionId) =>
        Path.Combine(_sessionsDir, $"{sessionId}.jsonl");

    /// <summary>写入 JSONL 文件的 meta 行（异步）。</summary>
    private async Task WriteJsonlMetaAsync(string sessionId, string routingKey, CancellationToken ct)
    {
        var jsonlPath = GetJsonlPath(sessionId);
        var meta = new JsonlMetaLine(
            SessionId: sessionId,
            RoutingKey: routingKey,
            CreatedAt: DateTime.UtcNow.ToString("O")
        );
        var line = JsonSerializer.Serialize(meta, _jsonLineOptions);

        await using var fs = new FileStream(
            jsonlPath, FileMode.Create, FileAccess.Write, FileShare.Read,
            bufferSize: 4096, useAsync: true);
        await using var writer = new StreamWriter(fs, leaveOpen: true);
        await writer.WriteLineAsync(line.AsMemory(), ct).ConfigureAwait(false);
        await writer.FlushAsync(ct).ConfigureAwait(false);
        await fs.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>将 <see cref="MessageEntry"/> 序列化为 JSONL message 行。</summary>
    private static string SerializeMessageLine(MessageEntry entry)
    {
        var line = new JsonlMessageLine(
            Role: entry.Role,
            Content: entry.Content,
            Ts: entry.Ts,
            FeishuMsgId: entry.FeishuMsgId
        );
        return JsonSerializer.Serialize(line, _jsonLineOptions);
    }

    /// <summary>创建新的 <see cref="SessionEntry"/>，id 格式为 s-{uuid12}。</summary>
    private static SessionEntry MakeNewSession()
    {
        var uuid12 = Guid.NewGuid().ToString("N")[..12];
        return new SessionEntry(
            Id: $"s-{uuid12}",
            CreatedAt: DateTime.UtcNow.ToString("O"),
            Verbose: false,
            MessageCount: 0
        );
    }

    // ── 内部 JSON 序列化模型 ──────────────────────────────────

    /// <summary>index.json 中每个 routing_key 对应的路由条目。</summary>
    private sealed class IndexEntry
    {
        [JsonPropertyName("active_session_id")]
        public string ActiveSessionId { get; set; } = string.Empty;

        [JsonPropertyName("sessions")]
        public List<SessionEntry> Sessions { get; set; } = [];
    }

    /// <summary>JSONL meta 行的序列化模型。</summary>
    private sealed record JsonlMetaLine(
        [property: JsonPropertyName("type")] string Type,
        [property: JsonPropertyName("session_id")] string SessionId,
        [property: JsonPropertyName("routing_key")] string RoutingKey,
        [property: JsonPropertyName("created_at")] string CreatedAt
    )
    {
        public JsonlMetaLine(string SessionId, string RoutingKey, string CreatedAt)
            : this("meta", SessionId, RoutingKey, CreatedAt) { }
    }

    /// <summary>JSONL message 行的序列化模型。</summary>
    private sealed record JsonlMessageLine(
        [property: JsonPropertyName("type")] string Type,
        [property: JsonPropertyName("role")] string Role,
        [property: JsonPropertyName("content")] string Content,
        [property: JsonPropertyName("ts")] long Ts,
        [property: JsonPropertyName("feishu_msg_id")] string? FeishuMsgId
    )
    {
        public JsonlMessageLine(string Role, string Content, long Ts, string? FeishuMsgId)
            : this("message", Role, Content, Ts, FeishuMsgId) { }
    }
}
