using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace XiaoPaw.Cleanup;

/// <summary>飞书应用凭证。</summary>
/// <param name="AppId">飞书 App ID。</param>
/// <param name="AppSecret">飞书 App Secret（绝不出现在日志中）。</param>
public record FeishuCredentials(string AppId, string AppSecret);

/// <summary>百度千帆凭证。</summary>
/// <param name="ApiKey">百度 API Key（绝不出现在日志中）。</param>
public record BaiduCredentials(string ApiKey);

/// <summary>
/// 存储清理与凭证初始化服务。
/// <para>
/// 启动时写入凭证文件并创建 workspace 子目录；
/// 之后每 6 小时执行一次 <see cref="SweepAsync"/>，清理过期文件。
/// </para>
/// </summary>
public sealed class CleanupService : BackgroundService
{
    private readonly string _dataDir;
    private readonly FeishuCredentials _feishuCreds;
    private readonly BaiduCredentials? _baiduCreds;
    private readonly ILogger<CleanupService> _logger;

    /// <summary>防止并发 sweep 的信号量。</summary>
    private readonly SemaphoreSlim _lock = new(1, 1);

    private static readonly JsonSerializerOptions _jsonOptions = new() { WriteIndented = true };

    // 清理规则：相对于 dataDir 的 glob 模式 → 保留天数
    private static readonly (string Pattern, int RetentionDays)[] _rules =
    [
        ("workspace/sessions/*/tmp",     1),
        ("workspace/sessions/*/uploads", 7),
        ("workspace/sessions/*/outputs", 30),
        ("traces",                        30),
    ];

    private const int SessionJsonlRetentionDays = 365;
    private static readonly TimeSpan SweepInterval = TimeSpan.FromHours(6);

    /// <summary>
    /// 初始化 <see cref="CleanupService"/>。
    /// </summary>
    /// <param name="dataDir">数据目录根路径。</param>
    /// <param name="feishuCreds">飞书凭证（必填）。</param>
    /// <param name="baiduCreds">百度凭证（可选）。</param>
    /// <param name="logger">日志记录器。</param>
    public CleanupService(
        string dataDir,
        FeishuCredentials feishuCreds,
        BaiduCredentials? baiduCreds,
        ILogger<CleanupService> logger)
    {
        _dataDir = dataDir;
        _feishuCreds = feishuCreds;
        _baiduCreds = baiduCreds;
        _logger = logger;
    }

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // 1. 创建必要的 workspace 子目录
        EnsureWorkspaceDirs();

        // 2. 写入凭证文件（失败时抛出异常，阻止服务启动）
        WriteFeishuCredentials();
        WriteBaiduCredentials();

        // 3. 启动时执行一次 sweep（清理历史残留）
        await SweepAsync();

