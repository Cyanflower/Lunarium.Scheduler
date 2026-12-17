using System.Text;

using Lunarium.Scheduler.Interfaces;

namespace Lunarium.Scheduler.Models;

/// <summary>
/// 任务执行模式
/// </summary>
public enum JobExecutionMode
{
    /// <summary>
    /// 未知模式(调度器不会产生该值, 仅用于兼容反序列化或未来扩展)
    /// </summary>
    Unknown = 0,

    /// <summary>
    /// 异步任务, 实现 <see cref="IAsyncJob"/>
    /// </summary>
    Async = 1,

    /// <summary>
    /// 同步任务, 实现 <see cref="IJob"/>
    /// </summary>
    Sync = 2
}

/// <summary>
/// 任务所属互斥组的配置快照
/// </summary>
/// <remarks>
/// 只有设置了互斥组名的任务才会有该对象, 见 <see cref="JobInfo.Group"/>。
/// 未参与互斥组的任务, 其优先级与占用策略不会生效。
/// </remarks>
public sealed class JobGroupInfo
{
    /// <summary>
    /// 创建一个互斥组配置快照
    /// </summary>
    /// <param name="name">互斥组名</param>
    /// <param name="priority">优先级</param>
    /// <param name="busyPolicy">占用策略</param>
    /// <param name="waitTimeout">等待超时</param>
    internal JobGroupInfo(string name, int priority, JobBusyPolicy busyPolicy, TimeSpan? waitTimeout)
    {
        Name = name;
        Priority = priority;
        BusyPolicy = busyPolicy;
        WaitTimeout = waitTimeout;
    }

    /// <summary>
    /// 互斥组名
    /// </summary>
    public string Name { get; }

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
}

/// <summary>
/// 任务信息的只读强类型快照
/// </summary>
/// <remarks>
/// <para>
/// 通过 <see cref="LunariumScheduler.GetJob{TJob}"/>、<see cref="LunariumScheduler.GetJob(string)"/>
/// 或 <see cref="LunariumScheduler.GetJobs"/> 获得。快照在调度器锁内一次性采集, 与调度器内部状态完全隔离,
/// 之后调度器的状态变化不会反映到已创建的快照上。
/// </para>
/// <para>
/// <see cref="SuccessCount"/>、<see cref="FailureCount"/> 与 <see cref="History"/> 只覆盖保留窗口内的记录
/// (最多 10 次), 不是任务自注册以来的累计值。
/// </para>
/// </remarks>
public sealed class JobInfo
{
    /// <summary>
    /// 从调度器内部的任务对象创建快照
    /// </summary>
    /// <remarks>
    /// 调用方必须持有调度器的内部锁, 以保证 <see cref="NextRun"/> 与 <see cref="LastRun"/> 的读取一致。
    /// </remarks>
    /// <param name="job">要采集快照的任务对象</param>
    internal JobInfo(ScheduledJob job)
    {
        Name = job.Name ?? string.Empty;
        JobType = job.JobType;
        Cron = job.Cron;
        ExecutionMode = job.IsAsync ? JobExecutionMode.Async : JobExecutionMode.Sync;
        TimeZone = job.TimeZone;
        NextRun = job.NextRun;
        LastRun = job.LastRun;
        IsScheduled = job.LoopTask is { IsCompleted: false };
        IsExecuting = job.IsRunning;

        if (!string.IsNullOrEmpty(job.Group))
        {
            Group = new JobGroupInfo(job.Group, job.Priority, job.BusyPolicy, job.WaitTimeout);
        }

        SkippedCount = job.SkippedCount;
        LastSkippedAt = job.LastSkippedAt;
        LastSkipReason = job.LastSkipReason;

        // 深拷贝执行历史, 快照与调度器内部记录互不影响
        var source = job.GetHistory();
        var copies = new JobExecutionHistory[source.Count];
        var index = 0;
        foreach (var record in source)
        {
            copies[index++] = new JobExecutionHistory
            {
                ExecutedAt = record.ExecutedAt,
                Duration = record.Duration,
                Success = record.Success,
                ErrorMessage = record.ErrorMessage,
                StackTrace = record.StackTrace
            };
        }

        History = copies;
        SuccessCount = copies.Count(h => h.Success);
        FailureCount = copies.Length - SuccessCount;
        LastExecution = copies.Length > 0 ? copies[^1] : null;
    }

