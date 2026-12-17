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

namespace Lunarium.Scheduler.Tests.Helpers;

// ── 泛型标记结构体，让同一调度器可注册多个相互独立的受控任务 ──────────────────
public readonly struct Tag1;
public readonly struct Tag2;
public readonly struct Tag3;
public readonly struct Tag4;
public readonly struct Tag5;
public readonly struct Tag6;
public readonly struct Tag7;
public readonly struct Tag8;
public readonly struct Tag9;
public readonly struct Tag10;
public readonly struct Tag11;
public readonly struct Tag12;

/// <summary>
/// 单次执行的观测控制器，支持自定义委托、计数、信号通知和上下文采集
/// </summary>
public sealed class JobController<TTag>
{
    private readonly SemaphoreSlim _executedSignal = new(0);
    private int _executionCount;
    private int _constructedCount;

    public Action? OnConstruct { get; set; }
    public Action? OnExecute { get; set; }
    public Func<Task>? OnExecuteAsync { get; set; }

    public int ExecutionCount => Volatile.Read(ref _executionCount);
    public int ConstructedCount => Volatile.Read(ref _constructedCount);
    public ConcurrentQueue<JobExecutionContext?> CapturedCtorContexts { get; } = new();
    public ConcurrentQueue<JobExecutionContext?> CapturedExecuteContexts { get; } = new();

    public void NotifyConstructed()
    {
        Interlocked.Increment(ref _constructedCount);
        CapturedCtorContexts.Enqueue(JobExecutionContext.Current);
        OnConstruct?.Invoke();
    }

    public void ExecuteSync()
    {
        CapturedExecuteContexts.Enqueue(JobExecutionContext.Current);
        try
        {
            OnExecute?.Invoke();
        }
        finally
        {
            Interlocked.Increment(ref _executionCount);
            _executedSignal.Release();
        }
    }

    public async Task ExecuteAsync()
    {
        CapturedExecuteContexts.Enqueue(JobExecutionContext.Current);
        try
        {
            if (OnExecuteAsync != null)
            {
                await OnExecuteAsync();
            }
        }
        finally
        {
            Interlocked.Increment(ref _executionCount);
            _executedSignal.Release();
        }
    }

    public async Task WaitForExecutionAsync(int expectedTotal = 1, TimeSpan? timeout = null)
    {
        var deadline = timeout ?? TimeSpan.FromSeconds(5);
        using var cts = new CancellationTokenSource(deadline);
        while (ExecutionCount < expectedTotal)
        {
            await _executedSignal.WaitAsync(cts.Token);
        }
    }
}

/// <summary>
/// 受控同步任务
/// </summary>
public sealed class ControlledSyncJob<TTag> : IJob
{
    private readonly JobController<TTag> _controller;

    public ControlledSyncJob(JobController<TTag> controller)
    {
        _controller = controller;
        _controller.NotifyConstructed();
    }

    public void Execute() => _controller.ExecuteSync();
}

/// <summary>
/// 受控异步任务
/// </summary>
public sealed class ControlledAsyncJob<TTag> : IAsyncJob
{
    private readonly JobController<TTag> _controller;

    public ControlledAsyncJob(JobController<TTag> controller)
    {
        _controller = controller;
        _controller.NotifyConstructed();
    }

    public Task ExecuteAsync() => _controller.ExecuteAsync();
}

// ── 简单具名任务（用于模型、扩展方法与注册测试，类名语义直观） ─────────────────

public sealed class SimpleSyncJob : IJob
{
    public void Execute() { }
}

public sealed class SecondSyncJob : IJob
{
    public void Execute() { }
}

public sealed class SimpleAsyncJob : IAsyncJob
{
    public Task ExecuteAsync() => Task.CompletedTask;
}

public sealed class SecondAsyncJob : IAsyncJob
{
    public Task ExecuteAsync() => Task.CompletedTask;
}

public sealed class DualInterfaceJob : IJob, IAsyncJob
{
    public void Execute() { }
    public Task ExecuteAsync() => Task.CompletedTask;
}

public sealed class NotAJob { }

// ── DI 生命周期与 IAsyncDisposable 测试辅助 ─────────────────────────────────

public sealed class ScopedTracker
{
    public ConcurrentBag<Guid> CreatedIds { get; } = new();
    public ConcurrentBag<Guid> DisposedIds { get; } = new();
    public ConcurrentBag<Guid> AsyncDisposedIds { get; } = new();
}

public sealed class SyncDisposableScopedService : IDisposable
{
    private readonly ScopedTracker _tracker;
    public Guid Id { get; } = Guid.NewGuid();

    public SyncDisposableScopedService(ScopedTracker tracker)
    {
        _tracker = tracker;
        _tracker.CreatedIds.Add(Id);
    }

    public void Dispose() => _tracker.DisposedIds.Add(Id);
}

public sealed class AsyncOnlyDisposableScopedService : IAsyncDisposable
{
    private readonly ScopedTracker _tracker;
    public Guid Id { get; } = Guid.NewGuid();

    public AsyncOnlyDisposableScopedService(ScopedTracker tracker)
    {
        _tracker = tracker;
        _tracker.CreatedIds.Add(Id);
    }

    public ValueTask DisposeAsync()
    {
        _tracker.AsyncDisposedIds.Add(Id);
        return ValueTask.CompletedTask;
    }
}

public sealed class ScopedSyncJob : IJob
{
    private readonly SyncDisposableScopedService _dep;
    private readonly JobController<ScopedSyncJob> _controller;

    public ScopedSyncJob(SyncDisposableScopedService dep, JobController<ScopedSyncJob> controller)
    {
        _dep = dep;
        _controller = controller;
        _controller.NotifyConstructed();
    }

    public void Execute()
    {
        _ = _dep.Id;
        _controller.ExecuteSync();
    }
}

public sealed class AsyncDisposableDependencyJob : IAsyncJob
{
    private readonly AsyncOnlyDisposableScopedService _dep;
    private readonly JobController<AsyncDisposableDependencyJob> _controller;

    public AsyncDisposableDependencyJob(
        AsyncOnlyDisposableScopedService dep,
        JobController<AsyncDisposableDependencyJob> controller)
    {
        _dep = dep;
        _controller = controller;
        _controller.NotifyConstructed();
    }

    public async Task ExecuteAsync()
    {
        _ = _dep.Id;
        await _controller.ExecuteAsync();
    }
}
