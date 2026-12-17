namespace Lunarium.Scheduler.Models;

/// <summary>
/// 任务所属互斥组已有任务正在执行时的处理策略
/// </summary>
public enum JobBusyPolicy
{
    /// <summary>
    /// 忽略冲突: 不持有互斥门, 直接与其他任务并发执行(默认值, 与旧版本行为一致)
    /// </summary>
    Ignore = 0,

    /// <summary>
    /// 跳过本次调度: 本次不执行, 也不占用互斥门
    /// </summary>
    Skip = 1,

    /// <summary>
    /// 等待互斥门空闲后再执行。
    /// 等待可被 <see cref="JobOptions.WaitTimeout"/> 超时终止,
    /// 也会随调度器停止或任务移除而取消。
    /// </summary>
    Wait = 2
}
