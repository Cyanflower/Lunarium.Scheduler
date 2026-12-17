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

using Lunarium.Scheduler.Tests.Helpers;

namespace Lunarium.Scheduler.Tests.Core;

/// <summary>
/// LunariumScheduler 生命周期测试：Start / Stop 幂等性、重启、不抢占执行与 DisposeAsync 清理及超时保护
/// </summary>
[Trait("Category", "Unit")]
public class SchedulerLifecycleTests
{
    private static readonly TimeSpan AssertTimeout = TimeSpan.FromSeconds(5);

    // ─────────────────────────────────────────────────────────────────────────
    // 1. Start / Stop 幂等性与重启
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Start_AndStop_IdempotencyLogsWarningsAndTransitionsIsRunning()
    {
        var time = SchedulerTestHelper.CreateFakeTime();
        var logger = new RecordingLogger();
        await using var provider = new ServiceCollection().BuildServiceProvider();
        await using var scheduler = new LunariumScheduler(provider, logger, time);

        // 未运行时 Stop 幂等
        scheduler.Stop();
        logger.Logs.Should().Contain(l => l.Level == LogLevel.Warning && l.Message.Contains("调度器未运行"));

        // 首次 Start
        scheduler.Start();
        scheduler.IsRunning.Should().BeTrue();

        // 重复 Start 幂等
        scheduler.Start();
        logger.Logs.Should().Contain(l => l.Level == LogLevel.Warning && l.Message.Contains("调度器已经在运行"));

        // Stop
        scheduler.Stop();
        scheduler.IsRunning.Should().BeFalse();
    }

