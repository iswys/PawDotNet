using Microsoft.Extensions.Logging.Abstractions;
using XiaoPaw.Core.Models;
using XiaoPaw.Session;
using Xunit;

namespace XiaoPaw.Integration.Tests;

[Trait("Category", "Integration")]
public class SessionManagerIntegrationTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SessionManager _manager;

    public SessionManagerIntegrationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"xiaopaw-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _manager = new SessionManager(_tempDir, NullLogger<SessionManager>.Instance);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); }
        catch { /* best-effort cleanup */ }
    }

    [Fact]
    public async Task GetOrCreateAsync_CreatesNewSession_IndexAndJsonlFilesExist()
    {
        var session = await _manager.GetOrCreateAsync("p2p:ou_test001");

        var indexPath = Path.Combine(_tempDir, "sessions", "index.json");
        var jsonlPath = Path.Combine(_tempDir, "sessions", $"{session.Id}.jsonl");

        Assert.True(File.Exists(indexPath), "index.json 应存在");
        Assert.True(File.Exists(jsonlPath), $"{session.Id}.jsonl 应存在");
        Assert.StartsWith("s-", session.Id);
    }

    [Fact]
    public async Task AppendAsync_ThenLoadHistoryAsync_ReturnsCorrectMessageCount()
    {
        var session = await _manager.GetOrCreateAsync("p2p:ou_test002");

        var userEntry = new MessageEntry("user", "你好", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var assistantEntry = new MessageEntry("assistant", "你好！有什么可以帮你的？", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

        await _manager.AppendAsync(session.Id, userEntry, assistantEntry);

        var history = await _manager.LoadHistoryAsync(session.Id);

        Assert.Equal(2, history.Count);
        Assert.Equal("user", history[0].Role);
        Assert.Equal("你好", history[0].Content);
        Assert.Equal("assistant", history[1].Role);
        Assert.Equal("你好！有什么可以帮你的？", history[1].Content);
    }

    [Fact]
    public async Task CreateNewSessionAsync_SwitchesActiveSession()
    {
        var original = await _manager.GetOrCreateAsync("p2p:ou_test003");
        var newSession = await _manager.CreateNewSessionAsync("p2p:ou_test003");

        // 新 session 应与原 session 不同
        Assert.NotEqual(original.Id, newSession.Id);

        // GetOrCreate 应返回新的 active session
        var active = await _manager.GetOrCreateAsync("p2p:ou_test003");
        Assert.Equal(newSession.Id, active.Id);
    }

    [Fact]
    public async Task ClearAllAsync_IndexJsonIsEmpty()
    {
        await _manager.GetOrCreateAsync("p2p:ou_test004");
        await _manager.GetOrCreateAsync("group:oc_test004");

        await _manager.ClearAllAsync();

        var indexPath = Path.Combine(_tempDir, "sessions", "index.json");
        Assert.True(File.Exists(indexPath), "index.json 应仍然存在");

        var content = await File.ReadAllTextAsync(indexPath);
        // 清空后 index.json 应为空对象 {}
        Assert.Equal("{}", content.Trim());
    }
}
