using Lunarium.Scheduler.Models;

namespace Lunarium.Scheduler.Internal;

/// <summary>
/// 进入互斥门的结果类型
/// </summary>
internal enum JobGateOutcome
{
    /// <summary>已获得互斥门, 使用完毕后必须释放</summary>
    Acquired,

    /// <summary>按 Ignore 策略不持门, 直接执行</summary>
    NotHeld,

    /// <summary>按 Skip 策略跳过本次执行</summary>
    Skipped,

    /// <summary>等待空闲超时, 跳过本次执行</summary>
    TimedOut,

    /// <summary>等待期间被取消(调度器停止或任务被移除)</summary>
    Canceled
}

/// <summary>
/// 进入互斥门的结果
/// </summary>
internal readonly struct JobGateResult
{
    /// <summary>
    /// 创建结果
    /// </summary>
    /// <param name="outcome">结果类型</param>
    /// <param name="lease">需要释放的租约, 仅 <see cref="JobGateOutcome.Acquired"/> 时有值</param>
    public JobGateResult(JobGateOutcome outcome, IDisposable? lease)
    {
        Outcome = outcome;
        Lease = lease;
    }

    /// <summary>
    /// 结果类型
    /// </summary>
    public JobGateOutcome Outcome { get; }

    /// <summary>
    /// 需要释放的租约
    /// </summary>
    public IDisposable? Lease { get; }
}

/// <summary>
/// 按互斥组共享的优先级门。
/// </summary>
/// <remarks>
/// 规则:
/// 1. 门空闲时任意任务都可以进入并持有门;
/// 2. 门被占用时, 优先级高于当前所有持有者的任务仍可进入(不抢占, 只是并行);
/// 3. 其余任务按策略跳过、排队等待或忽略冲突直接执行。
/// 所有状态变更都在 <c>_lock</c> 内完成, 等待通过 <see cref="TaskCompletionSource{TResult}"/> 在锁外完成。
/// </remarks>
internal sealed class JobGroupGate
{
    /// <summary>
    /// 时间提供器(默认使用系统时钟, 测试时可注入 FakeTimeProvider)
    /// </summary>
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// 保护门状态的锁
    /// </summary>
    private readonly object _lock = new object();

