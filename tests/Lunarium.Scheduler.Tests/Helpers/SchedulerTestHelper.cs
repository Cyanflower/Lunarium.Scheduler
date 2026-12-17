// Copyright 2026 Cyanflower
//
// Licensed under the Apache License, Version 2.0 (the "License");
// you may not use this file except in compliance with the License.
// You may obtain a copy of the License at
//
//     http://www.apache.org/licenses/LICENSE-2.0
//
// Unless required by applicable law or agreed to in writing, software
// distributed under the License is distributed on an "AS IS" BASIS,
// WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
// See the License for the specific language governing permissions and
// limitations under the License.

namespace Lunarium.Scheduler.Tests.Helpers;

/// <summary>
/// 可追踪计时器注册次数的 FakeTimeProvider。
/// 允许测试在推进时间前精确等待后台循环完成 Task.Delay / WaitAsync 计时器注册，消除时序竞争与裸 Sleep。
/// </summary>
public sealed class TrackingFakeTimeProvider : FakeTimeProvider
{
    private readonly object _lock = new();
    private int _createdTimerCount;
    private readonly List<TimeSpan> _createdDueTimes = new();
    private readonly List<(Func<bool> Condition, TaskCompletionSource Tcs)> _waiters = new();

    public TrackingFakeTimeProvider(DateTimeOffset startDateTime)
        : base(startDateTime)
    {
    }

    public int CreatedTimerCount
    {
        get
        {
            lock (_lock)
            {
                return _createdTimerCount;
            }
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = base.CreateTimer(callback, state, dueTime, period);

        lock (_lock)
        {
            _createdTimerCount++;
            _createdDueTimes.Add(dueTime);
            for (int i = _waiters.Count - 1; i >= 0; i--)
            {
                if (_waiters[i].Condition())
                {
                    _waiters[i].Tcs.TrySetResult();
                    _waiters.RemoveAt(i);
                }
            }
        }

        return timer;
    }

    /// <summary>
    /// 等待已创建的计时器总数至少达到 <paramref name="minCount"/>
    /// </summary>
    public Task WaitForTimersAsync(int minCount, TimeSpan? timeout = null)
        => WaitForConditionLockedAsync(() => _createdTimerCount >= minCount, timeout);

    /// <summary>
    /// 等待出现指定 <paramref name="dueTime"/> 的计时器（可选从指定历史计数之后匹配）
    /// </summary>
    public Task WaitForTimerWithDueTimeAsync(TimeSpan dueTime, int afterCount = 0, TimeSpan? timeout = null)
        => WaitForConditionLockedAsync(
            () => _createdDueTimes.Skip(afterCount).Any(d => d == dueTime),
            timeout);

    private Task WaitForConditionLockedAsync(Func<bool> condition, TimeSpan? timeout)
    {
        TaskCompletionSource tcs;
        lock (_lock)
        {
            if (condition())
            {
                return Task.CompletedTask;
            }

            tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add((condition, tcs));
        }

        return tcs.Task.WaitAsync(timeout ?? TimeSpan.FromSeconds(5));
    }
}

/// <summary>
/// 调度器测试公共工厂与确定性等待辅助
/// </summary>
public static class SchedulerTestHelper
{
    /// <summary>
    /// 固定的中性 UTC 基准时间（非闰年、非跨年、非 DST 切换日：2026-06-15 10:00:00 UTC）
    /// </summary>
    public static readonly DateTimeOffset DefaultStartUtc = new(2026, 6, 15, 10, 0, 0, TimeSpan.Zero);

    public static TrackingFakeTimeProvider CreateFakeTime(DateTimeOffset? startUtc = null)
        => new(startUtc ?? DefaultStartUtc);

    /// <summary>
    /// 等待异步条件成立（用于观察如 IsExecuting 复位、历史写入等在任务回调之后异步发生的状态收敛）
    /// </summary>
    public static async Task WaitUntilConditionAsync(
        Func<bool> condition,
        TimeSpan? timeout = null,
        string? because = null)
    {
        var deadline = DateTimeOffset.UtcNow + (timeout ?? TimeSpan.FromSeconds(5));
        while (!condition())
        {
            if (DateTimeOffset.UtcNow >= deadline)
            {
                throw new TimeoutException($"等待条件超时{(because != null ? $": {because}" : string.Empty)}");
            }

            await Task.Delay(5);
        }
    }

    public static (ServiceProvider Provider, JobController<TTag> Controller) CreateSyncProvider<TTag>()
    {
        var controller = new JobController<TTag>();
        var provider = new ServiceCollection()
            .AddSingleton(controller)
            .AddTransient<ControlledSyncJob<TTag>>()
            .BuildServiceProvider();
        return (provider, controller);
    }

    public static (ServiceProvider Provider, JobController<TTag> Controller) CreateAsyncProvider<TTag>()
    {
        var controller = new JobController<TTag>();
        var provider = new ServiceCollection()
            .AddSingleton(controller)
            .AddTransient<ControlledAsyncJob<TTag>>()
            .BuildServiceProvider();
        return (provider, controller);
    }
}
