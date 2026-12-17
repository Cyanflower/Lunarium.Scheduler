using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using Lunarium.Scheduler.Models;
using Lunarium.Scheduler.Interfaces;
using Lunarium.Scheduler.Internal;

namespace Lunarium.Scheduler;

/// <summary>
/// 基于 Cron 表达式的轻量级任务调度器，支持 DI 容器集成、同步/异步任务、时区感知与并发保护。
/// </summary>
public class LunariumScheduler : IAsyncDisposable
{
    private readonly List<ScheduledJob> _jobs = new();
    private readonly ILogger _logger;
    private readonly IServiceProvider _serviceProvider;
    private readonly TimeProvider _timeProvider;
    private bool _isRunning = false;
    private readonly object _lock = new();
    private CancellationTokenSource? _globalCancellationTokenSource;

    /// <summary>
    /// 按组名共享的互斥门, 未设置组名的任务不会使用
    /// </summary>
    private readonly Dictionary<string, JobGroupGate> _groupGates = new();

    #region 构造函数

    /// <summary>
    /// 创建调度器实例
    /// </summary>
    /// <param name="serviceProvider">服务提供者(DI容器)</param>
    /// <param name="logger">日志记录器(可选)。如果为 null, 将使用空日志记录器。</param>
    public LunariumScheduler(IServiceProvider serviceProvider, ILogger? logger = null)
        : this(serviceProvider, logger, TimeProvider.System)
    {
    }

    /// <summary>
    /// 创建调度器实例(内部构造, 支持注入时间提供器)
    /// </summary>
    internal LunariumScheduler(
        IServiceProvider serviceProvider,
        ILogger? logger,
        TimeProvider? timeProvider)
    {
        // 验证参数
        if (serviceProvider == null)
        {
            throw new ArgumentNullException(
                nameof(serviceProvider),
                "服务提供者(DI容器)不能为 null"
            );
        }

        // 初始化字段
        _serviceProvider = serviceProvider;
        _timeProvider = timeProvider ?? TimeProvider.System;

        // 如果没有提供日志记录器, 使用 NullLogger
        _logger = logger ?? NullLogger.Instance;
    }

    #endregion

    #region 公共 API - 注册与移除任务

    /// <summary>
    /// 注册一个同步定时任务
    /// </summary>
    /// <typeparam name="TJob">任务类型, 必须实现 IJob</typeparam>
    /// <param name="cronExpression">Cron 表达式</param>
    /// <param name="name">任务名称(可选)</param>
    /// <param name="timeZone">任务时区(可选)</param>
    public void Schedule<TJob>(string cronExpression, string? name = null, TimeZoneInfo? timeZone = null)
        where TJob : IJob
    {
        RegisterJob(typeof(TJob), cronExpression, name, timeZone, null, false);
    }

    /// <summary>
    /// 使用调度选项注册一个同步定时任务(可配置互斥组、优先级与占用策略)
    /// </summary>
    /// <typeparam name="TJob">任务类型, 必须实现 IJob</typeparam>
    /// <param name="cronExpression">Cron 表达式</param>
    /// <param name="options">任务调度选项</param>
    public void Schedule<TJob>(string cronExpression, JobOptions options)
        where TJob : IJob
    {
        if (options == null)
        {
            throw new ArgumentNullException(nameof(options), "任务选项不能为 null");
        }

        RegisterJob(typeof(TJob), cronExpression, options.Name, options.TimeZone, options, false);
    }

    /// <summary>
    /// 注册一个异步定时任务
    /// </summary>
    /// <typeparam name="TJob">任务类型, 必须实现 IAsyncJob</typeparam>
    /// <param name="cronExpression">Cron 表达式</param>
    /// <param name="name">任务名称(可选)</param>
    /// <param name="timeZone">任务时区(可选)</param>
    public void ScheduleAsync<TJob>(string cronExpression, string? name = null, TimeZoneInfo? timeZone = null)
        where TJob : IAsyncJob
    {
        RegisterJob(typeof(TJob), cronExpression, name, timeZone, null, true);
    }

    /// <summary>
    /// 使用调度选项注册一个异步定时任务(可配置互斥组、优先级与占用策略)
    /// </summary>
    /// <typeparam name="TJob">任务类型, 必须实现 IAsyncJob</typeparam>
    /// <param name="cronExpression">Cron 表达式</param>
    /// <param name="options">任务调度选项</param>
    public void ScheduleAsync<TJob>(string cronExpression, JobOptions options)
        where TJob : IAsyncJob
    {
        if (options == null)
        {
            throw new ArgumentNullException(nameof(options), "任务选项不能为 null");
        }

        RegisterJob(typeof(TJob), cronExpression, options.Name, options.TimeZone, options, true);
    }

