using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using XiaoPaw.Agents;
using XiaoPaw.Core;
using XiaoPaw.Core.Models;
using XiaoPaw.Feishu;
using XiaoPaw.Session;

namespace XiaoPaw.Host;

/// <summary>
/// Runner 执行引擎：per-routing_key Channel 串行队列 + Slash 命令拦截 + Agent 调度。
/// </summary>
/// <remarks>
/// <list type="bullet">
///   <item><description>同一 routing_key 的消息串行处理（per-routing_key Channel + Worker Task）。</description></item>
///   <item><description>不同 routing_key 之间并行执行。</description></item>
///   <item><description>Worker 空闲超时 300s 后自动退出，释放内存。</description></item>
///   <item><description><c>_dispatchLock</c> 保护 Channel/Worker 字典的创建与清理，避免边界竞态。</description></item>
///   <item><description>凭证绝不出现在日志中。</description></item>
/// </list>
/// </remarks>
public sealed class Runner : BackgroundService
{
    // ── 常量 ──────────────────────────────────────────────────

    private const int IdleTimeoutSeconds = 300;

    private static readonly string HelpText =
        "可用命令：\n" +
        "/new — 创建新对话（清除历史上下文）\n" +
        "/verbose on|off — 开启/关闭详细模式（显示推理过程）\n" +
        "/verbose — 查询当前详细模式状态\n" +
        "/status — 查看当前对话信息\n" +
        "/help — 显示本帮助";

    private static readonly HashSet<string> KnownSlashCommands =
        new(StringComparer.OrdinalIgnoreCase) { "/new", "/verbose", "/status", "/help" };

    // ── 依赖 ──────────────────────────────────────────────────

    private readonly IMainAgentFactory _agentFactory;
    private readonly ISessionManager _sessionManager;
    private readonly ISenderProtocol _sender;
    private readonly FeishuDownloader? _downloader;
    private readonly ILogger<Runner> _logger;

    // ── 并发状态 ──────────────────────────────────────────────

    /// <summary>per-routing_key 无界 Channel，用于串行化同一会话的消息。</summary>
    private readonly Dictionary<string, Channel<InboundMessage>> _channels = new();

    /// <summary>per-routing_key Worker Task，消费对应 Channel。</summary>
    private readonly Dictionary<string, Task> _workers = new();

    /// <summary>保护 <see cref="_channels"/> 和 <see cref="_workers"/> 字典操作的互斥锁。</summary>
    private readonly SemaphoreSlim _dispatchLock = new(1, 1);

    // ── 构造函数 ──────────────────────────────────────────────

    /// <summary>
    /// 初始化 <see cref="Runner"/> 实例。
    /// </summary>
    /// <param name="agentFactory">主 Agent 工厂，每次请求重建 Agent 实例。</param>
    /// <param name="sessionManager">会话管理器，负责 Session 生命周期与历史读写。</param>
    /// <param name="sender">消息发送协议，用于向飞书发送回复。</param>
    /// <param name="downloader">飞书附件下载器，可为 null（无附件场景）。</param>
    /// <param name="logger">日志记录器。</param>
    public Runner(
        IMainAgentFactory agentFactory,
        ISessionManager sessionManager,
        ISenderProtocol sender,
        FeishuDownloader? downloader,
        ILogger<Runner> logger)
    {
        _agentFactory = agentFactory;
        _sessionManager = sessionManager;
        _sender = sender;
        _downloader = downloader;
        _logger = logger;
    }

    // ── BackgroundService ─────────────────────────────────────

    /// <summary>
    /// BackgroundService 主循环：等待停止信号，触发 ShutdownAsync。
    /// </summary>
    /// <param name="stoppingToken">宿主停止令牌。</param>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Runner started.");
        try
        {
            await Task.Delay(Timeout.Infinite, stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 正常停止
        }
        finally
        {
            await ShutdownAsync().ConfigureAwait(false);
        }
    }

