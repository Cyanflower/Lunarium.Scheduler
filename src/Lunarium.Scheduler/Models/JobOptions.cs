namespace Lunarium.Scheduler.Models;

/// <summary>
/// 任务调度选项: 互斥组、优先级与占用策略
/// </summary>
/// <remarks>
/// 未设置 <see cref="Group"/> 的任务不参与任何互斥组, 行为与旧版本完全一致。
/// </remarks>
public sealed class JobOptions
{
    /// <summary>
    /// 任务名称(可选), 未指定时使用任务类型名
    /// </summary>
    public string? Name { get; set; }

    /// <summary>
    /// 任务时区(可选), 未指定时使用 UTC
    /// </summary>
    public TimeZoneInfo? TimeZone { get; set; }

    /// <summary>
    /// 互斥组名(可选)。同名任务分组之间不会同时执行; 留空表示不参与互斥组
    /// </summary>
    public string? Group { get; set; }

    /// <summary>
    /// 优先级, 数值越大优先级越高(默认为 0)。
    /// 高优先级任务不会因为组内已有低优先级任务在执行而被挡住, 始终可以直接进入
    /// </summary>
    public int Priority { get; set; }

    /// <summary>
    /// 互斥组已被占用时的处理策略, 默认为 <see cref="JobBusyPolicy.Ignore"/>
    /// </summary>
    public JobBusyPolicy BusyPolicy { get; set; } = JobBusyPolicy.Ignore;

    /// <summary>
    /// <see cref="JobBusyPolicy.Wait"/> 策略下的最长等待时间, null 表示一直等待(默认)
    /// </summary>
    /// <remarks>
    /// 无限等待只依靠调度器停止或任务移除时的取消来解除。如果组内任务可能长时间占用,
    /// 建议设置超时, 避免该任务长期得不到执行机会。
    /// </remarks>
    public TimeSpan? WaitTimeout { get; set; }
}