    /// <summary>
    /// 移除指定类型的定时任务
    /// </summary>
    /// <typeparam name="TJob">要移除的任务类型</typeparam>
    /// <returns>如果找到并移除返回 true, 否则返回 false</returns>
    public bool Remove<TJob>() where TJob : IJob
    {
        ScheduledJob? jobToRemove;
        CancellationTokenSource? ctsToCancel;

        lock (_lock)
        {
            // 查找任务
            jobToRemove = _jobs.FirstOrDefault(j => j.JobType == typeof(TJob));

            if (jobToRemove == null)
            {
                _logger.LogWarning(
                    "尝试移除不存在的任务: {JobType}",
                    typeof(TJob).Name
                );
                return false;
            }

            // 解绑取消令牌源(由调度循环退出时自行释放, 避免并发 Dispose)
            ctsToCancel = jobToRemove.LoopCancellationTokenSource;
            jobToRemove.LoopCancellationTokenSource = null;

            // 从列表移除
            _jobs.Remove(jobToRemove);
        }

        CancelSafely(ctsToCancel);

        _logger.LogInformation(
            "已移除任务: {JobName} (类型: {JobType})",
            jobToRemove.Name,
            typeof(TJob).Name
        );

        return true;
    }

    /// <summary>
    /// 移除指定名称的定时任务
    /// </summary>
    /// <param name="name">任务名称</param>
    /// <returns>如果找到并移除返回 true, 否则返回 false</returns>
    public bool Remove(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        ScheduledJob? jobToRemove;
        CancellationTokenSource? ctsToCancel;

        lock (_lock)
        {
            jobToRemove = _jobs.FirstOrDefault(j => j.Name == name);

            if (jobToRemove == null)
            {
                _logger.LogWarning(
                    "尝试移除不存在的任务: {JobName}",
                    name
                );
                return false;
            }

            // 解绑取消令牌源(由调度循环退出时自行释放, 避免并发 Dispose)
            ctsToCancel = jobToRemove.LoopCancellationTokenSource;
            jobToRemove.LoopCancellationTokenSource = null;

            _jobs.Remove(jobToRemove);
        }

        CancelSafely(ctsToCancel);

        _logger.LogInformation(
            "已移除任务: {JobName} (类型: {JobType})",
            jobToRemove.Name,
            jobToRemove.JobType.Name
        );

        return true;
    }

    #endregion

    #region 公共 API - 调度器的生命周期控制

    /// <summary>
    /// 启动调度器
    /// </summary>
    public void Start()
    {
        List<(string Name, DateTimeOffset? NextRun)> startedJobs;

        // 在同一把锁内完成状态切换与循环启动, 避免并发 Stop/DisposeAsync 竞态
        lock (_lock)
        {
            // 如果已经在运行, 直接返回
            if (_isRunning)
            {
                _logger.LogWarning("调度器已经在运行, 忽略重复启动");
                return;
            }

            // 创建全局取消令牌
            _globalCancellationTokenSource = new CancellationTokenSource();

            // 标记为运行状态
            _isRunning = true;

            startedJobs = new List<(string, DateTimeOffset?)>(_jobs.Count);
            foreach (var job in _jobs)
            {
                StartJobLoopLocked(job, _globalCancellationTokenSource.Token);
                startedJobs.Add((job.Name ?? string.Empty, job.NextRun));
            }
        }

        _logger.LogInformation("调度器启动, 共有 {JobCount} 个任务", startedJobs.Count);
        foreach (var (name, nextRun) in startedJobs)
        {
            _logger.LogInformation(
                "为任务 {JobName} 创建调度, 下次执行: {NextRun}",
                name,
                nextRun?.ToString("yyyy-MM-dd HH:mm:ss zzz") ?? "未计算"
            );
        }

        _logger.LogInformation("调度器启动完成");
    }

