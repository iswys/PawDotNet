using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Quartz;
using Quartz.Impl;
using XiaoPaw.Core.Models;

namespace XiaoPaw.Cron;

/// <summary>
/// 基于 Quartz.NET 的定时任务服务。
/// 从 <c>{dataDir}/cron/tasks.json</c> 加载 <see cref="CronJob"/> 列表，
/// 支持 once / interval / cron 三种调度模式，并通过 <see cref="FileSystemWatcher"/> 热重载。
/// </summary>
public sealed class CronService : BackgroundService
{
    private readonly string _dataDir;
    private readonly Func<InboundMessage, Task> _dispatch;
    private readonly ILogger<CronService> _logger;
    private readonly string _tasksPath;

    private IScheduler? _scheduler;
    private List<CronJob> _lastGoodJobs = new();

    // 防抖：5s 内多次变更只触发一次重载
    private Timer? _debounceTimer;
    private FileSystemWatcher? _watcher;
    private readonly object _debounceLock = new();

    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    /// <summary>
    /// 初始化 <see cref="CronService"/>。
    /// </summary>
    /// <param name="dataDir">数据目录路径，tasks.json 位于 <c>{dataDir}/cron/tasks.json</c>。</param>
    /// <param name="dispatch">消息分发委托，触发时调用。</param>
    /// <param name="logger">日志记录器。</param>
    public CronService(string dataDir, Func<InboundMessage, Task> dispatch, ILogger<CronService> logger)
    {
        _dataDir = dataDir;
        _dispatch = dispatch;
        _logger = logger;
        _tasksPath = Path.Combine(dataDir, "cron", "tasks.json");
    }

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // 初始化 Quartz 调度器
        var factory = new StdSchedulerFactory();
        _scheduler = await factory.GetScheduler(stoppingToken);
        await _scheduler.Start(stoppingToken);

        // 加载初始 jobs
        await LoadAndScheduleJobsAsync();

        // 启动 FileSystemWatcher
        StartFileWatcher();

