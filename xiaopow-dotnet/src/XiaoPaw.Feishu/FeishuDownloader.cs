using System.Net.Http.Headers;
using Microsoft.Extensions.Logging;
using XiaoPaw.Core.Models;

namespace XiaoPaw.Feishu;

/// <summary>
/// 从飞书 API 下载消息附件（图片/文件）到本地 session workspace。
/// </summary>
/// <remarks>
/// <list type="bullet">
///   <item><description>下载路径：<c>{dataDir}/workspace/sessions/{sessionId}/uploads/{fileName}</c>。</description></item>
///   <item><description>目录不存在时自动创建。</description></item>
///   <item><description>下载失败时记录 LogError 并返回 null，不抛出异常。</description></item>
///   <item><description>凭证（token）绝不写入日志。</description></item>
/// </list>
/// </remarks>
public sealed class FeishuDownloader
{
    private const string ResourceUrlTemplate =
        "https://open.feishu.cn/open-apis/im/v1/messages/{0}/resources/{1}?type={2}";

    private readonly IFeishuTokenProvider _tokenProvider;
    private readonly HttpClient _httpClient;
    private readonly ILogger<FeishuDownloader> _logger;
    private readonly string _dataDir;

    /// <summary>
    /// 初始化 <see cref="FeishuDownloader"/> 实例。
    /// </summary>
    /// <param name="tokenProvider">飞书 token 提供者。</param>
    /// <param name="httpClient">用于调用飞书 API 的 HTTP 客户端。</param>
    /// <param name="logger">日志记录器。</param>
    /// <param name="dataDir"><c>dotnet/data</c> 目录的绝对路径。</param>
    public FeishuDownloader(
        IFeishuTokenProvider tokenProvider,
        HttpClient httpClient,
        ILogger<FeishuDownloader> logger,
        string dataDir)
    {
        _tokenProvider = tokenProvider;
        _httpClient = httpClient;
        _logger = logger;
        _dataDir = dataDir;
    }

    /// <summary>
    /// 下载飞书消息附件到本地 session uploads 目录。
    /// </summary>
    /// <param name="msgId">飞书消息 ID。</param>
    /// <param name="attachment">附件元信息（类型、file_key、文件名）。</param>
    /// <param name="sessionId">当前会话 ID，用于确定存储路径。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>下载成功时返回本地文件绝对路径；失败时返回 null。</returns>
    public async Task<string?> DownloadAsync(
        string msgId,
        Attachment attachment,
        string sessionId,
        CancellationToken ct = default)
    {
        var destDir = Path.Combine(
            _dataDir, "workspace", "sessions", sessionId, "uploads");
        var destPath = Path.Combine(destDir, attachment.FileName);

        try
        {
            Directory.CreateDirectory(destDir);

            var token = await _tokenProvider.GetTokenAsync(ct).ConfigureAwait(false);
            var url = string.Format(
                ResourceUrlTemplate,
                Uri.EscapeDataString(msgId),
                Uri.EscapeDataString(attachment.FileKey),
                Uri.EscapeDataString(attachment.MsgType));

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            await using var fileStream = new FileStream(
                destPath, FileMode.Create, FileAccess.Write, FileShare.None,
                bufferSize: 81920, useAsync: true);
            await response.Content.CopyToAsync(fileStream, ct).ConfigureAwait(false);

            _logger.LogInformation(
                "Attachment downloaded: msg_id={MsgId}, file_key={FileKey}, dest={DestPath}, size={Size}",
                msgId, attachment.FileKey, destPath, new FileInfo(destPath).Length);

            return destPath;
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Failed to download attachment: msg_id={MsgId}, file_key={FileKey}, session_id={SessionId}",
                msgId, attachment.FileKey, sessionId);
            return null;
        }
    }
}
