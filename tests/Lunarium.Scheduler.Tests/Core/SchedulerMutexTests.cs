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
/// LunariumScheduler 与 JobGroupGate 端到端协同测试：互斥策略、优先级直通、等待超时/取消、异常归还门与多组隔离
/// </summary>
[Trait("Category", "Unit")]
public class SchedulerMutexTests
{
    private static readonly TimeSpan AssertTimeout = TimeSpan.FromSeconds(5);

    // ─────────────────────────────────────────────────────────────────────────
    // 1. 同组 Skip 策略 & 不同组并发隔离
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task MutexGroup_SkipPolicy_SkipsLowerPriorityWhileDifferentGroupRunsFreely()
    {
        var time = SchedulerTestHelper.CreateFakeTime();
        var logger = new RecordingLogger();

        var holderCtrl = new JobController<Tag1>();
        var skippedCtrl = new JobController<Tag2>();
        var otherGroupCtrl = new JobController<Tag3>();

        var holderStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holderFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        holderCtrl.OnExecuteAsync = async () =>
        {
            holderStarted.TrySetResult();
            await holderFinish.Task;
        };

        await using var provider = new ServiceCollection()
            .AddSingleton(holderCtrl)
            .AddSingleton(skippedCtrl)
            .AddSingleton(otherGroupCtrl)
            .AddTransient<ControlledAsyncJob<Tag1>>()
            .AddTransient<ControlledAsyncJob<Tag2>>()
            .AddTransient<ControlledAsyncJob<Tag3>>()
            .BuildServiceProvider();

        await using var scheduler = new LunariumScheduler(provider, logger, time);

        // 第 1 分钟启动高优先级持有者（每 10 分钟一次），第 2 分钟启动同组低优先级 Skip 与不同组任务
        scheduler.ScheduleAsync<ControlledAsyncJob<Tag1>>("1 * * * *", new JobOptions
        {
            Name = "Holder",
            Group = "sync",
            Priority = 100,
            BusyPolicy = JobBusyPolicy.Ignore
        });
        scheduler.ScheduleAsync<ControlledAsyncJob<Tag2>>("2 * * * *", new JobOptions
        {
            Name = "Skipped",
            Group = "sync",
            Priority = 10,
            BusyPolicy = JobBusyPolicy.Skip
        });
        scheduler.ScheduleAsync<ControlledAsyncJob<Tag3>>("2 * * * *", new JobOptions
        {
            Name = "OtherGroup",
            Group = "analytics",
            Priority = 0,
            BusyPolicy = JobBusyPolicy.Skip
        });

        scheduler.Start();
        await time.WaitForTimersAsync(3);

        // 10:01:00 → Holder 占门并阻塞
        time.Advance(TimeSpan.FromMinutes(1));
        await holderStarted.Task.WaitAsync(AssertTimeout);

        // 10:02:00 → Skipped 被跳过，OtherGroup 正常并行执行
        time.Advance(TimeSpan.FromMinutes(1));
        await otherGroupCtrl.WaitForExecutionAsync(1);
        await logger.WaitForLogAsync(l => l.Level == LogLevel.Warning && l.Message.Contains("Skipped") && l.Message.Contains("互斥组 sync"));

        skippedCtrl.ExecutionCount.Should().Be(0);
        var skippedInfo = scheduler.GetJob("Skipped")!;
        skippedInfo.SkippedCount.Should().Be(1);
        skippedInfo.LastSkipReason.Should().Contain("互斥组 sync");
        skippedInfo.History.Should().BeEmpty();
        otherGroupCtrl.ExecutionCount.Should().Be(1);

        holderFinish.SetResult();
        await holderCtrl.WaitForExecutionAsync(1);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 2. 同组 Wait 策略：阻塞等待、释放后执行、保留原计划 ScheduledFor 且不回退 NextRun
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task MutexGroup_WaitPolicy_ExecutesAfterHolderReleasesAndDoesNotRegressNextRun()
    {
        var time = SchedulerTestHelper.CreateFakeTime();

        var holderCtrl = new JobController<Tag1>();
        var waiterCtrl = new JobController<Tag2>();

        var holderStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holderFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        holderCtrl.OnExecuteAsync = async () =>
        {
            holderStarted.TrySetResult();
            await holderFinish.Task;
        };

        await using var provider = new ServiceCollection()
            .AddSingleton(holderCtrl)
            .AddSingleton(waiterCtrl)
            .AddTransient<ControlledAsyncJob<Tag1>>()
            .AddTransient<ControlledAsyncJob<Tag2>>()
            .BuildServiceProvider();

        await using var scheduler = new LunariumScheduler(provider, null, time);

        scheduler.ScheduleAsync<ControlledAsyncJob<Tag1>>("1 * * * *", new JobOptions
        {
            Name = "Holder",
            Group = "db",
            Priority = 50,
            BusyPolicy = JobBusyPolicy.Skip
        });
        // Waiter 每分钟触发，10:02 开始等待，期间 10:03 跳过，10:03:10 获门后 NextRun 应保持 10:04 不回退到 10:03
        scheduler.ScheduleAsync<ControlledAsyncJob<Tag2>>("2,3,4 * * * *", new JobOptions
        {
            Name = "Waiter",
            Group = "db",
            Priority = 10,
            BusyPolicy = JobBusyPolicy.Wait
        });

        scheduler.Start();
        await time.WaitForTimersAsync(2);

        // 10:01 → Holder 占门
        time.Advance(TimeSpan.FromMinutes(1));
        await holderStarted.Task.WaitAsync(AssertTimeout);

        // 10:02 → Waiter 开始等待互斥门
        var scheduledAt = SchedulerTestHelper.DefaultStartUtc.AddMinutes(2);
        time.Advance(TimeSpan.FromMinutes(1));
        await SchedulerTestHelper.WaitUntilConditionAsync(() => scheduler.GetJob("Waiter")!.IsExecuting);
        waiterCtrl.ExecutionCount.Should().Be(0);

        // 10:03 → Waiter 仍在等，周期推进到 10:04
        time.Advance(TimeSpan.FromMinutes(1));
        await SchedulerTestHelper.WaitUntilConditionAsync(() => scheduler.GetJob("Waiter")!.SkippedCount == 1);

        // 放行 Holder → Waiter 获门并执行
        holderFinish.SetResult();
        await waiterCtrl.WaitForExecutionAsync(1);
        await SchedulerTestHelper.WaitUntilConditionAsync(() => !scheduler.GetJob("Waiter")!.IsExecuting);

        waiterCtrl.CapturedExecuteContexts.TryDequeue(out var ctx).Should().BeTrue();
        ctx!.ScheduledFor.Should().Be(scheduledAt);
        ctx.Job.NextRun.Should().Be(SchedulerTestHelper.DefaultStartUtc.AddMinutes(4), "NextRun must not regress backwards after multi-tick wait");
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 3. Wait 策略超时（TimedOut）与等待期间被 Remove/Stop 取消（Canceled）
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task MutexGroup_WaitPolicy_TimesOutAndRecordsSkip()
    {
        var time = SchedulerTestHelper.CreateFakeTime();
        var logger = new RecordingLogger();

        var holderCtrl = new JobController<Tag1>();
        var waiterCtrl = new JobController<Tag2>();
        var holderStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holderFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        holderCtrl.OnExecuteAsync = async () =>
        {
            holderStarted.TrySetResult();
            await holderFinish.Task;
        };

        await using var provider = new ServiceCollection()
            .AddSingleton(holderCtrl)
            .AddSingleton(waiterCtrl)
            .AddTransient<ControlledAsyncJob<Tag1>>()
            .AddTransient<ControlledAsyncJob<Tag2>>()
            .BuildServiceProvider();

        await using var scheduler = new LunariumScheduler(provider, logger, time);

        scheduler.ScheduleAsync<ControlledAsyncJob<Tag1>>("1 * * * *", new JobOptions
        {
            Name = "Holder",
            Group = "io",
            Priority = 20,
            BusyPolicy = JobBusyPolicy.Skip
        });
        scheduler.ScheduleAsync<ControlledAsyncJob<Tag2>>("2 * * * *", new JobOptions
        {
            Name = "TimeoutWaiter",
            Group = "io",
            Priority = 10,
            BusyPolicy = JobBusyPolicy.Wait,
            WaitTimeout = TimeSpan.FromSeconds(15)
        });

        scheduler.Start();
        await time.WaitForTimersAsync(2);

        // 10:01 → Holder 占门
        time.Advance(TimeSpan.FromMinutes(1));
        await holderStarted.Task.WaitAsync(AssertTimeout);
        await time.WaitForTimersAsync(3); // Holder 的下一次 loop timer

        // 10:02 → TimeoutWaiter 触发并注册 15s 等待超时计时器 + 下一次 loop timer
        int timersBeforeWaiter = time.CreatedTimerCount;
        time.Advance(TimeSpan.FromMinutes(1));
        await time.WaitForTimersAsync(timersBeforeWaiter + 2);

        // 推进 15 秒触发等待超时
        time.Advance(TimeSpan.FromSeconds(15));
        await logger.WaitForLogAsync(l => l.Level == LogLevel.Warning && l.Message.Contains("等待互斥组 io 空闲超时"));

        await SchedulerTestHelper.WaitUntilConditionAsync(() => !scheduler.GetJob("TimeoutWaiter")!.IsExecuting);
        var info = scheduler.GetJob("TimeoutWaiter")!;
        info.SkippedCount.Should().Be(1);
        info.LastSkipReason.Should().Contain("超时");
        waiterCtrl.ExecutionCount.Should().Be(0);

        holderFinish.SetResult();
        await holderCtrl.WaitForExecutionAsync(1);
    }

    [Fact]
    public async Task MutexGroup_WaitPolicy_CanceledByRemove_LogsDebugAndDoesNotRecordSkipOrFailure()
    {
        var time = SchedulerTestHelper.CreateFakeTime();
        var logger = new RecordingLogger();

        var holderCtrl = new JobController<Tag1>();
        var waiterCtrl = new JobController<Tag2>();
        var holderStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holderFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        holderCtrl.OnExecuteAsync = async () =>
        {
            holderStarted.TrySetResult();
            await holderFinish.Task;
        };

        await using var provider = new ServiceCollection()
            .AddSingleton(holderCtrl)
            .AddSingleton(waiterCtrl)
            .AddTransient<ControlledAsyncJob<Tag1>>()
            .AddTransient<ControlledAsyncJob<Tag2>>()
            .BuildServiceProvider();

        await using var scheduler = new LunariumScheduler(provider, logger, time);

        scheduler.ScheduleAsync<ControlledAsyncJob<Tag1>>("1 * * * *", new JobOptions
        {
            Name = "Holder",
            Group = "cancel-grp",
            Priority = 10,
            BusyPolicy = JobBusyPolicy.Skip
        });
        scheduler.ScheduleAsync<ControlledAsyncJob<Tag2>>("2 * * * *", new JobOptions
        {
            Name = "CanceledWaiter",
            Group = "cancel-grp",
            Priority = 1,
            BusyPolicy = JobBusyPolicy.Wait
        });

        scheduler.Start();
        await time.WaitForTimersAsync(2);

        time.Advance(TimeSpan.FromMinutes(1));
        await holderStarted.Task.WaitAsync(AssertTimeout);

        time.Advance(TimeSpan.FromMinutes(1));
        await SchedulerTestHelper.WaitUntilConditionAsync(() => scheduler.GetJob("CanceledWaiter")!.IsExecuting);

        // 等待期间移除任务 → 应取消等待并记录 Debug
        scheduler.Remove("CanceledWaiter").Should().BeTrue();
        await logger.WaitForLogAsync(l => l.Level == LogLevel.Debug && l.Message.Contains("等待互斥组 cancel-grp 时被取消"));

        holderFinish.SetResult();
        await holderCtrl.WaitForExecutionAsync(1);
        waiterCtrl.ExecutionCount.Should().Be(0);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 4. 高优先级直通并行 & Ignore 并发执行 & 持门异常释放门防死锁
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task MutexGroup_HigherPriorityAndIgnore_RunConcurrentlyWithLowerPriorityHolder()
    {
        var time = SchedulerTestHelper.CreateFakeTime();

        var lowCtrl = new JobController<Tag1>();
        var highCtrl = new JobController<Tag2>();
        var ignoreCtrl = new JobController<Tag3>();

        var lowStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lowFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lowCtrl.OnExecuteAsync = async () =>
        {
            lowStarted.TrySetResult();
            await lowFinish.Task;
        };

        await using var provider = new ServiceCollection()
            .AddSingleton(lowCtrl)
            .AddSingleton(highCtrl)
            .AddSingleton(ignoreCtrl)
            .AddTransient<ControlledAsyncJob<Tag1>>()
            .AddTransient<ControlledAsyncJob<Tag2>>()
            .AddTransient<ControlledAsyncJob<Tag3>>()
            .BuildServiceProvider();

        await using var scheduler = new LunariumScheduler(provider, null, time);

        scheduler.ScheduleAsync<ControlledAsyncJob<Tag1>>("1 * * * *", new JobOptions
        {
            Name = "LowHolder",
            Group = "mix",
            Priority = 10,
            BusyPolicy = JobBusyPolicy.Skip
        });
        scheduler.ScheduleAsync<ControlledAsyncJob<Tag2>>("2 * * * *", new JobOptions
        {
            Name = "HighBypass",
            Group = "mix",
            Priority = 50,
            BusyPolicy = JobBusyPolicy.Skip
        });
        scheduler.ScheduleAsync<ControlledAsyncJob<Tag3>>("2 * * * *", new JobOptions
        {
            Name = "IgnoreBypass",
            Group = "mix",
            Priority = 0,
            BusyPolicy = JobBusyPolicy.Ignore
        });

        scheduler.Start();
        await time.WaitForTimersAsync(3);

        // 10:01 → LowHolder 占门并阻塞
        time.Advance(TimeSpan.FromMinutes(1));
        await lowStarted.Task.WaitAsync(AssertTimeout);

        // 10:02 → HighBypass（优先级更高）和 IgnoreBypass（Ignore 策略）均可在 LowHolder 运行中直接完成
        time.Advance(TimeSpan.FromMinutes(1));
        await Task.WhenAll(
            highCtrl.WaitForExecutionAsync(1),
            ignoreCtrl.WaitForExecutionAsync(1));

        highCtrl.ExecutionCount.Should().Be(1);
        ignoreCtrl.ExecutionCount.Should().Be(1);

        lowFinish.SetResult();
        await lowCtrl.WaitForExecutionAsync(1);
    }

    [Fact]
    public async Task MutexGroup_WhenHolderThrowsException_ReleasesGateSoWaiterProceeds()
    {
        var time = SchedulerTestHelper.CreateFakeTime();

        var faultyHolderCtrl = new JobController<Tag1>();
        var waiterCtrl = new JobController<Tag2>();
        var holderStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var triggerFault = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        faultyHolderCtrl.OnExecuteAsync = async () =>
        {
            holderStarted.TrySetResult();
            await triggerFault.Task;
            throw new InvalidOperationException("holder crashed");
        };

        await using var provider = new ServiceCollection()
            .AddSingleton(faultyHolderCtrl)
            .AddSingleton(waiterCtrl)
            .AddTransient<ControlledAsyncJob<Tag1>>()
            .AddTransient<ControlledAsyncJob<Tag2>>()
            .BuildServiceProvider();

        await using var scheduler = new LunariumScheduler(provider, null, time);

        scheduler.ScheduleAsync<ControlledAsyncJob<Tag1>>("1 * * * *", new JobOptions
        {
            Name = "FaultyHolder",
            Group = "recover",
            Priority = 10,
            BusyPolicy = JobBusyPolicy.Skip
        });
        scheduler.ScheduleAsync<ControlledAsyncJob<Tag2>>("2 * * * *", new JobOptions
        {
            Name = "RecoverWaiter",
            Group = "recover",
            Priority = 10,
            BusyPolicy = JobBusyPolicy.Wait
        });

        scheduler.Start();
        await time.WaitForTimersAsync(2);

        time.Advance(TimeSpan.FromMinutes(1));
        await holderStarted.Task.WaitAsync(AssertTimeout);

        time.Advance(TimeSpan.FromMinutes(1));
        await SchedulerTestHelper.WaitUntilConditionAsync(() => scheduler.GetJob("RecoverWaiter")!.IsExecuting);

        // 让持有者抛出异常 → finally 归还互斥门 → 等待者立即放行并成功完成
        triggerFault.SetResult();
        await waiterCtrl.WaitForExecutionAsync(1);
        await SchedulerTestHelper.WaitUntilConditionAsync(() =>
            !scheduler.GetJob("FaultyHolder")!.IsExecuting && !scheduler.GetJob("RecoverWaiter")!.IsExecuting);

        scheduler.GetJob("FaultyHolder")!.FailureCount.Should().Be(1);
        scheduler.GetJob("RecoverWaiter")!.SuccessCount.Should().Be(1);
    }
}
