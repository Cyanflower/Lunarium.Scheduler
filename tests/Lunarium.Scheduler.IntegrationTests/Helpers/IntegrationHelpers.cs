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

using System.Collections.Concurrent;

namespace Lunarium.Scheduler.IntegrationTests.Helpers;

/// <summary>
/// 集成测试用确定性时钟包装器，用于触发真实 DI / Host / 私有容器中的调度执行
/// </summary>
public sealed class IntegrationFakeTimeProvider : FakeTimeProvider
{
    private readonly object _lock = new();
    private int _timerCount;
    private readonly List<(int Target, TaskCompletionSource Tcs)> _waiters = new();

    public IntegrationFakeTimeProvider(DateTimeOffset? startUtc = null)
        : base(startUtc ?? new DateTimeOffset(2026, 6, 15, 10, 0, 0, TimeSpan.Zero))
    {
    }

    public int CreatedTimerCount
    {
        get
        {
            lock (_lock)
            {
                return _timerCount;
            }
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = base.CreateTimer(callback, state, dueTime, period);
        lock (_lock)
        {
            _timerCount++;
            for (int i = _waiters.Count - 1; i >= 0; i--)
            {
                if (_timerCount >= _waiters[i].Target)
                {
                    _waiters[i].Tcs.TrySetResult();
                    _waiters.RemoveAt(i);
                }
            }
        }
        return timer;
    }

    public Task WaitForTimersAsync(int minCount, TimeSpan? timeout = null)
    {
        TaskCompletionSource tcs;
        lock (_lock)
        {
            if (_timerCount >= minCount)
            {
                return Task.CompletedTask;
            }
            tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add((minCount, tcs));
        }
        return tcs.Task.WaitAsync(timeout ?? TimeSpan.FromSeconds(5));
    }
}

public static class IntegrationWaitHelper
{
    public static async Task WaitUntilAsync(Func<bool> condition, TimeSpan? timeout = null)
    {
        var deadline = DateTimeOffset.UtcNow + (timeout ?? TimeSpan.FromSeconds(5));
        while (!condition())
        {
            if (DateTimeOffset.UtcNow >= deadline)
            {
                throw new TimeoutException("集成测试等待条件收敛超时");
            }
            await Task.Delay(5);
        }
    }
}

public sealed class LifetimeAuditLog
{
    public ConcurrentQueue<string> Events { get; } = new();
    public int CompletedExecutions => Events.Count(e => e.StartsWith("exec:", StringComparison.Ordinal));
}

public sealed class AuditedScopedRepository(LifetimeAuditLog log) : IDisposable
{
    public Guid InstanceId { get; } = Guid.NewGuid();
    public void Record(string tag) => log.Events.Enqueue($"repo:{tag}:{InstanceId:N}");
    public void Dispose() => log.Events.Enqueue($"dispose-sync:{InstanceId:N}");
}

public sealed class AuditedAsyncScopedResource(LifetimeAuditLog log) : IAsyncDisposable
{
    public Guid InstanceId { get; } = Guid.NewGuid();
    public ValueTask DisposeAsync()
    {
        log.Events.Enqueue($"dispose-async:{InstanceId:N}");
        return ValueTask.CompletedTask;
    }
}

public sealed class AuditedScopedService(
    AuditedScopedRepository repo,
    ILogger<AuditedScopedService> logger)
{
    public Guid RepoId => repo.InstanceId;
    public void DoWork(string jobName)
    {
        logger.LogInformation("ScopedService executing for {Job}", jobName);
        repo.Record(jobName);
    }
}

public sealed class ComplexScopedAsyncJob(
    AuditedScopedService service,
    AuditedAsyncScopedResource asyncResource,
    LifetimeAuditLog log) : IAsyncJob
{
    public async Task ExecuteAsync()
    {
        await Task.Yield();
        service.DoWork(JobExecutionContext.Current?.Name ?? nameof(ComplexScopedAsyncJob));
        log.Events.Enqueue($"exec:{service.RepoId:N}:{asyncResource.InstanceId:N}");
    }
}

public sealed class SingletonCounterJob : IJob
{
    private int _runs;
    public int Runs => Volatile.Read(ref _runs);
    public void Execute() => Interlocked.Increment(ref _runs);
}

public sealed class TransientInstanceJob(ConcurrentBag<Guid> seenInstances) : IJob
{
    private readonly Guid _id = Guid.NewGuid();
    public void Execute() => seenInstances.Add(_id);
}

public sealed class BrokenDependencyJob(IDisposable unregisteredDependency) : IJob
{
    public void Execute() => _ = unregisteredDependency;
}