    /// <summary>
    /// 创建互斥门
    /// </summary>
    /// <param name="timeProvider">时间提供器(可选, 默认使用系统时钟)</param>
    public JobGroupGate(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// 正在持有门的任务数量(按优先级分组)
    /// </summary>
    private readonly Dictionary<int, int> _activeByPriority = new Dictionary<int, int>();

    /// <summary>
    /// 等待进入门的任务队列(按优先级降序, 同优先级先到先得)
    /// </summary>
    private readonly List<Waiter> _waiters = new List<Waiter>();

    /// <summary>
    /// 尝试进入互斥门
    /// </summary>
    /// <param name="priority">任务优先级</param>
    /// <param name="policy">组被占用时的策略</param>
    /// <param name="waitTimeout">等待超时, null 表示一直等待</param>
    /// <param name="cancellationToken">取消令牌</param>
    /// <returns>进入结果</returns>
    public async Task<JobGateResult> EnterAsync(
        int priority,
        JobBusyPolicy policy,
        TimeSpan? waitTimeout,
        CancellationToken cancellationToken)
    {
        Waiter? pending = null;

        lock (_lock)
        {
            if (CanEnter(priority))
            {
                return new JobGateResult(JobGateOutcome.Acquired, Take(priority));
            }

            switch (policy)
            {
                case JobBusyPolicy.Ignore:
                    return new JobGateResult(JobGateOutcome.NotHeld, null);

                case JobBusyPolicy.Wait:
                    pending = new Waiter(priority);
                    InsertWaiter(pending);
                    break;

                default:
                    return new JobGateResult(JobGateOutcome.Skipped, null);
            }
        }

        var waiter = pending!;

        try
        {
            if (waitTimeout.HasValue)
            {
                await waiter.Completion.Task
                    .WaitAsync(waitTimeout.Value, _timeProvider, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                await waiter.Completion.Task
                    .WaitAsync(cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        catch (TimeoutException)
        {
            return ResolveWaiter(waiter, JobGateOutcome.TimedOut);
        }
        catch (OperationCanceledException)
        {
            return ResolveWaiter(waiter, JobGateOutcome.Canceled);
        }

        return new JobGateResult(JobGateOutcome.Acquired, waiter.Lease);
    }

    /// <summary>
    /// 处理超时/取消与放行同时发生的竞争: 已放行则优先按放行处理, 避免门计数泄漏
    /// </summary>
    /// <param name="waiter">等待者</param>
    /// <param name="fallback">未放行时返回的结果类型</param>
    /// <returns>进入结果</returns>
    private JobGateResult ResolveWaiter(Waiter waiter, JobGateOutcome fallback)
    {
        lock (_lock)
        {
            if (waiter.Lease != null)
            {
                return new JobGateResult(JobGateOutcome.Acquired, waiter.Lease);
            }

            _waiters.Remove(waiter);

            return new JobGateResult(fallback, null);
        }
    }

    /// <summary>
    /// 释放一个门持有者, 并放行可进入的等待者
    /// </summary>
    /// <param name="priority">释放者优先级</param>
    private void Release(int priority)
    {
        lock (_lock)
        {
            if (_activeByPriority.TryGetValue(priority, out var count))
            {
                if (count > 1)
                {
                    _activeByPriority[priority] = count - 1;
                }
                else
                {
                    _activeByPriority.Remove(priority);
                }
            }

            // 按优先级依次放行: 门空闲, 或等待者优先级高于当前所有持有者时才可进入
            while (_waiters.Count > 0)
            {
                var next = _waiters[0];

                if (_activeByPriority.Count > 0 && next.Priority <= GetHighestActivePriority())
                {
                    break;
                }

                _waiters.RemoveAt(0);
                next.Admit(Take(next.Priority));
            }
        }
    }

    /// <summary>
    /// 判断指定优先级的任务能否立即进入(必须在锁内调用)
    /// </summary>
    /// <param name="priority">任务优先级</param>
    /// <returns>能否立即进入</returns>
    private bool CanEnter(int priority)
    {
        return _activeByPriority.Count == 0 || priority > GetHighestActivePriority();
    }

    /// <summary>
    /// 获取当前持有者中的最高优先级(必须在锁内调用)
    /// </summary>
    /// <returns>最高优先级, 无持有者时返回 <see cref="int.MinValue"/></returns>
    private int GetHighestActivePriority()
    {
        var highest = int.MinValue;

        foreach (var pair in _activeByPriority)
        {
            if (pair.Key > highest)
            {
                highest = pair.Key;
            }
        }

        return highest;
    }

    /// <summary>
    /// 占用一个名额并返回租约(必须在锁内调用)
    /// </summary>
    /// <param name="priority">任务优先级</param>
    /// <returns>释放时归还名额的租约</returns>
    private IDisposable Take(int priority)
    {
        if (_activeByPriority.TryGetValue(priority, out var count))
        {
            _activeByPriority[priority] = count + 1;
        }
        else
        {
            _activeByPriority[priority] = 1;
        }

        return new GateLease(this, priority);
    }

    /// <summary>
    /// 按优先级插入等待队列(必须在锁内调用)
    /// </summary>
    /// <param name="waiter">等待者</param>
    private void InsertWaiter(Waiter waiter)
    {
        var index = 0;

        while (index < _waiters.Count && _waiters[index].Priority >= waiter.Priority)
        {
            index++;
        }

        _waiters.Insert(index, waiter);
    }

    /// <summary>
    /// 等待者
    /// </summary>
    private sealed class Waiter
    {
        /// <summary>
        /// 创建等待者
        /// </summary>
        /// <param name="priority">任务优先级</param>
        public Waiter(int priority)
        {
            Priority = priority;
            Completion = new TaskCompletionSource<object?>(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
        }

        /// <summary>
        /// 任务优先级
        /// </summary>
        public int Priority { get; }

        /// <summary>
        /// 放行信号
        /// </summary>
        public TaskCompletionSource<object?> Completion { get; }

        /// <summary>
        /// 放行后得到的租约
        /// </summary>
        public IDisposable? Lease { get; private set; }

        /// <summary>
        /// 放行
        /// </summary>
        /// <param name="lease">分配到的租约</param>
        public void Admit(IDisposable lease)
        {
            Lease = lease;
            Completion.TrySetResult(null);
        }
    }

    /// <summary>
    /// 门名额租约, 释放时归还名额
    /// </summary>
    private sealed class GateLease : IDisposable
    {
        /// <summary>
        /// 所属门(释放后置空, 保证幂等)
        /// </summary>
        private JobGroupGate? _gate;

        /// <summary>
        /// 租约对应的优先级
        /// </summary>
        private readonly int _priority;

        /// <summary>
        /// 创建租约
        /// </summary>
        /// <param name="gate">所属门</param>
        /// <param name="priority">租约对应的优先级</param>
        public GateLease(JobGroupGate gate, int priority)
        {
            _gate = gate;
            _priority = priority;
        }

        /// <summary>
        /// 归还名额
        /// </summary>
        public void Dispose()
        {
            Interlocked.Exchange(ref _gate, null)?.Release(_priority);
        }
    }
}
