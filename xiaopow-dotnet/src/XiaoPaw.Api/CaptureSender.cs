using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using XiaoPaw.Core;

namespace XiaoPaw.Api;

/// <summary>
/// 测试用消息捕获发送器，实现 <see cref="ISenderProtocol"/>。
/// <para>
/// 不向飞书发送任何消息，而是将回复内容存储在内存字典中，
/// 供 <see cref="TestApiServer"/> 通过 <see cref="WaitForReplyAsync"/> 同步等待并获取。
/// </para>
/// <para>
/// 仅在 <c>debug.enable_test_api=true</c> 时使用，生产环境使用 <c>FeishuSender</c>。
/// </para>
/// </summary>
public sealed class CaptureSender : ISenderProtocol
{
    // ── 内部状态 ──────────────────────────────────────────────────────────────

    /// <summary>
    /// 按 routing_key 存储等待中的回复 TCS。
    /// 每个 routing_key 同时只有一个等待者（串行处理保证）。
    /// </summary>
    private readonly ConcurrentDictionary<string, TaskCompletionSource<string>> _pending =
        new(StringComparer.Ordinal);

    /// <summary>
    /// 追踪最近一次 <see cref="SendThinkingAsync"/> 对应的 routing_key，
    /// 供 <see cref="UpdateCardAsync"/> 使用。
    /// </summary>
    private readonly ConcurrentDictionary<string, string> _thinkingCardToRoutingKey =
        new(StringComparer.Ordinal);

    private readonly ILogger<CaptureSender> _logger;

    // ── 构造函数 ──────────────────────────────────────────────────────────────

    /// <summary>
    /// 初始化 <see cref="CaptureSender"/>。
    /// </summary>
    /// <param name="logger">日志记录器。</param>
    public CaptureSender(ILogger<CaptureSender> logger)
    {
        _logger = logger;
    }

    // ── ISenderProtocol ───────────────────────────────────────────────────────

    /// <inheritdoc />
    /// <remarks>
    /// 将 <paramref name="text"/> 设置到 <paramref name="routingKey"/> 对应的 TCS，
    /// 唤醒 <see cref="WaitForReplyAsync"/> 的等待者。
    /// </remarks>
    public Task SendAsync(string routingKey, string text, string rootId, CancellationToken ct = default)
    {
        _logger.LogDebug("CaptureSender.SendAsync: routing_key={RoutingKey}", routingKey);
        SetReply(routingKey, text);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    /// <remarks>
    /// 与 <see cref="SendAsync"/> 行为相同，将文本设置到对应 TCS。
    /// </remarks>
    public Task SendTextAsync(string routingKey, string text, string rootId, CancellationToken ct = default)
    {
        _logger.LogDebug("CaptureSender.SendTextAsync: routing_key={RoutingKey}", routingKey);
        SetReply(routingKey, text);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    /// <remarks>
    /// 返回固定占位符 <c>"thinking_card"</c>，并记录 routing_key 映射，
    /// 供后续 <see cref="UpdateCardAsync"/> 定位目标。
    /// </remarks>
    public Task<string?> SendThinkingAsync(string routingKey, string rootId, CancellationToken ct = default)
    {
        const string CardId = "thinking_card";
        _logger.LogDebug("CaptureSender.SendThinkingAsync: routing_key={RoutingKey}", routingKey);
        // 记录 cardId → routingKey 映射，UpdateCardAsync 通过 cardId 反查 routingKey
        _thinkingCardToRoutingKey[CardId] = routingKey;
        return Task.FromResult<string?>(CardId);
    }

    /// <inheritdoc />
    /// <remarks>
    /// 通过内部字典将 <paramref name="cardMsgId"/> 反查到 routing_key，
    /// 再将 <paramref name="content"/> 设置到对应 TCS。
    /// </remarks>
    public Task UpdateCardAsync(string cardMsgId, string content, CancellationToken ct = default)
    {
        _logger.LogDebug("CaptureSender.UpdateCardAsync: cardMsgId={CardMsgId}", cardMsgId);

        if (_thinkingCardToRoutingKey.TryGetValue(cardMsgId, out var routingKey))
        {
            SetReply(routingKey, content);
        }
        else
        {
            _logger.LogWarning(
                "CaptureSender.UpdateCardAsync: 未找到 cardMsgId={CardMsgId} 对应的 routing_key",
                cardMsgId);
        }

        return Task.CompletedTask;
    }

    // ── 公开辅助方法 ──────────────────────────────────────────────────────────

    /// <summary>
    /// 等待指定 routing_key 的回复，超时返回 <c>null</c>。
    /// </summary>
    /// <param name="routingKey">目标路由键。</param>
    /// <param name="timeout">等待超时时间。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>捕获到的回复文本，超时或取消时返回 <c>null</c>。</returns>
    public async Task<string?> WaitForReplyAsync(
        string routingKey,
        TimeSpan timeout,
        CancellationToken ct = default)
    {
        var tcs = _pending.GetOrAdd(routingKey, _ => new TaskCompletionSource<string>(
            TaskCreationOptions.RunContinuationsAsynchronously));

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);

            var completedTask = await Task.WhenAny(
                tcs.Task,
                Task.Delay(Timeout.Infinite, cts.Token)).ConfigureAwait(false);

            if (completedTask == tcs.Task)
            {
                return await tcs.Task.ConfigureAwait(false);
            }

            _logger.LogWarning(
                "CaptureSender.WaitForReplyAsync: 等待 routing_key={RoutingKey} 超时（{Timeout}s）",
                routingKey, timeout.TotalSeconds);
            return null;
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning(
                "CaptureSender.WaitForReplyAsync: routing_key={RoutingKey} 等待被取消",
                routingKey);
            return null;
        }
        finally
        {
            _pending.TryRemove(routingKey, out _);
        }
    }

    // ── 私有辅助方法 ──────────────────────────────────────────────────────────

    /// <summary>
    /// 将回复文本设置到指定 routing_key 的 TCS，唤醒等待者。
    /// </summary>
    private void SetReply(string routingKey, string text)
    {
        var tcs = _pending.GetOrAdd(routingKey, _ => new TaskCompletionSource<string>(
            TaskCreationOptions.RunContinuationsAsynchronously));
        tcs.TrySetResult(text);
    }
}