    [Fact]
    public async Task StopThenStart_ResumesSchedulingWithoutDuplicateLoops()
    {
        var time = SchedulerTestHelper.CreateFakeTime();
        var (provider, controller) = SchedulerTestHelper.CreateSyncProvider<Tag1>();
        await using var _ = provider;
        await using var scheduler = new LunariumScheduler(provider, null, time);

        scheduler.Schedule<ControlledSyncJob<Tag1>>("* * * * *", name: "Restartable");

        // 第一轮启动并触发一次
        scheduler.Start();
        await time.WaitForTimersAsync(1);
        time.Advance(TimeSpan.FromMinutes(1));
        await controller.WaitForExecutionAsync(1);
        await time.WaitForTimersAsync(2);

        // 停止，推进时间确认不再触发
        scheduler.Stop();
        await SchedulerTestHelper.WaitUntilConditionAsync(() => !scheduler.GetJob("Restartable")!.IsScheduled);
        time.Advance(TimeSpan.FromMinutes(3));
        await Task.Delay(30);
        controller.ExecutionCount.Should().Be(1);

        // 重启后仅触发一次（无双循环泄漏）
        int timersBeforeRestart = time.CreatedTimerCount;
        scheduler.Start();
        await time.WaitForTimersAsync(timersBeforeRestart + 1);

        time.Advance(TimeSpan.FromMinutes(1));
        await controller.WaitForExecutionAsync(2);
        await time.WaitForTimersAsync(timersBeforeRestart + 2);
        await Task.Delay(30);

        controller.ExecutionCount.Should().Be(2);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 2. Stop 不抢占正在执行的任务
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Stop_WhileJobIsExecuting_AllowsInFlightJobToCompleteWithoutPreemption()
    {
        var time = SchedulerTestHelper.CreateFakeTime();
        var (provider, controller) = SchedulerTestHelper.CreateAsyncProvider<Tag2>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        controller.OnExecuteAsync = async () =>
        {
            started.TrySetResult();
            await release.Task;
        };

        await using var _ = provider;
        await using var scheduler = new LunariumScheduler(provider, null, time);
        scheduler.ScheduleAsync<ControlledAsyncJob<Tag2>>("* * * * *", name: "InFlight");

        scheduler.Start();
        await time.WaitForTimersAsync(1);
        time.Advance(TimeSpan.FromMinutes(1));
        await started.Task.WaitAsync(AssertTimeout);

        // 执行中途停止调度器
        scheduler.Stop();
        scheduler.IsRunning.Should().BeFalse();
        scheduler.GetJob("InFlight")!.IsExecuting.Should().BeTrue();

        // 放行在途任务，应正常记录成功历史且调度循环完全退出
        release.SetResult();
        await controller.WaitForExecutionAsync(1);
        await SchedulerTestHelper.WaitUntilConditionAsync(() =>
        {
            var j = scheduler.GetJob("InFlight")!;
            return !j.IsExecuting && !j.IsScheduled;
        });

        var info = scheduler.GetJob("InFlight")!;
        info.SuccessCount.Should().Be(1);
        info.IsScheduled.Should().BeFalse();
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 3. DisposeAsync：未启动 / 等待在途任务 / 失败任务 / 30秒超时 / 幂等双释放
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task DisposeAsync_NeverStarted_AndCalledTwice_SucceedsIdempotently()
    {
        var logger = new RecordingLogger();
        await using var provider = new ServiceCollection().BuildServiceProvider();
        var scheduler = new LunariumScheduler(provider, logger);
        scheduler.Schedule<SimpleSyncJob>("* * * * *");

        await scheduler.DisposeAsync();
        scheduler.IsRunning.Should().BeFalse();
        scheduler.GetJobs().Should().BeEmpty();

        // 第二次 DisposeAsync 不抛异常
        var act = async () => await scheduler.DisposeAsync();
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task DisposeAsync_WaitsForInFlightJobToCompleteBeforeReturning()
    {
        var time = SchedulerTestHelper.CreateFakeTime();
        var logger = new RecordingLogger();
        var (provider, controller) = SchedulerTestHelper.CreateAsyncProvider<Tag3>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        controller.OnExecuteAsync = async () =>
        {
            started.TrySetResult();
            await release.Task;
        };

        await using var _ = provider;
        var scheduler = new LunariumScheduler(provider, logger, time);
        scheduler.ScheduleAsync<ControlledAsyncJob<Tag3>>("* * * * *", name: "LongJob");

        scheduler.Start();
        await time.WaitForTimersAsync(1);
        time.Advance(TimeSpan.FromMinutes(1));
        await started.Task.WaitAsync(AssertTimeout);

        var disposeTask = scheduler.DisposeAsync().AsTask();
        // 等待 DisposeAsync 挂起在 30s 超时计时器上
        await time.WaitForTimersAsync(time.CreatedTimerCount);
        await Task.Delay(30);
        disposeTask.IsCompleted.Should().BeFalse("DisposeAsync must wait for in-flight job");

        // 放行任务后 DisposeAsync 立即完成
        release.SetResult();
        await disposeTask.WaitAsync(AssertTimeout);

        scheduler.GetJobs().Should().BeEmpty();
        logger.Logs.Should().Contain(l => l.Level == LogLevel.Information && l.Message.Contains("所有任务已完成"));
        logger.Logs.Should().Contain(l => l.Level == LogLevel.Information && l.Message.Contains("调度器资源已释放"));
    }

    [Fact]
    public async Task DisposeAsync_WhenInFlightJobThrows_DoesNotPropagateException()
    {
        var time = SchedulerTestHelper.CreateFakeTime();
        var (provider, controller) = SchedulerTestHelper.CreateAsyncProvider<Tag4>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        controller.OnExecuteAsync = async () =>
        {
            started.TrySetResult();
            await release.Task;
            throw new InvalidOperationException("shutdown failure");
        };

        await using var _ = provider;
        var scheduler = new LunariumScheduler(provider, null, time);
        scheduler.ScheduleAsync<ControlledAsyncJob<Tag4>>("* * * * *");

        scheduler.Start();
        await time.WaitForTimersAsync(1);
        time.Advance(TimeSpan.FromMinutes(1));
        await started.Task.WaitAsync(AssertTimeout);

        var disposeTask = scheduler.DisposeAsync().AsTask();
        release.SetResult();

        await disposeTask.WaitAsync(AssertTimeout);
        scheduler.GetJobs().Should().BeEmpty();
    }

    [Fact]
    public async Task DisposeAsync_WhenInFlightJobHangsBeyond30Seconds_LogsTimeoutWarningAndReturns()
    {
        var time = SchedulerTestHelper.CreateFakeTime();
        var logger = new RecordingLogger();
        var (provider, controller) = SchedulerTestHelper.CreateAsyncProvider<Tag5>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var neverFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        controller.OnExecuteAsync = async () =>
        {
            started.TrySetResult();
            await neverFinish.Task;
        };

        await using var _ = provider;
        var scheduler = new LunariumScheduler(provider, logger, time);
        scheduler.ScheduleAsync<ControlledAsyncJob<Tag5>>("* * * * *", name: "HangingJob");

        scheduler.Start();
        await time.WaitForTimersAsync(1);
        time.Advance(TimeSpan.FromMinutes(1));
        await started.Task.WaitAsync(AssertTimeout);

        // 等待循环推进后记录当前 timer 数，启动 DisposeAsync 并精确等待其注册 30s 超时计时器
        await time.WaitForTimersAsync(2);
        var timersBeforeDispose = time.CreatedTimerCount;

        var disposeTask = scheduler.DisposeAsync().AsTask();
        await time.WaitForTimerWithDueTimeAsync(TimeSpan.FromSeconds(30), afterCount: timersBeforeDispose);
        disposeTask.IsCompleted.Should().BeFalse();

        time.Advance(TimeSpan.FromSeconds(30));
        await disposeTask.WaitAsync(AssertTimeout);

        logger.Logs.Should().Contain(l =>
            l.Level == LogLevel.Warning && l.Message.Contains("等待任务完成超时(30秒)"));
        scheduler.GetJobs().Should().BeEmpty();

        // 清理后台挂起任务避免遗留线程资源
        neverFinish.SetResult();
    }
}