        // 4. 每 6 小时执行一次 sweep
        using var timer = new PeriodicTimer(SweepInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                await SweepAsync();
            }
        }
        catch (OperationCanceledException)
        {
            // 正常停止
        }
    }

    // ── 公开接口 ──────────────────────────────────────────────────────────────

    /// <summary>
    /// 执行一次完整的存储清理扫描。
    /// 使用 <see cref="SemaphoreSlim"/> 防止并发执行；若已有 sweep 在运行则记录 warning 并跳过。
    /// </summary>
    public async Task SweepAsync()
    {
        if (!await _lock.WaitAsync(0))
        {
            _logger.LogWarning("CleanupService: 已有 sweep 正在运行，跳过本次");
            return;
        }

        try
        {
            // 在后台线程执行文件系统操作，避免阻塞调用方
            await Task.Run(SyncSweep);
        }
        finally
        {
            _lock.Release();
        }
    }

    // ── 内部同步实现 ──────────────────────────────────────────────────────────

    private void SyncSweep()
    {
        var now = DateTime.UtcNow;
        var totalRemoved = 0;

        // 1. 按规则清理目录
        foreach (var (pattern, days) in _rules)
        {
            var cutoff = now.AddDays(-days);
            var fullPattern = Path.Combine(_dataDir, pattern);
            var baseDir = Path.GetDirectoryName(fullPattern) ?? _dataDir;
            var dirName = Path.GetFileName(fullPattern);

            // 展开 glob（支持 * 通配符）
            var matchedDirs = ExpandGlob(fullPattern);
            foreach (var dir in matchedDirs)
            {
                totalRemoved += CleanDirByMtime(dir, cutoff);
            }
        }

        // 2. 清理 sessions/*.jsonl
        var sessionDir = Path.Combine(_dataDir, "sessions");
        if (Directory.Exists(sessionDir))
        {
            var cutoff = now.AddDays(-SessionJsonlRetentionDays);
            foreach (var file in Directory.EnumerateFiles(sessionDir, "*.jsonl"))
            {
                try
                {
                    var mtime = File.GetLastWriteTimeUtc(file);
                    if (mtime < cutoff)
                    {
                        File.Delete(file);
                        totalRemoved++;
                        _logger.LogInformation("CleanupService: 已删除过期 session 文件 {File}", file);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "CleanupService: 删除文件失败，继续处理: {File}", file);
                }
            }
        }

        if (totalRemoved > 0)
            _logger.LogInformation("CleanupService: sweep 完成，共删除 {Count} 个文件/目录", totalRemoved);
        else
            _logger.LogDebug("CleanupService: sweep 完成，无需清理");
    }

    private int CleanDirByMtime(string targetDir, DateTime cutoff)
    {
        if (!Directory.Exists(targetDir)) return 0;

        var count = 0;
        foreach (var entry in Directory.EnumerateFileSystemEntries(targetDir))
        {
            try
            {
                var mtime = Directory.Exists(entry)
                    ? Directory.GetLastWriteTimeUtc(entry)
                    : File.GetLastWriteTimeUtc(entry);

                if (mtime >= cutoff) continue;

                if (Directory.Exists(entry))
                {
                    Directory.Delete(entry, recursive: true);
                    _logger.LogDebug("CleanupService: 已删除过期目录 {Dir}", entry);
                }
                else
                {
                    File.Delete(entry);
                    _logger.LogDebug("CleanupService: 已删除过期文件 {File}", entry);
                }
                count++;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "CleanupService: 删除失败，继续处理: {Entry}", entry);
            }
        }
        return count;
    }

    /// <summary>展开包含 * 通配符的路径模式，返回匹配的目录列表。</summary>
    private static IEnumerable<string> ExpandGlob(string pattern)
    {
        var parts = pattern.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return ExpandParts(string.Empty, parts, 0);
    }

    private static IEnumerable<string> ExpandParts(string current, string[] parts, int index)
    {
        if (index >= parts.Length)
        {
            yield return current;
            yield break;
        }

        var part = parts[index];
        var basePath = index == 0 ? part : current;

        if (index == 0)
        {
            foreach (var result in ExpandParts(part, parts, index + 1))
                yield return result;
            yield break;
        }

        if (part.Contains('*'))
        {
            if (!Directory.Exists(current)) yield break;
            foreach (var dir in Directory.EnumerateDirectories(current, part))
            {
                foreach (var result in ExpandParts(dir, parts, index + 1))
                    yield return result;
            }
        }
        else
        {
            var next = Path.Combine(current, part);
            foreach (var result in ExpandParts(next, parts, index + 1))
                yield return result;
        }
    }

    // ── 目录初始化 ────────────────────────────────────────────────────────────

    private void EnsureWorkspaceDirs()
    {
        var dirs = new[]
        {
            Path.Combine(_dataDir, "workspace", ".config"),
            Path.Combine(_dataDir, "workspace", "sessions"),
            Path.Combine(_dataDir, "sessions"),
            Path.Combine(_dataDir, "traces"),
            Path.Combine(_dataDir, "cron"),
            Path.Combine(_dataDir, "logs"),
        };

        foreach (var dir in dirs)
        {
            Directory.CreateDirectory(dir);
        }

        _logger.LogInformation("CleanupService: workspace 子目录已就绪");
    }

    // ── 凭证写入 ──────────────────────────────────────────────────────────────

    private void WriteFeishuCredentials()
    {
        var configDir = Path.Combine(_dataDir, "workspace", ".config");
        var credFile = Path.Combine(configDir, "feishu.json");

        try
        {
            var creds = new { app_id = _feishuCreds.AppId, app_secret = _feishuCreds.AppSecret };
            WriteSecureJson(credFile, creds);
            _logger.LogInformation("CleanupService: 飞书凭证已写入 {File}（权限 0600）", credFile);
        }
        catch (Exception ex)
        {
            _logger.LogCritical(ex, "CleanupService: 飞书凭证写入失败，服务无法启动");
            throw;
        }
    }

    private void WriteBaiduCredentials()
    {
        if (_baiduCreds is null)
        {
            _logger.LogInformation("CleanupService: 未配置百度凭证，跳过写入 baidu.json");
            return;
        }

        var configDir = Path.Combine(_dataDir, "workspace", ".config");
        var credFile = Path.Combine(configDir, "baidu.json");

        try
        {
            var creds = new { api_key = _baiduCreds.ApiKey };
            WriteSecureJson(credFile, creds);
            _logger.LogInformation("CleanupService: 百度凭证已写入 {File}（权限 0600）", credFile);
        }
        catch (Exception ex)
        {
            _logger.LogCritical(ex, "CleanupService: 百度凭证写入失败，服务无法启动");
            throw;
        }
    }

    /// <summary>
    /// 原子写入 JSON 文件并设置安全权限（Unix 0o600 / Windows FileSecurity ACL）。
    /// </summary>
    private void WriteSecureJson<T>(string filePath, T data)
    {
        var tmpPath = filePath + ".tmp";
        var json = JsonSerializer.Serialize(data, _jsonOptions);
        File.WriteAllText(tmpPath, json);

        // 设置权限后再 rename，确保目标文件权限正确
        SetSecurePermissions(tmpPath);
        File.Move(tmpPath, filePath, overwrite: true);
        // rename 后再次设置（不同 OS 行为不同）
        SetSecurePermissions(filePath);
    }

    private void SetSecurePermissions(string filePath)
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            SetWindowsPermissions(filePath);
        }
        else
        {
            // Unix: chmod 0600
            try
            {
                File.SetUnixFileMode(filePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "CleanupService: 设置 Unix 文件权限失败: {File}", filePath);
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private void SetWindowsPermissions(string filePath)
    {
        try
        {
            var fileInfo = new FileInfo(filePath);
            var security = fileInfo.GetAccessControl();

            // 移除继承的权限
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

            // 移除所有现有规则
            var rules = security.GetAccessRules(includeExplicit: true, includeInherited: false,
                targetType: typeof(SecurityIdentifier));
            foreach (FileSystemAccessRule rule in rules)
            {
                security.RemoveAccessRule(rule);
            }

            // 仅允许当前用户读写
            var currentUser = WindowsIdentity.GetCurrent().User;
            if (currentUser is not null)
            {
                security.AddAccessRule(new FileSystemAccessRule(
                    currentUser,
                    FileSystemRights.Read | FileSystemRights.Write,
                    AccessControlType.Allow));
            }

            fileInfo.SetAccessControl(security);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "CleanupService: 设置 Windows 文件 ACL 失败: {File}", filePath);
        }
    }
}