    /// <summary>
    /// 停止调度器
    /// </summary>
    public void Stop()
    {
        CancellationTokenSource? globalCtsToCancel;
        List<CancellationTokenSource> jobCtsList;
        List<Task> loopTasks;
        int jobCount;

        // 线程安全地检查、切换状态并收集待取消的令牌源
        lock (_lock)
        {
            // 如果没有运行, 直接返回
            if (!_isRunning)
            {
                _logger.LogWarning("调度器未运行, 忽略停止操作");
                return;
            }

            // 标记为停止状态
            _isRunning = false;

            globalCtsToCancel = _globalCancellationTokenSource;
            _globalCancellationTokenSource = null;

            jobCount = _jobs.Count;
            jobCtsList = new List<CancellationTokenSource>(jobCount);
            loopTasks = new List<Task>(jobCount);

            foreach (var job in _jobs)
            {
                if (job.LoopCancellationTokenSource != null)
                {
                    jobCtsList.Add(job.LoopCancellationTokenSource);
                    job.LoopCancellationTokenSource = null;
                }

                if (job.LoopTask != null)
                {
                    loopTasks.Add(job.LoopTask);
                }
            }
        }

        _logger.LogInformation("正在停止调度器...");

        // 锁外取消所有任务的调度循环
        CancelSafely(globalCtsToCancel);
        foreach (var cts in jobCtsList)
        {
            CancelSafely(cts);
        }

        // 待关联循环全部退出后再释放全局 CTS, 避免 Stop/Start 循环泄漏或并发 ObjectDisposedException
        if (globalCtsToCancel != null)
        {
            if (loopTasks.Count == 0)
            {
                globalCtsToCancel.Dispose();
            }
            else
            {
                _ = Task.WhenAll(loopTasks).ContinueWith(
                    static (_, state) => ((CancellationTokenSource)state!).Dispose(),
                    globalCtsToCancel,
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default
                );
            }
        }

        _logger.LogInformation("调度器已停止, 共停止了 {Count} 个任务的调度", jobCount);
    }

    #endregion

    #region 公共 API - 任务信息查询

    /// <summary>
    /// 调度器是否已启动
    /// </summary>
    public bool IsRunning
    {
        get
        {
            lock (_lock)
            {
                return _isRunning;
            }
        }
    }

    /// <summary>
    /// 获取所有任务的强类型快照
    /// </summary>
    /// <returns>按注册顺序排列的任务快照; 没有注册任务时返回空集合</returns>
    /// <remarks>
    /// 返回的是快照副本, 之后调度器的状态变化不会反映到已返回的对象上。
    /// 所有任务在同一把锁内采集, 因此同一次调用中各个任务的 NextRun/LastRun 处于同一时刻。
    /// </remarks>
    public IReadOnlyList<JobInfo> GetJobs()
    {
        lock (_lock)
        {
            return SnapshotJobs();
        }
    }

    /// <summary>
    /// 按任务类型获取强类型快照(同步与异步任务均可)
    /// </summary>
    /// <typeparam name="TJob">任务类型</typeparam>
    /// <returns>任务快照, 如果任务未注册返回 null</returns>
    public JobInfo? GetJob<TJob>()
    {
        lock (_lock)
        {
            var job = _jobs.FirstOrDefault(j => j.JobType == typeof(TJob));
            return job == null ? null : new JobInfo(job);
        }
    }

    /// <summary>
    /// 按名称获取强类型快照
    /// </summary>
    /// <param name="name">任务名称</param>
    /// <returns>任务快照, 如果任务不存在返回 null</returns>
    public JobInfo? GetJob(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        lock (_lock)
        {
            var job = _jobs.FirstOrDefault(j => j.Name == name);
            return job == null ? null : new JobInfo(job);
        }
    }

    /// <summary>
    /// 获取指定任务的信息(格式化文本)
    /// </summary>
    /// <typeparam name="TJob">任务类型</typeparam>
    /// <returns>任务信息字符串, 如果任务不存在返回 null</returns>
    public string? GetJobInfo<TJob>() where TJob : IJob
    {
        return GetJob<TJob>()?.ToString();
    }

    /// <summary>
    /// 获取指定名称任务的信息
    /// </summary>
    /// <param name="name">任务名称</param>
    /// <returns>任务信息字符串, 如果任务不存在返回 null</returns>
    public string? GetJobInfo(string name)
    {
        return GetJob(name)?.ToString();
    }

