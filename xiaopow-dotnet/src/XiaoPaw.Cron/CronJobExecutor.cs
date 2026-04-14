using Microsoft.Extensions.Logging;
using Quartz;
using XiaoPaw.Core.Models;

namespace XiaoPaw.Cron;

/// <summary>
/// Quartz.NET Job 执行器，每次触发时构造 <see cref="InboundMessage"/> 并调用 dispatch 委托。
/// </summary>
[DisallowConcurrentExecution]
public sealed class CronJobExecutor : IJob
{
    /// <inheritdoc/>
    public async Task Execute(IJobExecutionContext context)
    {
        var dataMap = context.JobDetail.JobDataMap;

        var jobId = dataMap.GetString("jobId") ?? string.Empty;
        var routingKey = dataMap.GetString("routingKey") ?? string.Empty;
        var message = dataMap.GetString("message") ?? string.Empty;
        var deleteAfterRun = dataMap.GetBoolean("deleteAfterRun");

        var dispatch = dataMap["dispatchFn"] as Func<InboundMessage, Task>;
        var cronService = dataMap["cronService"] as CronService;

        if (dispatch is null)
        {
            return;
        }

        var msgId = $"cron_{Guid.NewGuid():N}";
        var ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        var inbound = new InboundMessage(
            RoutingKey: routingKey,
            Content: message,
            MsgId: msgId,
            RootId: string.Empty,
            SenderId: "cron",
            Ts: ts,
            IsCron: true
        );

        try
        {
            await dispatch(inbound);
        }
        catch (Exception ex)
        {
            // 记录错误但不中断其他 jobs
            // ILogger 无法直接注入到 Quartz Job，通过 context 的 scheduler 获取
            // 这里使用简单的 throw 让 Quartz 记录异常
            throw new JobExecutionException(ex, refireImmediately: false);
        }

        // kind=once + delete_after_run=true：从 tasks.json 删除
        if (deleteAfterRun && cronService is not null)
        {
            // 在后台线程执行文件操作，不阻塞 Quartz 线程
            _ = Task.Run(() => cronService.DeleteJobFromFile(jobId));

            // 取消后续触发（once job 只触发一次）
            await context.Scheduler.UnscheduleJob(context.Trigger.Key);
        }
    }
}