    /// <summary>
    /// 任务名称(未显式指定时为任务类型名)
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// 任务类型
    /// </summary>
    public Type JobType { get; }

    /// <summary>
    /// 注册时使用的 Cron 表达式原始字符串
    /// </summary>
    /// <remarks>
    /// 保留注册时的写法, 不会被规范化为 Cronos 的内部表示。
    /// </remarks>
    public string Cron { get; }

    /// <summary>
    /// 任务执行模式(同步/异步)
    /// </summary>
    public JobExecutionMode ExecutionMode { get; }

    /// <summary>
    /// 任务 Cron 时区
    /// </summary>
    public TimeZoneInfo TimeZone { get; }

    /// <summary>
    /// 下次执行时间(UTC 瞬时), 尚未调度时为 null
    /// </summary>
    /// <remarks>
    /// 需要本地时间时使用 <see cref="TimeZoneInfo.ConvertTime(DateTimeOffset, TimeZoneInfo)"/> 配合 <see cref="TimeZone"/> 转换。
    /// </remarks>
    public DateTimeOffset? NextRun { get; }

    /// <summary>
    /// 上次执行时间(UTC 瞬时), 从未执行时为 null
    /// </summary>
    public DateTimeOffset? LastRun { get; }

    /// <summary>
    /// 调度循环是否存活(调度器已启动且该任务的调度循环尚未结束)
    /// </summary>
    public bool IsScheduled { get; }

    /// <summary>
    /// 采集快照时该任务是否正在执行
    /// </summary>
    public bool IsExecuting { get; }

    /// <summary>
    /// 互斥组配置, 未参与互斥组时为 null
    /// </summary>
    public JobGroupInfo? Group { get; }

    /// <summary>
    /// 被跳过的调度次数(上一次执行未结束、互斥组被占用、等待超时等)
    /// </summary>
    public int SkippedCount { get; }

    /// <summary>
    /// 最近一次被跳过的时间, 从未跳过时为 null
    /// </summary>
    public DateTimeOffset? LastSkippedAt { get; }

    /// <summary>
    /// 最近一次被跳过的原因, 从未跳过时为 null
    /// </summary>
    public string? LastSkipReason { get; }

    /// <summary>
    /// 保留窗口内执行成功的次数(最多 10 次, 非累计值)
    /// </summary>
    public int SuccessCount { get; }

    /// <summary>
    /// 保留窗口内执行失败的次数(最多 10 次, 非累计值)
    /// </summary>
    public int FailureCount { get; }

    /// <summary>
    /// 最近一次执行记录, 没有执行记录时为 null
    /// </summary>
    public JobExecutionHistory? LastExecution { get; }

    /// <summary>
    /// 执行历史记录(最近 10 次, 时间早的在前), 是调度器内部记录的深拷贝
    /// </summary>
    public IReadOnlyList<JobExecutionHistory> History { get; }

