using Microsoft.Extensions.Logging.Abstractions;
using XiaoPaw.Api;
using Xunit;

namespace XiaoPaw.Integration.Tests;

[Trait("Category", "Integration")]
public class CaptureSenderTests
{
    private readonly CaptureSender _sender;

    public CaptureSenderTests()
    {
        _sender = new CaptureSender(NullLogger<CaptureSender>.Instance);
    }

    [Fact]
    public async Task SendAsync_ThenWaitForReplyAsync_ReturnsCorrectText()
    {
        const string routingKey = "p2p:ou_capture001";
        const string expectedText = "Hello from SendAsync";

        // 先注册等待，再发送（模拟并发场景）
        var waitTask = _sender.WaitForReplyAsync(routingKey, TimeSpan.FromSeconds(5));
        await _sender.SendAsync(routingKey, expectedText, rootId: "");

        var result = await waitTask;

        Assert.Equal(expectedText, result);
    }

    [Fact]
    public async Task UpdateCardAsync_AfterSendThinkingAsync_ReturnsCorrectText()
    {
        const string routingKey = "p2p:ou_capture002";
        const string expectedText = "Final answer via UpdateCard";

        // SendThinkingAsync 建立 cardId → routingKey 映射
        var cardId = await _sender.SendThinkingAsync(routingKey, rootId: "");
        Assert.NotNull(cardId);

        var waitTask = _sender.WaitForReplyAsync(routingKey, TimeSpan.FromSeconds(5));
        await _sender.UpdateCardAsync(cardId!, expectedText);

        var result = await waitTask;

        Assert.Equal(expectedText, result);
    }

    [Fact]
    public async Task WaitForReplyAsync_Timeout_ReturnsNull()
    {
        const string routingKey = "p2p:ou_capture003";

        var result = await _sender.WaitForReplyAsync(routingKey, TimeSpan.FromMilliseconds(100));

        Assert.Null(result);
    }
}
