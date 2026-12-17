using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Cronos;

using Lunarium.Scheduler.Interfaces;

namespace Lunarium.Scheduler.Models;

/// <summary>
/// 已调度的任务信息
/// </summary>
public class ScheduledJob
{
    /// <summary>
    /// 任务类型
    /// </summary>
    public Type JobType { get; }
    
    /// <summary>
    /// Cron 表达式
    /// </summary>
    public CronExpression CronExpression { get; }

    /// <summary>
    /// 注册时使用的 Cron 表达式原始字符串(未经规范化)
    /// </summary>
    public string Cron { get; }
    
    /// <summary>
    /// 是否为异步任务
    /// </summary>
    public bool IsAsync { get; }
    
    /// <summary>
    /// 任务名称
    /// </summary>
    public string? Name { get; set; }
    
    /// <summary>
    /// 下次执行时间
    /// </summary>
    public DateTimeOffset? NextRun { get; set; }
    
    /// <summary>
    /// 上次执行时间
    /// </summary>
    public DateTimeOffset? LastRun { get; set; }
    
    /// <summary>
    /// 任务 Cron 时区
    /// </summary>
    public TimeZoneInfo TimeZone { get; }
    
    /// <summary>
    /// 任务是否正在执行中
    /// </summary>
    public bool IsRunning { get; private set; }

    /// <summary>
    /// 互斥组名, 同一组的任务不会同时执行; null 表示不参与互斥组
    /// </summary>
    public string? Group { get; }

    /// <summary>
    /// 优先级, 数值越大优先级越高
    /// </summary>
    public int Priority { get; }

    /// <summary>
    /// 互斥组被占用时的处理策略
    /// </summary>
    public JobBusyPolicy BusyPolicy { get; }

    /// <summary>
    /// 等待互斥组空闲的最长时间, null 表示一直等待
    /// </summary>
    public TimeSpan? WaitTimeout { get; }

    /// <summary>
    /// 被跳过的调度次数
    /// </summary>
    private int _skippedCount;

    /// <summary>
    /// 最近一次跳过的时间
    /// </summary>
    private DateTimeOffset? _lastSkippedAt;

    /// <summary>
    /// 最近一次跳过的原因
    /// </summary>
    private string? _lastSkipReason;

    /// <summary>
    /// 时间提供器(用于记录跳过时间等, 默认系统时钟)
    /// </summary>
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// 执行代际编号, 用于防止快速结束的执行与 SetRunningTask 竞态
    /// </summary>
    private long _executionId;

    /// <summary>
    /// 用于同步任务执行的锁对象
    /// </summary>
    private readonly object _executionLock = new object();
    
    /// <summary>
    /// 正在运行的任务 (用于追踪异步任务)
    /// </summary>
    private Task? _runningTask;
    
    /// <summary>
    /// 任务执行历史 (保留最近10次)
    /// </summary>
    private readonly Queue<JobExecutionHistory> _history = new Queue<JobExecutionHistory>(10);
    
    /// <summary>
    /// 历史记录的最大容量
    /// </summary>
    private const int MaxHistoryCount = 10;
    
    /// <summary>
    /// 任务调度循环的取消令牌源
    /// </summary>
    internal CancellationTokenSource? LoopCancellationTokenSource { get; set; }
    
    /// <summary>
    /// 任务调度循环的 Task
    /// </summary>
    internal Task? LoopTask { get; set; }

    /// <summary>
    /// 创建一个已调度的任务
    /// </summary>
    /// <param name="jobType">任务类型, 必须实现 IJob 或 IAsyncJob (不可同时实现两者)</param>
    /// <param name="cronExpression">Cron 表达式字符串</param>
    /// <param name="name">任务名称(可选)</param>
    /// <param name="timeZone">任务时区(可选), 默认为 UTC</param>
    /// <param name="options">任务调度选项(可选), 未提供时不参与互斥组</param>
    public ScheduledJob(
        Type jobType,
        string cronExpression,
        string? name = null,
        TimeZoneInfo? timeZone = null,
        JobOptions? options = null)
        : this(jobType, cronExpression, name, timeZone, options, TimeProvider.System)
    {
    }