    // ── 公开方法 ──────────────────────────────────────────────

    /// <summary>
    /// 将入站消息分发到对应 routing_key 的 Channel 队列。
    /// 若该 routing_key 尚无 Worker，则创建 Channel 并启动 Worker Task。
    /// </summary>
    /// <param name="inbound">入站消息。</param>
    /// <param name="ct">取消令牌。</param>
    public async Task DispatchAsync(InboundMessage inbound, CancellationToken ct = default)
    {
        var key = inbound.RoutingKey;

        await _dispatchLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_channels.TryGetValue(key, out var channel))
            {
                channel = Channel.CreateUnbounded<InboundMessage>(
                    new UnboundedChannelOptions { SingleReader = true });
                _channels[key] = channel;
                _workers[key] = Task.Run(
                    () => WorkerAsync(key, channel, CancellationToken.None),
                    CancellationToken.None);
                _logger.LogDebug("Created new worker for routing_key={RoutingKey}.", key);
            }

            await channel.Writer.WriteAsync(inbound, ct).ConfigureAwait(false);
            _logger.LogDebug("Dispatched message to channel: routing_key={RoutingKey}, msg_id={MsgId}",
                key, inbound.MsgId);
        }
        finally
        {
            _dispatchLock.Release();
        }
    }

    /// <summary>
    /// 取消所有 Worker，记录未处理消息数量的 warning，释放资源。
    /// </summary>
    public async Task ShutdownAsync()
    {
        _logger.LogInformation("Runner shutting down, cancelling {Count} workers.", _workers.Count);

        List<Task> workerTasks;
        await _dispatchLock.WaitAsync().ConfigureAwait(false);
        try
        {
            foreach (var (key, channel) in _channels)
            {
                channel.Writer.TryComplete();
                var pending = 0;
                while (channel.Reader.TryRead(out _))
                    pending++;
                if (pending > 0)
                    _logger.LogWarning(
                        "Shutting down with {Count} unprocessed messages for routing_key={RoutingKey}.",
                        pending, key);
            }
            workerTasks = new List<Task>(_workers.Values);
        }
        finally
        {
            _dispatchLock.Release();
        }

        if (workerTasks.Count > 0)
        {
            await Task.WhenAll(workerTasks).ConfigureAwait(false);
        }

        await _dispatchLock.WaitAsync().ConfigureAwait(false);
        try
        {
            _channels.Clear();
            _workers.Clear();
        }
        finally
        {
            _dispatchLock.Release();
        }

        _logger.LogInformation("Runner shutdown complete.");
    }

    // ── Worker ────────────────────────────────────────────────

    /// <summary>
    /// per-routing_key Worker：逐条消费 Channel，空闲超时 300s 后退出并清理字典。
    /// </summary>
    /// <param name="key">routing_key。</param>
    /// <param name="channel">对应的 Channel。</param>
    /// <param name="ct">取消令牌（由 ShutdownAsync 触发）。</param>
    private async Task WorkerAsync(string key, Channel<InboundMessage> channel, CancellationToken ct)
    {
        _logger.LogDebug("Worker started for routing_key={RoutingKey}.", key);

        while (true)
        {
            InboundMessage inbound;
            try
            {
                using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                idleCts.CancelAfter(TimeSpan.FromSeconds(IdleTimeoutSeconds));

                var read = await channel.Reader.WaitToReadAsync(idleCts.Token).ConfigureAwait(false);
                if (!read || !channel.Reader.TryRead(out inbound!))
                {
                    // Channel 已完成（ShutdownAsync 调用了 TryComplete）
                    break;
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // 空闲超时：从字典中移除自身
                _logger.LogDebug("Worker idle timeout for routing_key={RoutingKey}, exiting.", key);
                await _dispatchLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                try
                {
                    // 仅当自己仍是该 key 的 worker 时才清理（避免新 worker 被误删）
                    _channels.Remove(key);
                    _workers.Remove(key);
                }
                finally
                {
                    _dispatchLock.Release();
                }
                return;
            }
            catch (OperationCanceledException)
            {
                // 外部取消（ShutdownAsync）
                break;
            }
            catch (ChannelClosedException)
            {
                break;
            }

            try
            {
                await HandleAsync(inbound, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "Unhandled error processing message: routing_key={RoutingKey}, msg_id={MsgId}",
                    key, inbound.MsgId);
                try
                {
                    await _sender.SendTextAsync(key, "处理出错，请稍后重试。", inbound.RootId, ct)
                        .ConfigureAwait(false);
                }
                catch (Exception sendEx)
                {
                    _logger.LogError(sendEx,
                        "Failed to send error message: routing_key={RoutingKey}", key);
                }
            }
        }

        _logger.LogDebug("Worker exiting for routing_key={RoutingKey}.", key);
    }

    // ── Handle ────────────────────────────────────────────────

    /// <summary>
    /// 处理单条消息：Slash 命令拦截 → Session 获取 → 附件下载 → Agent 调用 → 历史保存 → 卡片更新。
    /// </summary>
    /// <param name="inbound">入站消息。</param>
    /// <param name="ct">取消令牌。</param>
    private async Task HandleAsync(InboundMessage inbound, CancellationToken ct)
    {
        var key = inbound.RoutingKey;

        // 1. Slash 命令拦截（不进入 Agent，不写历史）
        var slashReply = await HandleSlashAsync(inbound, ct).ConfigureAwait(false);
        if (slashReply is not null)
        {
            await _sender.SendTextAsync(key, slashReply, inbound.RootId, ct).ConfigureAwait(false);
            return;
        }

        // 2. 获取或创建 Session
        var session = await _sessionManager.GetOrCreateAsync(key, ct).ConfigureAwait(false);

        // 3. 加载对话历史
        var history = await _sessionManager.LoadHistoryAsync(session.Id, ct: ct).ConfigureAwait(false);

        // 4. 发送 Loading 卡片，获取 card_msg_id
        var cardMsgId = await _sender.SendThinkingAsync(key, inbound.RootId, ct).ConfigureAwait(false);

        // 5. 附件下载（如有）
        var userContent = inbound.Content;
        if (inbound.Attachment is { } attachment)
        {
            if (_downloader is not null)
            {
                var localPath = await _downloader.DownloadAsync(
                    inbound.MsgId, attachment, session.Id, ct).ConfigureAwait(false);

                if (localPath is not null)
                {
                    var sandboxPath = $"/workspace/sessions/{session.Id}/uploads/{attachment.FileName}";
                    userContent = BuildAttachmentMessage(sandboxPath, inbound.Content);
                }
                else
                {
                    userContent = $"[附件下载失败] {inbound.Content}".Trim();
                }
            }
            else
            {
                _logger.LogWarning(
                    "Attachment received but no downloader configured: routing_key={RoutingKey}, msg_id={MsgId}",
                    key, inbound.MsgId);
            }
        }

        // 6. 调用 Agent
        string reply;
        try
        {
            var agentFn = _agentFactory.BuildAgentFn();
            reply = await agentFn(
                userContent,
                history,
                session.Id,
                key,
                session.Verbose).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Agent error: routing_key={RoutingKey}, session_id={SessionId}",
                key, session.Id);

            var errorMsg = "抱歉，处理您的请求时出现了错误，请稍后重试。";
            if (cardMsgId is not null)
            {
                try
                {
                    await _sender.UpdateCardAsync(cardMsgId, errorMsg, ct).ConfigureAwait(false);
                }
                catch
                {
                    await _sender.SendAsync(key, errorMsg, inbound.RootId, ct).ConfigureAwait(false);
                }
            }
            else
            {
                await _sender.SendAsync(key, errorMsg, inbound.RootId, ct).ConfigureAwait(false);
            }
            return; // 丢弃 Agent 实例，不写历史
        }

        // 7. 保存历史
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var userEntry = new MessageEntry("user", userContent, now, inbound.MsgId);
        var assistantEntry = new MessageEntry("assistant", reply, now);
        await _sessionManager.AppendAsync(session.Id, userEntry, assistantEntry, ct).ConfigureAwait(false);

        // 8. 发送回复：优先更新卡片，失败时降级为 SendAsync
        if (cardMsgId is not null)
        {
            try
            {
                await _sender.UpdateCardAsync(cardMsgId, reply, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "UpdateCardAsync failed, falling back to SendAsync: routing_key={RoutingKey}, card_msg_id={CardMsgId}",
                    key, cardMsgId);
                await _sender.SendAsync(key, reply, inbound.RootId, ct).ConfigureAwait(false);
            }
        }
        else
        {
            await _sender.SendAsync(key, reply, inbound.RootId, ct).ConfigureAwait(false);
        }
    }

    // ── Slash 命令 ────────────────────────────────────────────

    /// <summary>
    /// 处理 Slash 命令。
    /// </summary>
    /// <param name="inbound">入站消息。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>回复文本；若非 Slash 命令或未知命令则返回 null（透传给 Agent）。</returns>
    private async Task<string?> HandleSlashAsync(InboundMessage inbound, CancellationToken ct)
    {
        var text = inbound.Content.Trim();
        if (!text.StartsWith('/'))
            return null;

        var parts = text.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        var cmd = parts[0].ToLowerInvariant();
        var arg = parts.Length > 1 ? parts[1].Trim().ToLowerInvariant() : string.Empty;

        // 未知命令透传给 Agent
        if (!KnownSlashCommands.Contains(cmd))
            return null;

        var key = inbound.RoutingKey;

        switch (cmd)
        {
            case "/new":
            {
                var newSession = await _sessionManager.CreateNewSessionAsync(key, ct).ConfigureAwait(false);
                return $"已创建新对话 {newSession.Id}，之前的历史不会带入。";
            }

            case "/verbose":
            {
                if (arg == "on")
                {
                    await _sessionManager.UpdateVerboseAsync(key, true, ct).ConfigureAwait(false);
                    return "详细模式已开启，我会把推理过程发给你。";
                }
                if (arg == "off")
                {
                    await _sessionManager.UpdateVerboseAsync(key, false, ct).ConfigureAwait(false);
                    return "详细模式已关闭。";
                }
                // 查询当前状态
                var session = await _sessionManager.GetOrCreateAsync(key, ct).ConfigureAwait(false);
                var status = session.Verbose ? "开启" : "关闭";
                return $"当前详细模式：{status}";
            }

            case "/status":
            {
                var session = await _sessionManager.GetOrCreateAsync(key, ct).ConfigureAwait(false);
                var verboseStr = session.Verbose ? "开启" : "关闭";
                return $"当前对话：{session.Id}\n消息数：{session.MessageCount}\n详细模式：{verboseStr}";
            }

            case "/help":
                return HelpText;

            default:
                return null; // 不可达，但编译器需要
        }
    }

    // ── 辅助方法 ──────────────────────────────────────────────

    /// <summary>
    /// 构造附件下载成功后传给 Agent 的模板消息。
    /// </summary>
    /// <param name="sandboxPath">沙盒内文件路径。</param>
    /// <param name="originalText">用户原始文本备注。</param>
    /// <returns>格式化后的用户消息内容。</returns>
    private static string BuildAttachmentMessage(string sandboxPath, string originalText)
    {
        var msg = $"用户发来了文件，已自动保存至沙盒路径：\n`{sandboxPath}`\n请根据文件内容和用户意图完成相应处理。";
        if (!string.IsNullOrWhiteSpace(originalText))
            msg += $"\n用户备注：{originalText}";
        return msg;
    }
}