    /// <summary>
    /// 获取所有任务的信息
    /// </summary>
    /// <returns>所有任务的信息字符串</returns>
    public string GetAllJobsInfo()
    {
        JobInfo[] jobs;
        bool isRunning;

        lock (_lock)
        {
            isRunning = _isRunning;
            jobs = SnapshotJobs();
        }

        var sb = new System.Text.StringBuilder();

        // 调度器状态
        sb.AppendLine("==================== 调度器信息 ====================");
        sb.AppendLine($"调度器状态: {(isRunning ? "运行中" : "已停止")}");
        sb.AppendLine($"已注册任务数: {jobs.Length}");
        sb.AppendLine();

        // 如果没有任务
        if (jobs.Length == 0)
        {
            sb.AppendLine("尚未注册任何任务");
            sb.AppendLine("====================================================");
            return sb.ToString();
        }

        // 遍历所有任务
        for (int i = 0; i < jobs.Length; i++)
        {
            sb.AppendLine($"-------------------- 任务 [{i + 1}] --------------------");
            sb.Append(jobs[i].ToString());
            sb.AppendLine();
        }

        sb.AppendLine("====================================================");

        return sb.ToString();
    }

    #endregion

    #region IAsyncDisposable 实现

    /// <summary>
    /// 释放调度器资源(异步)
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        // 停止调度
        Stop();

        // 先等待所有调度循环退出(超时 5 秒), 确保不再有新执行被派发
        List<Task> loopTasks;
        lock (_lock)
        {
            loopTasks = _jobs
                .Where(j => j.LoopTask != null)
                .Select(j => j.LoopTask!)
                .ToList();
        }