    /// <summary>
    /// 创建一个已调度的任务(内部构造, 支持注入时间提供器)
    /// </summary>
    internal ScheduledJob(
        Type jobType,
        string cronExpression,
        string? name,
        TimeZoneInfo? timeZone,
        JobOptions? options,
        TimeProvider? timeProvider)
    {
        // 验证 jobType 不能为 null
        if (jobType == null)
        {
            throw new ArgumentNullException(nameof(jobType), "任务类型不能为 null");
        }

        // 验证任务类型必须且只能实现 IJob 或 IAsyncJob 之一
        bool isJob = typeof(IJob).IsAssignableFrom(jobType);
        bool isAsyncJob = typeof(IAsyncJob).IsAssignableFrom(jobType);

        if (!isJob && !isAsyncJob)
        {
            throw new ArgumentException(
                $"任务类型 {jobType.Name} 必须实现 IJob 或 IAsyncJob 接口",
                nameof(jobType)
            );
        }

        if (isJob && isAsyncJob)
        {
            throw new ArgumentException(
                $"任务类型 {jobType.Name} 不能同时实现 IJob 和 IAsyncJob 接口",
                nameof(jobType)
            );
        }

        // 验证并解析 Cron 表达式
        if (string.IsNullOrWhiteSpace(cronExpression))
        {
            throw new ArgumentException("Cron 表达式不能为空", nameof(cronExpression));
        }

        CronExpression parsedCron;
        try
        {
            parsedCron = CronExpression.Parse(cronExpression, CronFormat.Standard);
        }
        catch (CronFormatException ex)
        {
            throw new ArgumentException(
                $"无效的 Cron 表达式: {cronExpression}",
                nameof(cronExpression),
                ex
            );
        }

        // 验证等待超时
        if (options?.WaitTimeout is { } waitTimeout && waitTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(JobOptions.WaitTimeout),
                "等待超时必须是正的时间间隔"
            );
        }

        // 赋值属性
        _timeProvider = timeProvider ?? TimeProvider.System;
        JobType = jobType;
        CronExpression = parsedCron;
        Cron = cronExpression;
        IsAsync = isAsyncJob;
        // 空白任务名自动回退, 避免产生无法按名查询或移除的任务
        Name = !string.IsNullOrWhiteSpace(options?.Name)
            ? options.Name
            : !string.IsNullOrWhiteSpace(name)
                ? name
                : jobType.Name;
        TimeZone = options?.TimeZone ?? timeZone ?? TimeZoneInfo.Utc;   // 如果没提供时区, 默认为 UTC
        IsRunning = false;