    /// <summary>
    /// 返回任务信息的可读文本, 内容与 <see cref="LunariumScheduler.GetJobInfo{TJob}"/> 的输出一致
    /// </summary>
    /// <returns>多行文本</returns>
    public override string ToString()
    {
        var sb = new StringBuilder();

        sb.AppendLine($"任务名称: {Name}");
        sb.AppendLine($"任务类型: {JobType.Name}");
        sb.AppendLine($"Cron 表达式: {Cron}");
        sb.AppendLine($"任务模式: {DescribeExecutionMode(ExecutionMode)}");
        sb.AppendLine($"时区: {TimeZone.Id} ({TimeZone.StandardName})");

        if (NextRun.HasValue)
        {
            var localNextRun = TimeZoneInfo.ConvertTime(NextRun.Value, TimeZone);
            sb.AppendLine($"下次执行 (UTC): {NextRun.Value:yyyy-MM-dd HH:mm:ss zzz}");
            sb.AppendLine($"下次执行 (本地): {localNextRun:yyyy-MM-dd HH:mm:ss zzz}");
        }
        else
        {
            sb.AppendLine("下次执行: 未调度");
        }

        if (LastRun.HasValue)
        {
            var localLastRun = TimeZoneInfo.ConvertTime(LastRun.Value, TimeZone);
            sb.AppendLine($"上次执行 (UTC): {LastRun.Value:yyyy-MM-dd HH:mm:ss zzz}");
            sb.AppendLine($"上次执行 (本地): {localLastRun:yyyy-MM-dd HH:mm:ss zzz}");
        }
        else
        {
            sb.AppendLine("上次执行: 从未执行");
        }

        sb.AppendLine($"运行状态: {(IsScheduled ? "已调度" : "未调度")}");
        sb.AppendLine($"是否正在执行: {(IsExecuting ? "是" : "否")}");

        // 互斥组配置(仅在参与互斥时显示)
        if (Group != null)
        {
            sb.AppendLine($"互斥组: {Group.Name}");
            sb.AppendLine($"优先级: {Group.Priority}");
            sb.AppendLine($"占用策略: {DescribeBusyPolicy(Group.BusyPolicy)}");
            if (Group.WaitTimeout.HasValue)
            {
                sb.AppendLine($"等待超时: {Group.WaitTimeout.Value.TotalSeconds:0.##} 秒");
            }
        }

        // 跳过统计(仅在发生过跳过时显示)
        if (SkippedCount > 0)
        {
            sb.AppendLine($"跳过次数: {SkippedCount}");
            sb.AppendLine($"最近跳过: {LastSkippedAt:yyyy-MM-dd HH:mm:ss zzz} ({LastSkipReason})");
        }

        if (History.Count > 0)
        {
            sb.AppendLine($"执行历史记录数: {History.Count}");
            sb.AppendLine($"成功次数: {SuccessCount}");
            sb.AppendLine($"失败次数: {FailureCount}");

            if (LastExecution != null)
            {
                sb.AppendLine("最近一次执行:");
                sb.AppendLine($"  时间: {LastExecution.ExecutedAt:yyyy-MM-dd HH:mm:ss zzz}");
                sb.AppendLine($"  结果: {(LastExecution.Success ? "成功" : "失败")}");
                sb.AppendLine($"  耗时: {LastExecution.Duration.TotalMilliseconds:0.00}ms");
                if (!LastExecution.Success && !string.IsNullOrEmpty(LastExecution.ErrorMessage))
                {
                    sb.AppendLine($"  错误: {LastExecution.ErrorMessage}");
                }
            }
        }
        else
        {
            sb.AppendLine("执行历史: 无");
        }

        return sb.ToString();
    }

    /// <summary>
    /// 获取执行模式的中文描述
    /// </summary>
    /// <param name="mode">执行模式</param>
    /// <returns>中文描述</returns>
    private static string DescribeExecutionMode(JobExecutionMode mode)
    {
        return mode switch
        {
            JobExecutionMode.Async => "异步",
            JobExecutionMode.Sync => "同步",
            _ => "未知"
        };
    }

    /// <summary>
    /// 获取占用策略的中文描述
    /// </summary>
    /// <param name="policy">占用策略</param>
    /// <returns>中文描述</returns>
    private static string DescribeBusyPolicy(JobBusyPolicy policy)
    {
        return policy switch
        {
            JobBusyPolicy.Skip => "跳过",
            JobBusyPolicy.Wait => "等待",
            _ => "忽略(并发执行)"
        };
    }
}
