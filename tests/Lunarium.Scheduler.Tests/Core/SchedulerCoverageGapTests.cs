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

using System.Reflection;
using Lunarium.Scheduler.Tests.Helpers;

namespace Lunarium.Scheduler.Tests.Core;

/// <summary>
/// 覆盖率缺口与极端防御分支专项测试（对标 Lunarium.Logging 的 CoverageGapTests）
/// </summary>
[Trait("Category", "Unit")]
public class SchedulerCoverageGapTests
{
    private static readonly TimeSpan AssertTimeout = TimeSpan.FromSeconds(5);

    // ─────────────────────────────────────────────────────────────────────────
    // 1. StartJobLoopLocked 遇到已取消令牌直接跳过启动
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task StartJobLoopLocked_WithAlreadyCanceledToken_DoesNotStartLoop()
    {
        await using var provider = new ServiceCollection().BuildServiceProvider();
        await using var scheduler = new LunariumScheduler(provider);
        var job = new ScheduledJob(typeof(SimpleSyncJob), "* * * * *");
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        scheduler.StartJobLoopLocked(job, cts.Token);

        job.LoopTask.Should().BeNull();
        job.LoopCancellationTokenSource.Should().BeNull();
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 2. ExecuteJobWithTrackingAsync 在 Task.Run 启动前被取消，仍确保归还门并复位 IsRunning
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task ExecuteJobWithTrackingAsync_PreCanceledBeforeTaskRun_ReleasesGateAndResetsIsRunning()
    {
        var time = SchedulerTestHelper.CreateFakeTime();
        await using var provider = new ServiceCollection()
            .AddTransient<SimpleSyncJob>()
            .BuildServiceProvider();
        await using var scheduler = new LunariumScheduler(provider, null, time);

        var job = new ScheduledJob(typeof(SimpleSyncJob), "* * * * *", null, null, new JobOptions
        {
            Group = "pre-cancel",
            Priority = 10,
            BusyPolicy = JobBusyPolicy.Skip
        }, time);

        job.TryBeginExecution().Should().BeTrue();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        // 门空闲时会先 Acquired 租约，随后 Task.Run(..., canceledToken) 取消 → catch 吞掉 → finally 必须释放租约与复位 IsRunning
        await scheduler.ExecuteJobWithTrackingAsync(job, SchedulerTestHelper.DefaultStartUtc, cts.Token);

        job.IsRunning.Should().BeFalse();
        job.GetHistory().Should().BeEmpty();
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 3. DisposeAsync 等待调度循环结束超过 5 秒时记录警告并继续完成清理
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task DisposeAsync_WhenLoopTaskHangsBeyond5Seconds_LogsWarningAndCompletes()
    {
        var time = SchedulerTestHelper.CreateFakeTime();
        var logger = new RecordingLogger();
        await using var provider = new ServiceCollection().BuildServiceProvider();
        var scheduler = new LunariumScheduler(provider, logger, time);

        scheduler.Schedule<SimpleSyncJob>("* * * * *", name: "StuckLoop");

        // 注入一个永不完成的 LoopTask 模拟调度循环卡死，验证 5s 超时防线
        var jobsField = typeof(LunariumScheduler).GetField("_jobs", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var jobs = (List<ScheduledJob>)jobsField.GetValue(scheduler)!;
        var stuckTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        jobs[0].LoopTask = stuckTcs.Task;

        var disposeTask = scheduler.DisposeAsync().AsTask();
        await time.WaitForTimersAsync(1); // WaitAsync(5s) 注册计时器
        disposeTask.IsCompleted.Should().BeFalse();

        time.Advance(TimeSpan.FromSeconds(5));
        await disposeTask.WaitAsync(AssertTimeout);

        logger.Logs.Should().Contain(l =>
            l.Level == LogLevel.Warning && l.Message.Contains("等待调度循环结束时超时或发生错误"));
        scheduler.GetJobs().Should().BeEmpty();

        stuckTcs.SetResult();
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 4. CreateExecutionContext 处理无下次命中的最后一次执行（NextRun 置 null）
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task ExecuteJobWithTrackingAsync_WhenNoFurtherOccurrence_ClearsNextRunToNull()
    {
        var time = SchedulerTestHelper.CreateFakeTime();
        var (provider, controller) = SchedulerTestHelper.CreateSyncProvider<Tag1>();
        await using var _ = provider;
        await using var scheduler = new LunariumScheduler(provider, null, time);

        // 2 月 31 日永远无下一次命中
        var job = new ScheduledJob(typeof(ControlledSyncJob<Tag1>), "0 0 31 2 *", "OneShot", null, null, time)
        {
            NextRun = SchedulerTestHelper.DefaultStartUtc
        };

        job.TryBeginExecution().Should().BeTrue();
        await scheduler.ExecuteJobWithTrackingAsync(job, SchedulerTestHelper.DefaultStartUtc, CancellationToken.None);

        controller.ExecutionCount.Should().Be(1);
        job.NextRun.Should().BeNull();
        job.IsRunning.Should().BeFalse();
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 5. RunJobLoopAsync 未处理异常外层防御（TimeProvider 抛异常时不崩溃进程）
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task RunJobLoopAsync_UnhandledExceptionFromTimeProvider_LoggedAsErrorWithoutCrashing()
    {
        var logger = new RecordingLogger();
        var throwingTime = new ThrowingTimeProvider();
        await using var provider = new ServiceCollection().BuildServiceProvider();
        await using var scheduler = new LunariumScheduler(provider, logger, throwingTime);

        scheduler.Schedule<SimpleSyncJob>("* * * * *", name: "CrashLoop");
        scheduler.Start();

        await logger.WaitForLogAsync(l =>
            l.Level == LogLevel.Error && l.Message.Contains("调度循环发生未处理的异常"));

        await SchedulerTestHelper.WaitUntilConditionAsync(() => !scheduler.GetJob("CrashLoop")!.IsScheduled);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 6. Stop 在循环自然退出释放 CTS 后仍能安全执行 CancelSafely(ObjectDisposedException)
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Remove_AfterJobCtsAlreadyDisposed_IgnoresObjectDisposedException()
    {
        await using var provider = new ServiceCollection().BuildServiceProvider();
        await using var scheduler = new LunariumScheduler(provider);
        scheduler.Schedule<SimpleSyncJob>("* * * * *", name: "DisposedCts");

        var jobsField = typeof(LunariumScheduler).GetField("_jobs", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var jobs = (List<ScheduledJob>)jobsField.GetValue(scheduler)!;
        var disposedCts = new CancellationTokenSource();
        disposedCts.Dispose();
        jobs[0].LoopCancellationTokenSource = disposedCts;

        var act = () => scheduler.Remove("DisposedCts");
        act.Should().NotThrow();
        scheduler.GetJobs().Should().BeEmpty();
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 7. 内部构造函数传入 null TimeProvider 回退到 TimeProvider.System
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task InternalConstructors_NullTimeProvider_FallbackToSystemTimeProvider()
    {
        await using var provider = new ServiceCollection().BuildServiceProvider();
        await using var scheduler = new LunariumScheduler(provider, logger: null, timeProvider: null);
        var job = new ScheduledJob(typeof(SimpleSyncJob), "* * * * *", null, null, null, timeProvider: null);

        job.RecordSkip("system-clock");
        job.LastSkippedAt.Should().NotBeNull();
        scheduler.IsRunning.Should().BeFalse();
    }

    private sealed class ThrowingTimeProvider : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => throw new InvalidOperationException("clock broken");
    }
}
