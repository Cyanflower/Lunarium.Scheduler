namespace Lunarium.Scheduler.Models;

/// <summary>
/// 单次任务执行的上下文, 供任务在执行期间读取自身信息与下次执行时间
/// </summary>
/// <remarks>
/// <para>
/// 在任务的 <c>Execute</c> / <c>ExecuteAsync</c> 内(含构造函数与后续 <c>await</c> 调用链)通过
/// <see cref="Current"/> 获取当前上下文; 不在任务执行期间时该属性为 null。
/// </para>
/// <para>
/// 上下文基于 <see cref="AsyncLocal{T}"/> 传递: 会随 <c>await</c>、<c>Task.Run</c> 等流向派生任务,
/// 但本次执行结束后即失效, 不会泄漏到该任务的下一次执行或其它任务。
/// 若需要在执行结束后继续使用某些信息, 请在任务内自行保存所需字段。
/// </para>
/// </remarks>
public sealed class JobExecutionContext
{
    private static readonly AsyncLocal<JobExecutionContext?> CurrentContext = new();

    /// <summary>
    /// 当前执行中的任务上下文; 不在任务执行期间时为 null
    /// </summary>
    public static JobExecutionContext? Current => CurrentContext.Value;

    /// <summary>
    /// 创建一次任务执行的上下文
    /// </summary>
    /// <param name="job">执行开始时采集的任务信息快照</param>
    /// <param name="scheduledFor">本次执行的计划时间(UTC 瞬时)</param>
    internal JobExecutionContext(JobInfo job, DateTimeOffset scheduledFor)
    {
        Job = job;
        ScheduledFor = scheduledFor;
    }

    /// <summary>
    /// 本次执行开始时采集的任务信息快照
    /// </summary>
    /// <remarks>
    /// <see cref="JobInfo.IsExecuting"/> 一定为 true;
    /// <see cref="JobInfo.NextRun"/> 已推进到本次之后的下一次执行时间(任务执行耗时超过调度间隔时不会再次跳转)。
    /// </remarks>
    public JobInfo Job { get; }

    /// <summary>
    /// 本次执行对应的计划时间(UTC 瞬时), 即 Cron 表达式命中的那个时刻
    /// </summary>
    /// <remarks>
    /// 与 <see cref="DateTimeOffset.UtcNow"/> 的差值即本次调度的延迟(通常为数百毫秒以内的定时器误差,
    /// 或互斥组等待导致的延迟)。
    /// </remarks>
    public DateTimeOffset ScheduledFor { get; }

    /// <summary>
    /// 任务名称, 等价于 <see cref="JobInfo.Name"/>
    /// </summary>
    public string Name => Job.Name;

    /// <summary>
    /// 设置当前异步流的上下文, 返回的对象释放时恢复上一层上下文(支持嵌套执行)
    /// </summary>
    /// <param name="context">本次执行的上下文</param>
    /// <returns>用于恢复上一层上下文的可释放对象</returns>
    internal static IDisposable Enter(JobExecutionContext context)
    {
        var previous = CurrentContext.Value;
        CurrentContext.Value = context;
        return new Scope(previous);
    }

    /// <summary>
    /// 恢复上一层上下文的作用域
    /// </summary>
    private sealed class Scope : IDisposable
    {
        private readonly JobExecutionContext? _previous;
        private bool _disposed;

        public Scope(JobExecutionContext? previous)
        {
            _previous = previous;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            CurrentContext.Value = _previous;
        }
    }
}
