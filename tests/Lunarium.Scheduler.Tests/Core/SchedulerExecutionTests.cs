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
/// LunariumScheduler 任务执行、DI 作用域、执行上下文、历史滑动窗口、异常隔离与自重叠跳过测试
/// </summary>
[Trait("Category", "Unit")]
public class SchedulerExecutionTests
{
    private static readonly TimeSpan AssertTimeout = TimeSpan.FromSeconds(5);

    // ─────────────────────────────────────────────────────────────────────────
    // 1. 同步与异步任务完整执行链路 + 历史记录 + 超过 10 次淘汰
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Execute_SyncJob_UpdatesLastRunNextRunAndHistory()
    {
        var time = SchedulerTestHelper.CreateFakeTime();
        var logger = new RecordingLogger();
        var (provider, controller) = SchedulerTestHelper.CreateSyncProvider<Tag1>();
        await using var _ = provider;
        await using var scheduler = new LunariumScheduler(provider, logger, time);

        scheduler.Schedule<ControlledSyncJob<Tag1>>("* * * * *", name: "SyncRunner");
        scheduler.Start();
        await time.WaitForTimersAsync(1);

        var t1 = SchedulerTestHelper.DefaultStartUtc.AddMinutes(1);
        time.Advance(TimeSpan.FromMinutes(1));
        await controller.WaitForExecutionAsync(1);
        await SchedulerTestHelper.WaitUntilConditionAsync(() =>
        {
            var j = scheduler.GetJob("SyncRunner");
            return j != null && !j.IsExecuting && j.History.Count == 1;
        });

        var info = scheduler.GetJob("SyncRunner")!;
        info.LastRun.Should().Be(t1);
        info.NextRun.Should().Be(t1.AddMinutes(1));
        info.SuccessCount.Should().Be(1);
        info.FailureCount.Should().Be(0);
        info.LastExecution!.Success.Should().BeTrue();
        info.LastExecution.ExecutedAt.Should().Be(t1);
        logger.Logs.Should().Contain(l => l.Level == LogLevel.Information && l.Message.Contains("任务执行成功: SyncRunner"));
    }