        // 等待取消信号
        try
        {
            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            // 正常停止
        }
        finally
        {
            _debounceTimer?.Dispose();
            _watcher?.Dispose();
            if (_scheduler is not null)
            {
                await _scheduler.Shutdown(waitForJobsToComplete: false);
            }
        }
    }

    // ── 文件监听 ──────────────────────────────────────────────────────────────

    private void StartFileWatcher()
    {
        var cronDir = Path.Combine(_dataDir, "cron");
        if (!Directory.Exists(cronDir))
        {
            _logger.LogWarning("CronService: cron 目录不存在，跳过 FileSystemWatcher: {Dir}", cronDir);
            return;
        }

        _watcher = new FileSystemWatcher(cronDir, "tasks.json")
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
            EnableRaisingEvents = true
        };

        _watcher.Changed += OnTasksFileChanged;
        _watcher.Created += OnTasksFileChanged;
        _watcher.Deleted += OnTasksFileChanged;
        _watcher.Renamed += OnTasksFileChanged;

        _logger.LogInformation("CronService: 已启动 FileSystemWatcher 监听 {Path}", _tasksPath);
    }

    private void OnTasksFileChanged(object sender, FileSystemEventArgs e)
    {
        lock (_debounceLock)
        {
            _debounceTimer?.Dispose();
            _debounceTimer = new Timer(
                async _ => await ReloadJobsAsync(),
                null,
                TimeSpan.FromSeconds(5),
                Timeout.InfiniteTimeSpan);
        }
    }

    private async Task ReloadJobsAsync()
    {
        _logger.LogInformation("CronService: 检测到 tasks.json 变更，热重载中...");
        await LoadAndScheduleJobsAsync();
    }

    // ── 加载与调度 ────────────────────────────────────────────────────────────

    private async Task LoadAndScheduleJobsAsync()
    {
        var jobs = LoadJobs();
        if (jobs is null)
        {
            _logger.LogError("CronService: tasks.json 解析失败，保留上次成功配置（{Count} 个 jobs）", _lastGoodJobs.Count);
            return;
        }

        _lastGoodJobs = jobs;

        if (_scheduler is null) return;

        // 清除所有已有 jobs
        await _scheduler.Clear();

        foreach (var job in jobs)
        {
            if (!job.Enabled)
            {
                _logger.LogDebug("CronService: 跳过已禁用的 job {Id} ({Name})", job.Id, job.Name);
                continue;
            }

            try
            {
                await ScheduleJobAsync(job);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "CronService: 调度 job {Id} ({Name}) 失败", job.Id, job.Name);
            }
        }

        _logger.LogInformation("CronService: 已加载 {Count} 个 jobs", jobs.Count(j => j.Enabled));
    }

    private async Task ScheduleJobAsync(CronJob job)
    {
        if (_scheduler is null) return;

        var jobKey = new JobKey(job.Id, "cron");
        var jobDetail = JobBuilder.Create<CronJobExecutor>()
            .WithIdentity(jobKey)
            .UsingJobData("jobId", job.Id)
            .UsingJobData("routingKey", job.Payload.RoutingKey)
            .UsingJobData("message", job.Payload.Message)
            .UsingJobData("deleteAfterRun", job.DeleteAfterRun)
            .Build();

        // 将 dispatch 委托和 service 引用注入到 JobDataMap
        jobDetail.JobDataMap["dispatchFn"] = _dispatch;
        jobDetail.JobDataMap["cronService"] = this;

        ITrigger trigger;

        switch (job.Schedule.Kind)
        {
            case CronScheduleKind.Once:
            {
                if (job.Schedule.AtMs is null)
                {
                    _logger.LogWarning("CronService: job {Id} kind=once 但 at_ms 为空，跳过", job.Id);
                    return;
                }
                var fireAt = DateTimeOffset.FromUnixTimeMilliseconds(job.Schedule.AtMs.Value);
                if (fireAt <= DateTimeOffset.UtcNow)
                {
                    _logger.LogWarning("CronService: job {Id} kind=once 触发时刻已过期（{At}），跳过", job.Id, fireAt);
                    return;
                }
                trigger = TriggerBuilder.Create()
                    .WithIdentity(job.Id + "-trigger", "cron")
                    .StartAt(fireAt)
                    .WithSimpleSchedule(x => x.WithRepeatCount(0))
                    .Build();
                break;
            }
            case CronScheduleKind.Interval:
            {
                if (job.Schedule.EveryMs is null or <= 0)
                {
                    _logger.LogWarning("CronService: job {Id} kind=interval 但 every_ms 无效，跳过", job.Id);
                    return;
                }
                var interval = TimeSpan.FromMilliseconds(job.Schedule.EveryMs.Value);
                trigger = TriggerBuilder.Create()
                    .WithIdentity(job.Id + "-trigger", "cron")
                    .StartNow()
                    .WithSimpleSchedule(x => x
                        .WithInterval(interval)
                        .RepeatForever())
                    .Build();
                break;
            }
            case CronScheduleKind.Cron:
            {
                if (string.IsNullOrWhiteSpace(job.Schedule.Expr))
                {
                    _logger.LogWarning("CronService: job {Id} kind=cron 但 expr 为空，跳过", job.Id);
                    return;
                }
                var tzId = string.IsNullOrWhiteSpace(job.Schedule.Tz) ? "UTC" : job.Schedule.Tz;
                TimeZoneInfo tz;
                try
                {
                    tz = TimeZoneInfo.FindSystemTimeZoneById(tzId);
                }
                catch
                {
                    _logger.LogWarning("CronService: job {Id} 时区 {Tz} 无效，使用 UTC", job.Id, tzId);
                    tz = TimeZoneInfo.Utc;
                }
                trigger = TriggerBuilder.Create()
                    .WithIdentity(job.Id + "-trigger", "cron")
                    .WithCronSchedule(job.Schedule.Expr, x => x.InTimeZone(tz))
                    .Build();
                break;
            }
            default:
                _logger.LogWarning("CronService: job {Id} 未知 kind={Kind}，跳过", job.Id, job.Schedule.Kind);
                return;
        }

        await _scheduler.ScheduleJob(jobDetail, trigger);
        _logger.LogInformation("CronService: 已调度 job {Id} ({Name}), kind={Kind}", job.Id, job.Name, job.Schedule.Kind);
    }

    // ── 持久化 ────────────────────────────────────────────────────────────────

    private List<CronJob>? LoadJobs()
    {
        if (!File.Exists(_tasksPath))
        {
            _logger.LogDebug("CronService: tasks.json 不存在，返回空列表");
            return new List<CronJob>();
        }

        try
        {
            var json = File.ReadAllText(_tasksPath);
            var jobs = JsonSerializer.Deserialize<List<CronJob>>(json, _jsonOptions);
            return jobs ?? new List<CronJob>();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "CronService: 解析 tasks.json 失败");
            return null;
        }
    }

    /// <summary>
    /// 从 tasks.json 中删除指定 job（kind=once + delete_after_run=true 时调用）。
    /// </summary>
    /// <param name="jobId">要删除的 job ID。</param>
    internal void DeleteJobFromFile(string jobId)
    {
        if (!File.Exists(_tasksPath)) return;

        try
        {
            var json = File.ReadAllText(_tasksPath);
            var jobs = JsonSerializer.Deserialize<List<CronJob>>(json, _jsonOptions);
            if (jobs is null) return;

            var updated = jobs.Where(j => j.Id != jobId).ToList();
            var tmpPath = _tasksPath + ".tmp";
            File.WriteAllText(tmpPath, JsonSerializer.Serialize(updated, _jsonOptions));
            File.Move(tmpPath, _tasksPath, overwrite: true);

            _logger.LogInformation("CronService: 已从 tasks.json 删除 once job {Id}", jobId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "CronService: 删除 job {Id} 时写入 tasks.json 失败", jobId);
        }
    }
}