        if (loopTasks.Count > 0)
        {
            try
            {
                await Task.WhenAll(loopTasks).WaitAsync(TimeSpan.FromSeconds(5), _timeProvider);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "等待调度循环结束时超时或发生错误");
            }
        }

        // 再等待所有在途任务执行完成(超时 30 秒)
        _logger.LogInformation("等待所有任务执行完成...");

        List<Task> tasksToWait;
        lock (_lock)
        {
            tasksToWait = _jobs
                .Select(j => j.WaitForCompletionAsync())
                .ToList();
        }

        try
        {
            using var timeoutCts = new CancellationTokenSource();
            var timeoutTask = Task.Delay(TimeSpan.FromSeconds(30), _timeProvider, timeoutCts.Token);
            var completedTask = await Task.WhenAny(
                Task.WhenAll(tasksToWait),
                timeoutTask
            );

            if (completedTask == timeoutTask)
            {
                _logger.LogWarning("等待任务完成超时(30秒)，强制继续清理");
            }
            else
            {
                timeoutCts.Cancel();
                _logger.LogInformation("所有任务已完成");
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "等待任务完成时发生错误");
        }

        // 清空任务列表与互斥门(各循环的 CTS 由对应循环退出时自行释放)
        lock (_lock)
        {
            _jobs.Clear();
            _groupGates.Clear();
        }

        _logger.LogInformation("调度器资源已释放");
    }

    #endregion

    #region 私有方法 - 核心调度与执行逻辑

    /// <summary>
    /// 注册任务(统一入口)
    /// </summary>
    /// <param name="jobType">任务类型</param>
    /// <param name="cronExpression">Cron 表达式</param>
    /// <param name="name">任务名称(可选)</param>
    /// <param name="timeZone">任务时区(可选)</param>
    /// <param name="options">任务调度选项(可选)</param>
    /// <param name="isAsync">是否为异步任务(仅用于日志)</param>
    private void RegisterJob(
        Type jobType,
        string cronExpression,
        string? name,
        TimeZoneInfo? timeZone,
        JobOptions? options,
        bool isAsync)
    {
        // 创建任务信息对象(选项与接口互斥校验均在构造函数内完成)
        var scheduledJob = new ScheduledJob(jobType, cronExpression, name, timeZone, options, _timeProvider);

        bool startImmediately;

        // 线程安全地检查重复注册、添加并在运行态原子启动调度循环
        lock (_lock)
        {
            // 同类型任务不允许重复注册(契约明确, 立即报错)
            if (_jobs.Any(j => j.JobType == jobType))
            {
                throw new ArgumentException(
                    $"任务类型 {jobType.Name} 已注册, 不允许重复注册"
                );
            }

            // 同名任务(不同类型)记录警告并忽略
            if (_jobs.Any(j => j.Name == scheduledJob.Name))
            {
                _logger.LogWarning(
                    "任务名称 {JobName} 已存在, 忽略本次注册",
                    scheduledJob.Name
                );
                return;
            }

            _jobs.Add(scheduledJob);

            // 如果调度器已经启动, 在同一把锁内立即为新任务创建调度循环, 避免与并发 Remove/Stop 竞态
            startImmediately = _isRunning && _globalCancellationTokenSource != null;
            if (startImmediately)
            {
                StartJobLoopLocked(scheduledJob, _globalCancellationTokenSource!.Token);
            }
        }

        _logger.LogInformation(
            "已注册{JobKind}任务: {JobName} (类型: {JobType}, Cron: {CronExpression}, 时区: {TimeZoneId})",
            isAsync ? "异步" : string.Empty,
            scheduledJob.Name,
            jobType.Name,
            cronExpression,
            scheduledJob.TimeZone.Id
        );

        // 未设置互斥组时优先级与占用策略都不会生效, 提示可能是配置遗漏
        if (scheduledJob.Group == null && scheduledJob.BusyPolicy != JobBusyPolicy.Ignore)
        {
            _logger.LogWarning(
                "任务 {JobName} 设置了占用策略 {BusyPolicy} 但未设置互斥组, 该策略不会生效",
                scheduledJob.Name,
                scheduledJob.BusyPolicy
            );
        }

        if (startImmediately)
        {
            _logger.LogDebug(
                "调度器正在运行, 立即为任务 {JobName} 创建调度",
                scheduledJob.Name
            );
        }
    }

    /// <summary>
    /// 获取指定名称的互斥门(不存在时创建)
    /// </summary>
    /// <param name="group">互斥组名</param>
    /// <returns>互斥门</returns>
    private JobGroupGate GetGroupGate(string group)
    {
        lock (_lock)
        {
            if (!_groupGates.TryGetValue(group, out var gate))
            {
                gate = new JobGroupGate(_timeProvider);
                _groupGates.Add(group, gate);
            }

            return gate;
        }
    }

    /// <summary>
    /// 启动任务的调度循环(调用方必须持有 _lock)
    /// </summary>
    /// <param name="scheduledJob">要调度的任务</param>
    /// <param name="cancellationToken">取消令牌</param>
    internal void StartJobLoopLocked(ScheduledJob scheduledJob, CancellationToken cancellationToken)
    {
        // 如果取消令牌已请求, 不再启动(避免以已取消令牌启动导致状态混乱)
        if (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        // 为每个任务创建独立的取消令牌源(由该循环在退出时自行释放, 避免外部并发 Dispose)
        var jobCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        scheduledJob.LoopCancellationTokenSource = jobCts;

        // 不向 Task.Run 传入 jobCts.Token, 确保 finally 一定运行并释放 jobCts
        scheduledJob.LoopTask = Task.Run(async () =>
        {
            try
            {
                await RunJobLoopAsync(scheduledJob, jobCts.Token);
            }
            finally
            {
                lock (_lock)
                {
                    if (ReferenceEquals(scheduledJob.LoopCancellationTokenSource, jobCts))
                    {
                        scheduledJob.LoopCancellationTokenSource = null;
                    }
                }

                jobCts.Dispose();
            }
        });
    }

    /// <summary>
    /// 任务调度循环(替代 Timer 的实现)
    /// </summary>
    /// <param name="scheduledJob">要调度的任务</param>
    /// <param name="cancellationToken">取消令牌</param>
    private async Task RunJobLoopAsync(ScheduledJob scheduledJob, CancellationToken cancellationToken)
    {
        DateTimeOffset? lastScheduledFor = null;

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                // 以当前时间与上次计划时间的较大值为基准计算下一次命中, 避免时钟轻微回拨导致同分钟重复触发
                var now = _timeProvider.GetUtcNow();
                var searchFrom = lastScheduledFor.HasValue && lastScheduledFor.Value > now
                    ? lastScheduledFor.Value
                    : now;

                var nextOccurrence = scheduledJob.CronExpression.GetNextOccurrence(
                    searchFrom,
                    scheduledJob.TimeZone
                );

                // 如果没有下次执行时间, 退出循环
                if (nextOccurrence == null)
                {
                    _logger.LogWarning(
                        "任务 {JobName} 在时区 {TimeZoneId} 没有下次执行时间, 调度循环结束",
                        scheduledJob.Name,
                        scheduledJob.TimeZone.Id
                    );
                    break;
                }

                // 更新下次执行时间(与查询方的 _lock 保护一致, 避免撕裂读)
                lock (_lock)
                {
                    scheduledJob.NextRun = nextOccurrence.Value;
                }

                _logger.LogDebug(
                    "任务 {JobName} 下次执行时间: {NextRun}",
                    scheduledJob.Name,
                    nextOccurrence.Value.ToString("yyyy-MM-dd HH:mm:ss zzz")
                );

                // 等待到执行时间(自动分片, 支持任意长间隔)
                try
                {
                    await WaitUntilAsync(nextOccurrence.Value, _timeProvider, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    _logger.LogDebug(
                        "任务 {JobName} 的调度循环被取消",
                        scheduledJob.Name
                    );
                    break;
                }

                // 检查是否被取消
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                lastScheduledFor = nextOccurrence.Value;

                // 非阻塞派发本次执行, 调度循环继续推进到下一次命中; 若上一次尚未结束则记录跳过
                DispatchJobExecution(scheduledJob, nextOccurrence.Value, cancellationToken);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "任务 {JobName} 的调度循环发生未处理的异常",
                scheduledJob.Name
            );
        }
    }

    /// <summary>
    /// 非阻塞派发单次任务执行并进行重入检查与运行追踪
    /// </summary>
    private void DispatchJobExecution(
        ScheduledJob scheduledJob,
        DateTimeOffset scheduledFor,
        CancellationToken cancellationToken)
    {
        // 检查任务是否正在运行
        if (!scheduledJob.TryBeginExecution(out var executionId))
        {
            RecordSkip(scheduledJob, "上一次执行尚未结束");
            return;
        }

        // 启动包含互斥门等待、任务执行与 finally 清理在内的完整追踪任务
        var runTask = ExecuteJobWithTrackingAsync(scheduledJob, scheduledFor, cancellationToken);
        scheduledJob.SetRunningTask(executionId, runTask);
    }

    /// <summary>
    /// 执行任务并追踪(统一入口, 调用方已通过 TryBeginExecution 占位)
    /// </summary>
    /// <param name="scheduledJob">要执行的任务</param>
    /// <param name="scheduledFor">本次执行的计划时间(UTC 瞬时)</param>
    /// <param name="cancellationToken">取消令牌</param>
    internal async Task ExecuteJobWithTrackingAsync(
        ScheduledJob scheduledJob,
        DateTimeOffset scheduledFor,
        CancellationToken cancellationToken)
    {
        IDisposable? gateLease = null;

        try
        {
            // 组内互斥: 同一互斥组内的任务不会同时执行, 高优先级任务可以越过低优先级任务
            var group = scheduledJob.Group;

            if (!string.IsNullOrEmpty(group))
            {
                var gate = GetGroupGate(group);
                var gateResult = await gate
                    .EnterAsync(
                        scheduledJob.Priority,
                        scheduledJob.BusyPolicy,
                        scheduledJob.WaitTimeout,
                        cancellationToken
                    )
                    .ConfigureAwait(false);

                switch (gateResult.Outcome)
                {
                    case JobGateOutcome.Acquired:
                    case JobGateOutcome.NotHeld:
                        gateLease = gateResult.Lease;
                        break;

                    case JobGateOutcome.Skipped:
                        RecordSkip(
                            scheduledJob,
                            $"互斥组 {group} 中有优先级不低于当前任务的任务正在执行"
                        );
                        return;

                    case JobGateOutcome.TimedOut:
                        RecordSkip(
                            scheduledJob,
                            $"等待互斥组 {group} 空闲超时 ({scheduledJob.WaitTimeout})"
                        );
                        return;

                    default:
                        // 等待被取消(调度器停止或任务被移除), 本次调度直接结束
                        _logger.LogDebug(
                            "任务 {JobName} 等待互斥组 {Group} 时被取消",
                            scheduledJob.Name,
                            group
                        );
                        return;
                }
            }

            // 采集本次执行的上下文, 并确保 NextRun 至少推进到本次之后的下一次执行时间
            var executionContext = CreateExecutionContext(scheduledJob, scheduledFor);

            Task executionTask;

            // 根据任务类型创建执行任务
            if (scheduledJob.IsAsync)
            {
                executionTask = Task.Run(
                    () => ExecuteJobAsync(scheduledJob, executionContext),
                    cancellationToken
                );
            }
            else
            {
                executionTask = Task.Run(
                    () => ExecuteJob(scheduledJob, executionContext),
                    cancellationToken
                );
            }

            // 等待任务完成以归还互斥门并复位执行状态
            try
            {
                await executionTask.ConfigureAwait(false);
            }
            catch
            {
                // 异常已在 ExecuteJob/ExecuteJobAsync 中处理(或 Task.Run 启动前被取消)
            }
        }
        finally
        {
            // 先归还互斥门, 再复位执行状态
            gateLease?.Dispose();

            // 无论任务是否启动、是否完成, 都确保执行状态复位
            scheduledJob.EndExecution();
        }
    }

    /// <summary>
    /// 记录一次被跳过的调度
    /// </summary>
    /// <param name="scheduledJob">任务</param>
    /// <param name="reason">跳过原因</param>
    private void RecordSkip(ScheduledJob scheduledJob, string reason)
    {
        scheduledJob.RecordSkip(reason);

        _logger.LogWarning(
            "任务 {JobName} 本次调度被跳过: {Reason}",
            scheduledJob.Name,
            reason
        );
    }

    /// <summary>
    /// 采集单次执行的上下文
    /// </summary>
    /// <remarks>
    /// 确保任务的 NextRun 至少已推进到本次之后的下一次命中: 执行期间通过 GetJob/GetJobs 查询到的不再是已经过去的时刻;
    /// 若调度循环已将其推进到更晚时刻(例如互斥组等待跨越了多个周期), 则保持更晚时刻不回退。
    /// </remarks>
    /// <param name="scheduledJob">任务</param>
    /// <param name="scheduledFor">本次执行的计划时间(UTC 瞬时)</param>
    /// <returns>执行上下文</returns>
    private JobExecutionContext CreateExecutionContext(ScheduledJob scheduledJob, DateTimeOffset scheduledFor)
    {
        // 以本次计划时间为基准取下一跳, 保证「下次执行」相对本次执行
        var minNextRun = scheduledJob.CronExpression.GetNextOccurrence(scheduledFor, scheduledJob.TimeZone);

        JobInfo snapshot;
        lock (_lock)
        {
            if (minNextRun.HasValue && (!scheduledJob.NextRun.HasValue || scheduledJob.NextRun.Value < minNextRun.Value))
            {
                scheduledJob.NextRun = minNextRun;
            }
            else if (!minNextRun.HasValue && scheduledJob.NextRun.HasValue && scheduledJob.NextRun.Value <= scheduledFor)
            {
                scheduledJob.NextRun = null;
            }

            snapshot = new JobInfo(scheduledJob);
        }

        return new JobExecutionContext(snapshot, scheduledFor);
    }

    /// <summary>
    /// 执行同步任务
    /// </summary>
    /// <param name="scheduledJob">要执行的任务</param>
    /// <param name="executionContext">本次执行的上下文</param>
    private void ExecuteJob(ScheduledJob scheduledJob, JobExecutionContext executionContext)
    {
        _logger.LogDebug(
            "开始执行任务: {JobName} (类型: {JobType})",
            scheduledJob.Name,
            scheduledJob.JobType.Name
        );

        var startTimestamp = _timeProvider.GetTimestamp();
        var history = new JobExecutionHistory
        {
            ExecutedAt = _timeProvider.GetUtcNow()
        };

        try
        {
            // 让任务(含其构造函数)能通过 JobExecutionContext.Current 读到本次执行的信息
            using var contextScope = JobExecutionContext.Enter(executionContext);

            // 创建作用域(临时的服务容器)
            using var scope = _serviceProvider.CreateScope();

            // 从 DI 容器获取任务实例
            var jobInstance = scope.ServiceProvider.GetRequiredService(scheduledJob.JobType);

            // 转换为 IJob 接口类型
            var job = (IJob)jobInstance;

            // 执行任务
            job.Execute();

            var elapsed = _timeProvider.GetElapsedTime(startTimestamp);

            // 记录成功
            history.Success = true;
            history.Duration = elapsed;

            _logger.LogInformation(
                "任务执行成功: {JobName}, 耗时: {Elapsed:0.00}ms",
                scheduledJob.Name,
                elapsed.TotalMilliseconds
            );
        }
        catch (Exception ex)
        {
            var elapsed = _timeProvider.GetElapsedTime(startTimestamp);

            // 记录失败
            history.Success = false;
            history.Duration = elapsed;
            history.ErrorMessage = ex.Message;
            history.StackTrace = ex.StackTrace;

            // 捕获所有异常, 记录但不中断调度
            _logger.LogError(
                ex,
                "任务执行失败: {JobName}, 耗时: {Elapsed:0.00}ms",
                scheduledJob.Name,
                elapsed.TotalMilliseconds
            );
        }
        finally
        {
            // 无论成功或失败, 均更新最后执行时间(与查询方的 _lock 保护一致, 避免撕裂读)
            lock (_lock)
            {
                scheduledJob.LastRun = _timeProvider.GetUtcNow();
            }

            // 记录执行历史
            scheduledJob.RecordExecution(history);
        }
    }

    /// <summary>
    /// 执行异步任务
    /// </summary>
    /// <param name="scheduledJob">要执行的任务</param>
    /// <param name="executionContext">本次执行的上下文</param>
    private async Task ExecuteJobAsync(ScheduledJob scheduledJob, JobExecutionContext executionContext)
    {
        _logger.LogDebug(
            "开始执行异步任务: {JobName} (类型: {JobType})",
            scheduledJob.Name,
            scheduledJob.JobType.Name
        );

        var startTimestamp = _timeProvider.GetTimestamp();
        var history = new JobExecutionHistory
        {
            ExecutedAt = _timeProvider.GetUtcNow()
        };

        try
        {
            // 让任务(含其构造函数)能通过 JobExecutionContext.Current 读到本次执行的信息
            using var contextScope = JobExecutionContext.Enter(executionContext);

            // 创建异步作用域, 兼容仅实现 IAsyncDisposable 的 Scoped 服务
            await using var scope = _serviceProvider.CreateAsyncScope();

            // 从 DI 容器获取任务实例
            var jobInstance = scope.ServiceProvider.GetRequiredService(scheduledJob.JobType);

            // 转换为 IAsyncJob 接口类型
            var job = (IAsyncJob)jobInstance;

            // 异步执行任务
            await job.ExecuteAsync();

            var elapsed = _timeProvider.GetElapsedTime(startTimestamp);

            // 记录成功
            history.Success = true;
            history.Duration = elapsed;

            _logger.LogInformation(
                "异步任务执行成功: {JobName}, 耗时: {Elapsed:0.00}ms",
                scheduledJob.Name,
                elapsed.TotalMilliseconds
            );
        }
        catch (Exception ex)
        {
            var elapsed = _timeProvider.GetElapsedTime(startTimestamp);

            // 记录失败
            history.Success = false;
            history.Duration = elapsed;
            history.ErrorMessage = ex.Message;
            history.StackTrace = ex.StackTrace;

            // 捕获所有异常, 记录但不中断调度
            _logger.LogError(
                ex,
                "异步任务执行失败: {JobName}, 耗时: {Elapsed:0.00}ms",
                scheduledJob.Name,
                elapsed.TotalMilliseconds
            );
        }
        finally
        {
            // 无论成功或失败, 均更新最后执行时间(与查询方的 _lock 保护一致, 避免撕裂读)
            lock (_lock)
            {
                scheduledJob.LastRun = _timeProvider.GetUtcNow();
            }

            // 记录执行历史
            scheduledJob.RecordExecution(history);
        }
    }

    #endregion

    #region 私有方法 - 辅助工具

    /// <summary>
    /// 安全取消指定的取消令牌源(忽略已释放场景)
    /// </summary>
    private static void CancelSafely(CancellationTokenSource? cts)
    {
        if (cts == null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 目标循环恰好已自然退出并释放了自身的 CTS
        }
    }

    /// <summary>
    /// 等待直到指定时间(自动分片, 支持任意长间隔)
    /// </summary>
    /// <remarks>
    /// 单次最多等待 1 天, 避免 Task.Delay 约 49.7 天的单次上限;
    /// 分片期间每次醒来都会重新计算剩余时间, 对系统时钟调整也具有自适应性。
    /// </remarks>
    /// <param name="target">目标时间(UTC 瞬时)</param>
    /// <param name="timeProvider">时间提供器</param>
    /// <param name="cancellationToken">取消令牌</param>
    internal static async Task WaitUntilAsync(
        DateTimeOffset target,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            var remaining = target - timeProvider.GetUtcNow();

            if (remaining <= TimeSpan.Zero)
            {
                return;
            }

            var chunk = remaining > TimeSpan.FromDays(1) ? TimeSpan.FromDays(1) : remaining;
            await Task.Delay(chunk, timeProvider, cancellationToken);
        }
    }

    /// <summary>
    /// 创建所有任务的快照
    /// </summary>
    /// <remarks>
    /// 调用方必须持有调度器的内部锁, 以保证快照是同一时刻的一致视图。
    /// </remarks>
    /// <returns>按注册顺序排列的任务快照</returns>
    private JobInfo[] SnapshotJobs()
    {
        var snapshot = new JobInfo[_jobs.Count];

        for (int i = 0; i < _jobs.Count; i++)
        {
            snapshot[i] = new JobInfo(_jobs[i]);
        }

        return snapshot;
    }

    #endregion
}