    [Fact]
    public async Task Execute_AsyncJob_TwelveRuns_RetainsLatestTenHistoryRecords()
    {
        var time = SchedulerTestHelper.CreateFakeTime();
        var (provider, controller) = SchedulerTestHelper.CreateAsyncProvider<Tag2>();
        controller.OnExecuteAsync = async () => await Task.Yield();
        await using var _ = provider;
        await using var scheduler = new LunariumScheduler(provider, null, time);

        scheduler.ScheduleAsync<ControlledAsyncJob<Tag2>>("* * * * *", name: "Async12");
        scheduler.Start();

        for (int i = 1; i <= 12; i++)
        {
            await time.WaitForTimersAsync(i);
            time.Advance(TimeSpan.FromMinutes(1));
            await controller.WaitForExecutionAsync(i);
            int expectedHistory = Math.Min(i, 10);
            await SchedulerTestHelper.WaitUntilConditionAsync(() =>
            {
                var j = scheduler.GetJob("Async12")!;
                return !j.IsExecuting && j.History.Count == expectedHistory
                       && j.LastExecution?.ExecutedAt == SchedulerTestHelper.DefaultStartUtc.AddMinutes(i);
            });
        }

        var info = scheduler.GetJob("Async12")!;
        info.History.Should().HaveCount(10);
        info.SuccessCount.Should().Be(10);
        info.History[0].ExecutedAt.Should().Be(SchedulerTestHelper.DefaultStartUtc.AddMinutes(3));
        info.History[^1].ExecutedAt.Should().Be(SchedulerTestHelper.DefaultStartUtc.AddMinutes(12));
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 2. DI 作用域创建与释放（含 IAsyncDisposable 异步作用域兼容验证）
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Execute_SyncJob_CreatesAndDisposesNewScopePerExecution()
    {
        var time = SchedulerTestHelper.CreateFakeTime();
        var tracker = new ScopedTracker();
        var controller = new JobController<ScopedSyncJob>();
        await using var provider = new ServiceCollection()
            .AddSingleton(tracker)
            .AddSingleton(controller)
            .AddScoped<SyncDisposableScopedService>()
            .AddScoped<ScopedSyncJob>()
            .BuildServiceProvider(validateScopes: true);

        await using var scheduler = new LunariumScheduler(provider, null, time);
        scheduler.Schedule<ScopedSyncJob>("* * * * *", name: "ScopedSync");
        scheduler.Start();

        for (int i = 1; i <= 2; i++)
        {
            await time.WaitForTimersAsync(i);
            time.Advance(TimeSpan.FromMinutes(1));
            await controller.WaitForExecutionAsync(i);
            await SchedulerTestHelper.WaitUntilConditionAsync(() => tracker.DisposedIds.Count == i);
        }

        tracker.CreatedIds.Should().HaveCount(2);
        tracker.CreatedIds.Distinct().Should().HaveCount(2);
        tracker.DisposedIds.Should().BeEquivalentTo(tracker.CreatedIds);
    }

    [Fact]
    public async Task ExecuteAsync_WithAsyncOnlyDisposableScopedDependency_DisposesViaCreateAsyncScope()
    {
        var time = SchedulerTestHelper.CreateFakeTime();
        var tracker = new ScopedTracker();
        var controller = new JobController<AsyncDisposableDependencyJob>();
        await using var provider = new ServiceCollection()
            .AddSingleton(tracker)
            .AddSingleton(controller)
            .AddScoped<AsyncOnlyDisposableScopedService>()
            .AddScoped<AsyncDisposableDependencyJob>()
            .BuildServiceProvider(validateScopes: true);

        await using var scheduler = new LunariumScheduler(provider, null, time);
        scheduler.ScheduleAsync<AsyncDisposableDependencyJob>("* * * * *", name: "AsyncScopeJob");
        scheduler.Start();
        await time.WaitForTimersAsync(1);

        time.Advance(TimeSpan.FromMinutes(1));
        await controller.WaitForExecutionAsync(1);
        await SchedulerTestHelper.WaitUntilConditionAsync(() => !scheduler.GetJob("AsyncScopeJob")!.IsExecuting);

        var info = scheduler.GetJob("AsyncScopeJob")!;
        info.SuccessCount.Should().Be(1);
        info.FailureCount.Should().Be(0);
        tracker.AsyncDisposedIds.Should().HaveCount(1);
        tracker.AsyncDisposedIds.Should().BeEquivalentTo(tracker.CreatedIds);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 3. 异常隔离（同步失败、异步失败、构造函数异常、DI 未注册）+ 失败更新 LastRun
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Execute_SyncAndAsyncExceptions_AreIsolatedRecordedAndUpdateLastRun()
    {
        var time = SchedulerTestHelper.CreateFakeTime();
        var logger = new RecordingLogger();
        var syncCtrl = new JobController<Tag3>();
        var asyncCtrl = new JobController<Tag4>();
        var healthyCtrl = new JobController<Tag5>();

        bool failSync = true;
        syncCtrl.OnExecute = () =>
        {
            if (failSync)
            {
                throw new InvalidOperationException("sync boom");
            }
        };
        asyncCtrl.OnExecuteAsync = async () =>
        {
            await Task.Yield();
            throw new ApplicationException("async boom");
        };

        await using var provider = new ServiceCollection()
            .AddSingleton(syncCtrl)
            .AddSingleton(asyncCtrl)
            .AddSingleton(healthyCtrl)
            .AddTransient<ControlledSyncJob<Tag3>>()
            .AddTransient<ControlledAsyncJob<Tag4>>()
            .AddTransient<ControlledSyncJob<Tag5>>()
            .BuildServiceProvider();

        await using var scheduler = new LunariumScheduler(provider, logger, time);
        scheduler.Schedule<ControlledSyncJob<Tag3>>("* * * * *", name: "FaultySync");
        scheduler.ScheduleAsync<ControlledAsyncJob<Tag4>>("* * * * *", name: "FaultyAsync");
        scheduler.Schedule<ControlledSyncJob<Tag5>>("* * * * *", name: "HealthyJob");

        scheduler.Start();
        await time.WaitForTimersAsync(3);

        // 第 1 分钟：FaultySync & FaultyAsync 均失败，HealthyJob 仍正常成功
        var t1 = SchedulerTestHelper.DefaultStartUtc.AddMinutes(1);
        time.Advance(TimeSpan.FromMinutes(1));
        await Task.WhenAll(
            syncCtrl.WaitForExecutionAsync(1),
            asyncCtrl.WaitForExecutionAsync(1),
            healthyCtrl.WaitForExecutionAsync(1));
        await SchedulerTestHelper.WaitUntilConditionAsync(() =>
            scheduler.GetJobs().All(j => !j.IsExecuting && j.History.Count == 1));

        var syncInfo = scheduler.GetJob("FaultySync")!;
        syncInfo.FailureCount.Should().Be(1);
        syncInfo.SuccessCount.Should().Be(0);
        syncInfo.LastRun.Should().Be(t1);
        syncInfo.LastExecution!.ErrorMessage.Should().Be("sync boom");
        syncInfo.LastExecution.StackTrace.Should().NotBeNullOrEmpty();

        var asyncInfo = scheduler.GetJob("FaultyAsync")!;
        asyncInfo.FailureCount.Should().Be(1);
        asyncInfo.LastRun.Should().Be(t1);
        asyncInfo.LastExecution!.ErrorMessage.Should().Be("async boom");

        scheduler.GetJob("HealthyJob")!.SuccessCount.Should().Be(1);
        logger.Logs.Should().Contain(l => l.Level == LogLevel.Error && l.Exception is InvalidOperationException);
        logger.Logs.Should().Contain(l => l.Level == LogLevel.Error && l.Exception is ApplicationException);

        // 第 2 分钟：FaultySync 恢复正常，证明调度循环未因异常中断
        failSync = false;
        await time.WaitForTimersAsync(6);
        time.Advance(TimeSpan.FromMinutes(1));
        await syncCtrl.WaitForExecutionAsync(2);
        await SchedulerTestHelper.WaitUntilConditionAsync(() =>
            scheduler.GetJob("FaultySync")!.SuccessCount == 1 && !scheduler.GetJob("FaultySync")!.IsExecuting);

        scheduler.GetJob("FaultySync")!.FailureCount.Should().Be(1);
        scheduler.GetJob("FaultySync")!.SuccessCount.Should().Be(1);
    }

    [Fact]
    public async Task Execute_UnregisteredJobInDi_AndConstructorThrow_RecordedAsFailureWithoutCrash()
    {
        var time = SchedulerTestHelper.CreateFakeTime();
        var logger = new RecordingLogger();
        var ctorFailCtrl = new JobController<Tag6>
        {
            OnConstruct = () => throw new InvalidOperationException("ctor failed")
        };

        await using var provider = new ServiceCollection()
            .AddSingleton(ctorFailCtrl)
            .AddTransient<ControlledSyncJob<Tag6>>()
            // 故意不注册 SimpleAsyncJob
            .BuildServiceProvider();

        await using var scheduler = new LunariumScheduler(provider, logger, time);
        scheduler.ScheduleAsync<SimpleAsyncJob>("* * * * *", name: "MissingDiJob");
        scheduler.Schedule<ControlledSyncJob<Tag6>>("* * * * *", name: "CtorFailJob");

        scheduler.Start();
        await time.WaitForTimersAsync(2);

        time.Advance(TimeSpan.FromMinutes(1));
        await SchedulerTestHelper.WaitUntilConditionAsync(() =>
            scheduler.GetJob("MissingDiJob")!.FailureCount == 1
            && scheduler.GetJob("CtorFailJob")!.FailureCount == 1
            && !scheduler.GetJob("MissingDiJob")!.IsExecuting
            && !scheduler.GetJob("CtorFailJob")!.IsExecuting);

        scheduler.GetJob("MissingDiJob")!.LastExecution!.ErrorMessage.Should().Contain(nameof(SimpleAsyncJob));
        scheduler.GetJob("CtorFailJob")!.LastExecution!.ErrorMessage.Should().Be("ctor failed");
        JobExecutionContext.Current.Should().BeNull();
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 4. JobExecutionContext 在构造函数与 Execute/ExecuteAsync 全链路行为
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task ExecuteAsync_JobExecutionContext_AvailableInCtorAndAcrossAwaitAndClearedAfter()
    {
        var time = SchedulerTestHelper.CreateFakeTime();
        var (provider, controller) = SchedulerTestHelper.CreateAsyncProvider<Tag7>();

        JobExecutionContext? afterAwaitCtx = null;
        JobExecutionContext? childTaskCtx = null;
        var inExecution = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        controller.OnExecuteAsync = async () =>
        {
            inExecution.TrySetResult();
            await allowFinish.Task;
            await Task.Yield();
            afterAwaitCtx = JobExecutionContext.Current;
            childTaskCtx = await Task.Run(() => JobExecutionContext.Current);
        };

        await using var _ = provider;
        await using var scheduler = new LunariumScheduler(provider, null, time);
        scheduler.ScheduleAsync<ControlledAsyncJob<Tag7>>("* * * * *", name: "ContextProbe");

        scheduler.Start();
        await time.WaitForTimersAsync(1);

        var t1 = SchedulerTestHelper.DefaultStartUtc.AddMinutes(1);
        time.Advance(TimeSpan.FromMinutes(1));
        await inExecution.Task.WaitAsync(AssertTimeout);

        // 执行期间通过 GetJob 查询：IsExecuting == true，NextRun 已推进至 t1 + 1min
        var liveSnapshot = scheduler.GetJob("ContextProbe")!;
        liveSnapshot.IsExecuting.Should().BeTrue();
        liveSnapshot.NextRun.Should().Be(t1.AddMinutes(1));

        allowFinish.SetResult();
        await controller.WaitForExecutionAsync(1);
        await SchedulerTestHelper.WaitUntilConditionAsync(() => !scheduler.GetJob("ContextProbe")!.IsExecuting);

        controller.CapturedCtorContexts.TryDequeue(out var ctorCtx).Should().BeTrue();
        controller.CapturedExecuteContexts.TryDequeue(out var execCtx).Should().BeTrue();

        ctorCtx.Should().NotBeNull();
        ctorCtx.Should().BeSameAs(execCtx);
        afterAwaitCtx.Should().BeSameAs(execCtx);
        childTaskCtx.Should().BeSameAs(execCtx);

        ctorCtx!.Name.Should().Be("ContextProbe");
        ctorCtx.ScheduledFor.Should().Be(t1);
        ctorCtx.Job.IsExecuting.Should().BeTrue();
        ctorCtx.Job.NextRun.Should().Be(t1.AddMinutes(1));

        JobExecutionContext.Current.Should().BeNull();
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 5. 单任务自重叠跳过（慢任务跨越下一周期时触发 TryBeginExecution == false）
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Execute_WhenPreviousRunStillExecuting_SkipsOverlappingTickAndRecordsReason()
    {
        var time = SchedulerTestHelper.CreateFakeTime();
        var logger = new RecordingLogger();
        var (provider, controller) = SchedulerTestHelper.CreateAsyncProvider<Tag8>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        controller.OnExecuteAsync = async () =>
        {
            started.TrySetResult();
            await finish.Task;
        };

        await using var _ = provider;
        await using var scheduler = new LunariumScheduler(provider, logger, time);
        scheduler.ScheduleAsync<ControlledAsyncJob<Tag8>>("* * * * *", name: "SlowJob");

        scheduler.Start();
        await time.WaitForTimersAsync(1);

        // 第 1 分钟：启动并卡住
        time.Advance(TimeSpan.FromMinutes(1));
        await started.Task.WaitAsync(AssertTimeout);

        // 等待循环注册第 2 分钟计时器
        await time.WaitForTimersAsync(2);

        // 第 2 分钟：上一次尚未结束 → 应记录跳过
        var t2 = SchedulerTestHelper.DefaultStartUtc.AddMinutes(2);
        time.Advance(TimeSpan.FromMinutes(1));
        await logger.WaitForLogAsync(l => l.Level == LogLevel.Warning && l.Message.Contains("上一次执行尚未结束"));

        var duringInfo = scheduler.GetJob("SlowJob")!;
        duringInfo.SkippedCount.Should().Be(1);
        duringInfo.LastSkippedAt.Should().Be(t2);
        duringInfo.LastSkipReason.Should().Be("上一次执行尚未结束");
        duringInfo.History.Should().BeEmpty("skipped ticks must not pollute execution history");

        // 释放第 1 次执行后，第 3 分钟应正常再次执行
        finish.SetResult();
        await controller.WaitForExecutionAsync(1);
        await SchedulerTestHelper.WaitUntilConditionAsync(() => !scheduler.GetJob("SlowJob")!.IsExecuting);

        await time.WaitForTimersAsync(3);
        time.Advance(TimeSpan.FromMinutes(1));
        await controller.WaitForExecutionAsync(2);

        controller.ExecutionCount.Should().Be(2);
        scheduler.GetJob("SlowJob")!.SkippedCount.Should().Be(1);
    }
}