        // 互斥组与优先级配置(未提供 options 时保持旧行为: 不参与互斥)
        var group = options?.Group;
        Group = string.IsNullOrWhiteSpace(group) ? null : group;
        Priority = options?.Priority ?? 0;
        BusyPolicy = options?.BusyPolicy ?? JobBusyPolicy.Ignore;
        WaitTimeout = options?.WaitTimeout;
    }
    
    /// <summary>
    /// 尝试开始执行(如果任务未在运行)
    /// </summary>
    /// <returns>如果成功开始执行返回 true, 否则返回 false</returns>
    public bool TryBeginExecution()
    {
        return TryBeginExecution(out _);
    }

    /// <summary>
    /// 尝试开始执行并返回本次执行的代际编号
    /// </summary>
    internal bool TryBeginExecution(out long executionId)
    {
        lock (_executionLock)
        {
            if (IsRunning)
            {
                executionId = 0;
                return false;
            }
            IsRunning = true;
            executionId = ++_executionId;
            return true;
        }
    }
    
    /// <summary>
    /// 标记任务执行结束
    /// </summary>
    public void EndExecution()
    {
        lock (_executionLock)
        {
            IsRunning = false;
            _runningTask = null;
        }
    }
    
    /// <summary>
    /// 设置正在运行的任务(用于追踪, 仅当对应代际仍在运行时生效)
    /// </summary>
    /// <param name="executionId">执行代际编号</param>
    /// <param name="task">正在执行的任务</param>
    internal void SetRunningTask(long executionId, Task task)
    {
        lock (_executionLock)
        {
            if (IsRunning && _executionId == executionId)
            {
                _runningTask = task;
            }
        }
    }

    /// <summary>
    /// 设置正在运行的任务(用于追踪)
    /// </summary>
    /// <param name="task">正在执行的任务</param>
    internal void SetRunningTask(Task task)
    {
        lock (_executionLock)
        {
            _runningTask = task;
        }
    }
    
    /// <summary>
    /// 等待当前任务执行完成
    /// </summary>
    public async Task WaitForCompletionAsync()
    {
        Task? taskToWait;
        lock (_executionLock)
        {
            taskToWait = _runningTask;
        }
        
        if (taskToWait != null)
        {
            try
            {
                await taskToWait;
            }
            catch
            {
                // 异常已在执行时记录, 这里忽略
            }
        }
    }
    
    /// <summary>
    /// 记录任务执行历史
    /// </summary>
    /// <param name="history">执行历史记录</param>
    public void RecordExecution(JobExecutionHistory history)
    {
        lock (_history)
        {
            if (_history.Count >= MaxHistoryCount)
            {
                _history.Dequeue();
            }
            _history.Enqueue(history);
        }
    }
    
    /// <summary>
    /// 获取任务执行历史
    /// </summary>
    /// <returns>执行历史列表(最近的在后面)</returns>
    public IReadOnlyCollection<JobExecutionHistory> GetHistory()
    {
        lock (_history)
        {
            return _history.ToArray();
        }
    }
    
    /// <summary>
    /// 获取最近一次执行历史
    /// </summary>
    /// <returns>最近一次执行历史, 如果没有则返回 null</returns>
    public JobExecutionHistory? GetLastHistory()
    {
        lock (_history)
        {
            return _history.LastOrDefault();
        }
    }
    
    /// <summary>
    /// 获取成功执行次数
    /// </summary>
    public int GetSuccessCount()
    {
        lock (_history)
        {
            return _history.Count(h => h.Success);
        }
    }
    
    /// <summary>
    /// 获取失败执行次数
    /// </summary>
    public int GetFailureCount()
    {
        lock (_history)
        {
            return _history.Count(h => !h.Success);
        }
    }

    /// <summary>
    /// 获取被跳过的调度次数(互斥组被占用、上一次执行未结束等)
    /// </summary>
    public int SkippedCount
    {
        get
        {
            lock (_executionLock)
            {
                return _skippedCount;
            }
        }
    }

    /// <summary>
    /// 获取最近一次跳过的时间
    /// </summary>
    public DateTimeOffset? LastSkippedAt
    {
        get
        {
            lock (_executionLock)
            {
                return _lastSkippedAt;
            }
        }
    }

    /// <summary>
    /// 获取最近一次跳过的原因
    /// </summary>
    public string? LastSkipReason
    {
        get
        {
            lock (_executionLock)
            {
                return _lastSkipReason;
            }
        }
    }

    /// <summary>
    /// 记录一次跳过。跳过不计入执行历史, 避免真实执行记录被挤出有限的历史队列
    /// </summary>
    /// <param name="reason">跳过原因</param>
    internal void RecordSkip(string reason)
    {
        lock (_executionLock)
        {
            _skippedCount++;
            _lastSkippedAt = _timeProvider.GetUtcNow();
            _lastSkipReason = reason;
        }
    }
}