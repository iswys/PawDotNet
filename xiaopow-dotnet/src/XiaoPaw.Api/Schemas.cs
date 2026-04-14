using FluentValidation;

namespace XiaoPaw.Api;

/// <summary>
/// 测试 API 请求体。
/// </summary>
/// <param name="RoutingKey">目标路由键，格式为 p2p:{id}、group:{id} 或 thread:{chatId}:{threadId}，不可为空。</param>
/// <param name="Content">消息内容，不可为空。</param>
/// <param name="SenderId">发送者 ID，默认为 <c>"test_user"</c>。</param>
public record TestRequest(string RoutingKey, string Content, string SenderId = "test_user");

/// <summary>
/// 测试 API 响应体。
/// </summary>
/// <param name="Reply">Bot 回复内容。</param>
public record TestResponse(string Reply);

/// <summary>
/// <see cref="TestRequest"/> 的 FluentValidation 校验器。
/// <para>校验规则：<c>RoutingKey</c> 非空，<c>Content</c> 非空。</para>
/// </summary>
public sealed class TestRequestValidator : AbstractValidator<TestRequest>
{
    /// <summary>
    /// 初始化 <see cref="TestRequestValidator"/>，注册校验规则。
    /// </summary>
    public TestRequestValidator()
    {
        RuleFor(r => r.RoutingKey)
            .NotEmpty()
            .WithMessage("routing_key 不可为空");

        RuleFor(r => r.Content)
            .NotEmpty()
            .WithMessage("content 不可为空");
    }
}
