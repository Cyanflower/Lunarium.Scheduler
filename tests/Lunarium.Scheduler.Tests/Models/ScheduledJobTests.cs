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

using Cronos;
using Lunarium.Scheduler.Tests.Helpers;

namespace Lunarium.Scheduler.Tests.Models;

/// <summary>
/// ScheduledJob 参数防御、属性解析、执行状态守卫、历史滑动窗口与并发安全测试
/// </summary>
[Trait("Category", "Unit")]
public class ScheduledJobTests
{
    // ─────────────────────────────────────────────────────────────────────────
    // 1. 构造参数防御
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Ctor_NullJobType_ThrowsArgumentNullException()
    {
        var act = () => new ScheduledJob(null!, "* * * * *");

        act.Should().Throw<ArgumentNullException>()
            .WithParameterName("jobType");
    }

    [Theory]
    [InlineData(typeof(NotAJob))]
    [InlineData(typeof(string))]
    [InlineData(typeof(object))]
    public void Ctor_TypeNotImplementingJobInterface_ThrowsArgumentException(Type invalidType)
    {
        var act = () => new ScheduledJob(invalidType, "* * * * *");

        act.Should().Throw<ArgumentException>()
            .WithParameterName("jobType");
    }

    [Fact]
    public void Ctor_TypeImplementingBothIJobAndIAsyncJob_ThrowsArgumentException()
    {
        var act = () => new ScheduledJob(typeof(DualInterfaceJob), "* * * * *");

        act.Should().Throw<ArgumentException>()
            .WithParameterName("jobType")
            .WithMessage("*不能同时实现 IJob 和 IAsyncJob*");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Ctor_NullOrWhitespaceCron_ThrowsArgumentException(string? cron)
    {
        var act = () => new ScheduledJob(typeof(SimpleSyncJob), cron!);

        act.Should().Throw<ArgumentException>()
            .WithParameterName("cronExpression");
    }

    [Theory]
    [InlineData("invalid")]
    [InlineData("* * * *")]
    [InlineData("0 * * * * *")] // 6 位含秒表达式，标准 5 位解析应拒绝
    [InlineData("60 * * * *")]
    [InlineData("* 25 * * *")]
    [InlineData("* * 32 * *")]
    public void Ctor_InvalidCronFormat_ThrowsArgumentExceptionWithCronFormatInner(string invalidCron)
    {
        var act = () => new ScheduledJob(typeof(SimpleSyncJob), invalidCron);

        act.Should().Throw<ArgumentException>()
            .WithParameterName("cronExpression")
            .WithInnerException<CronFormatException>();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(-5000)]
    public void Ctor_NonPositiveWaitTimeout_ThrowsArgumentOutOfRangeException(int milliseconds)
    {
        // 即使 BusyPolicy 不是 Wait 且未设置 Group，非正超时也应立即报错
        var options = new JobOptions
        {
            BusyPolicy = JobBusyPolicy.Ignore,
            WaitTimeout = TimeSpan.FromMilliseconds(milliseconds)
        };

        var act = () => new ScheduledJob(typeof(SimpleSyncJob), "* * * * *", options: options);

        act.Should().Throw<ArgumentOutOfRangeException>()
            .WithParameterName(nameof(JobOptions.WaitTimeout));
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 2. 属性解析与默认值
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Ctor_SyncJob_DefaultsAppliedAndRawCronPreserved()
    {
        var job = new ScheduledJob(typeof(SimpleSyncJob), "00 09 * * 0-6");

        job.JobType.Should().Be(typeof(SimpleSyncJob));
        job.IsAsync.Should().BeFalse();
        job.Cron.Should().Be("00 09 * * 0-6");
        job.CronExpression.Should().NotBeNull();
        job.Name.Should().Be(nameof(SimpleSyncJob));
        job.TimeZone.Should().Be(TimeZoneInfo.Utc);
        job.IsRunning.Should().BeFalse();
        job.Group.Should().BeNull();
        job.Priority.Should().Be(0);
        job.BusyPolicy.Should().Be(JobBusyPolicy.Ignore);
        job.WaitTimeout.Should().BeNull();
        job.NextRun.Should().BeNull();
        job.LastRun.Should().BeNull();
    }

    [Fact]
    public void Ctor_AsyncJob_SetsIsAsyncTrue()
    {
        var job = new ScheduledJob(typeof(SimpleAsyncJob), "*/5 * * * *");

        job.IsAsync.Should().BeTrue();
        job.Name.Should().Be(nameof(SimpleAsyncJob));
    }

    [Fact]
    public void Ctor_NamePrecedence_OptionsOverridesExplicitOverridesTypeName()
    {
        var options = new JobOptions { Name = "FromOptions" };
        var job1 = new ScheduledJob(typeof(SimpleSyncJob), "* * * * *", name: "FromParam", options: options);
        var job2 = new ScheduledJob(typeof(SimpleSyncJob), "* * * * *", name: "FromParam", options: new JobOptions { Name = "   " });
        var job3 = new ScheduledJob(typeof(SimpleSyncJob), "* * * * *", name: "   ", options: new JobOptions { Name = "" });

        job1.Name.Should().Be("FromOptions");
        job2.Name.Should().Be("FromParam");
        job3.Name.Should().Be(nameof(SimpleSyncJob));
    }

    [Fact]
    public void Ctor_TimeZonePrecedence_OptionsOverridesExplicitOverridesUtc()
    {
        var tokyo = TimeZoneTestHelper.Tokyo;
        var ny = TimeZoneTestHelper.NewYork;

        var job1 = new ScheduledJob(typeof(SimpleSyncJob), "* * * * *", timeZone: ny, options: new JobOptions { TimeZone = tokyo });
        var job2 = new ScheduledJob(typeof(SimpleSyncJob), "* * * * *", timeZone: ny, options: new JobOptions());

        job1.TimeZone.Should().BeSameAs(tokyo);
        job2.TimeZone.Should().BeSameAs(ny);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Ctor_WhitespaceGroup_NormalizedToNull(string? group)
    {
        var job = new ScheduledJob(typeof(SimpleSyncJob), "* * * * *", options: new JobOptions
        {
            Group = group,
            Priority = 10,
            BusyPolicy = JobBusyPolicy.Skip,
            WaitTimeout = TimeSpan.FromSeconds(5)
        });

        job.Group.Should().BeNull();
        job.Priority.Should().Be(10);
        job.BusyPolicy.Should().Be(JobBusyPolicy.Skip);
        job.WaitTimeout.Should().Be(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void Ctor_ValidGroup_PreservesMutexConfiguration()
    {
        var job = new ScheduledJob(typeof(SimpleSyncJob), "* * * * *", options: new JobOptions
        {
            Group = "etl",
            Priority = -5,
            BusyPolicy = JobBusyPolicy.Wait,
            WaitTimeout = TimeSpan.FromMinutes(2)
        });

        job.Group.Should().Be("etl");
        job.Priority.Should().Be(-5);
        job.BusyPolicy.Should().Be(JobBusyPolicy.Wait);
        job.WaitTimeout.Should().Be(TimeSpan.FromMinutes(2));
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 3. 执行状态守卫与 WaitForCompletionAsync
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void TryBeginExecution_AndEndExecution_GuardsReentry()
    {
        var job = new ScheduledJob(typeof(SimpleSyncJob), "* * * * *");

        job.TryBeginExecution().Should().BeTrue();
        job.IsRunning.Should().BeTrue();

        job.TryBeginExecution().Should().BeFalse();

        job.EndExecution();
        job.IsRunning.Should().BeFalse();

        job.TryBeginExecution().Should().BeTrue();
    }

    [Fact]
    public async Task SetRunningTask_WithExecutionId_IgnoresStaleExecutionId()
    {
        var job = new ScheduledJob(typeof(SimpleSyncJob), "* * * * *");

        job.TryBeginExecution(out var id1).Should().BeTrue();
        job.EndExecution();

        // id1 已结束，尝试回填未完成 Task 不应生效
        var staleTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        job.SetRunningTask(id1, staleTcs.Task);

        // WaitForCompletionAsync 应立即完成，不会卡在 staleTcs
        await job.WaitForCompletionAsync().WaitAsync(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task WaitForCompletionAsync_NoRunningTask_CompletesImmediately()
    {
        var job = new ScheduledJob(typeof(SimpleSyncJob), "* * * * *");

        await job.WaitForCompletionAsync().WaitAsync(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task WaitForCompletionAsync_RunningTask_WaitsUntilFinished()
    {
        var job = new ScheduledJob(typeof(SimpleSyncJob), "* * * * *");
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        job.SetRunningTask(tcs.Task);

        var waitTask = job.WaitForCompletionAsync();
        waitTask.IsCompleted.Should().BeFalse();

        tcs.SetResult();
        await waitTask.WaitAsync(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task WaitForCompletionAsync_FaultedTask_SwallowsException()
    {
        var job = new ScheduledJob(typeof(SimpleSyncJob), "* * * * *");
        job.SetRunningTask(Task.FromException(new InvalidOperationException("inner failure")));

        var act = () => job.WaitForCompletionAsync();
        await act.Should().NotThrowAsync();
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 4. 执行历史滑动窗口（上限 10 条）与跳过统计
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void History_Empty_ReturnsDefaults()
    {
        var job = new ScheduledJob(typeof(SimpleSyncJob), "* * * * *");

        job.GetHistory().Should().BeEmpty();
        job.GetLastHistory().Should().BeNull();
        job.GetSuccessCount().Should().Be(0);
        job.GetFailureCount().Should().Be(0);
    }

    [Fact]
    public void RecordExecution_OverTenEntries_RetainsMostRecentTenInOrder()
    {
        var job = new ScheduledJob(typeof(SimpleSyncJob), "* * * * *");
        var baseTime = SchedulerTestHelper.DefaultStartUtc;

        // 第 1..5 次失败，第 6..15 次成功
        for (int i = 1; i <= 15; i++)
        {
            job.RecordExecution(new JobExecutionHistory
            {
                ExecutedAt = baseTime.AddMinutes(i),
                Duration = TimeSpan.FromMilliseconds(i),
                Success = i > 5,
                ErrorMessage = i <= 5 ? $"err-{i}" : null
            });
        }

        var history = job.GetHistory().ToList();
        history.Should().HaveCount(10);
        // 保留的是第 6..15 次（全成功），前 5 次失败已被 FIFO 挤出
        history[0].ExecutedAt.Should().Be(baseTime.AddMinutes(6));
        history[^1].ExecutedAt.Should().Be(baseTime.AddMinutes(15));
        job.GetLastHistory()!.ExecutedAt.Should().Be(baseTime.AddMinutes(15));
        job.GetSuccessCount().Should().Be(10);
        job.GetFailureCount().Should().Be(0);
    }

    [Fact]
    public void RecordExecution_MixedSuccessAndFailure_CountsWindowAccurately()
    {
        var job = new ScheduledJob(typeof(SimpleSyncJob), "* * * * *");

        for (int i = 0; i < 7; i++)
        {
            job.RecordExecution(new JobExecutionHistory { Success = i % 2 == 0 });
        }

        job.GetHistory().Should().HaveCount(7);
        job.GetSuccessCount().Should().Be(4);
        job.GetFailureCount().Should().Be(3);
    }

    [Fact]
    public void RecordSkip_IncrementsCount_UsesTimeProvider_DoesNotPolluteHistory()
    {
        var time = SchedulerTestHelper.CreateFakeTime();
        var job = new ScheduledJob(typeof(SimpleSyncJob), "* * * * *", null, null, null, time);

        job.SkippedCount.Should().Be(0);
        job.LastSkippedAt.Should().BeNull();
        job.LastSkipReason.Should().BeNull();

        job.RecordSkip("原因一");
        time.Advance(TimeSpan.FromMinutes(3));
        job.RecordSkip("原因二");

        job.SkippedCount.Should().Be(2);
        job.LastSkippedAt.Should().Be(SchedulerTestHelper.DefaultStartUtc.AddMinutes(3));
        job.LastSkipReason.Should().Be("原因二");
        job.GetHistory().Should().BeEmpty();
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 5. 多线程并发安全
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    [Trait("Category", "Concurrency")]
    public async Task TryBeginExecution_ConcurrentCalls_ExactlyOneSucceeds()
    {
        var job = new ScheduledJob(typeof(SimpleSyncJob), "* * * * *");
        using var startGate = new ManualResetEventSlim(false);

        var tasks = Enumerable.Range(0, 64)
            .Select(_ => Task.Run(() =>
            {
                startGate.Wait();
                return job.TryBeginExecution();
            }))
            .ToArray();

        startGate.Set();
        var results = await Task.WhenAll(tasks);

        results.Count(r => r).Should().Be(1);
    }

    [Fact]
    [Trait("Category", "Concurrency")]
    public async Task RecordExecutionAndRead_ConcurrentCalls_NeverThrowsOrExceedsCapacity()
    {
        var job = new ScheduledJob(typeof(SimpleSyncJob), "* * * * *");

        var writers = Enumerable.Range(0, 10).Select(t => Task.Run(() =>
        {
            for (int i = 0; i < 50; i++)
            {
                job.RecordExecution(new JobExecutionHistory { Success = (i + t) % 2 == 0 });
                job.RecordSkip($"skip-{t}-{i}");
            }
        }));

        var readers = Enumerable.Range(0, 10).Select(readerIdx => Task.Run(() =>
        {
            _ = readerIdx;
            for (int i = 0; i < 50; i++)
            {
                var h = job.GetHistory();
                h.Count.Should().BeLessThanOrEqualTo(10);
                _ = job.GetLastHistory();
                _ = job.GetSuccessCount();
                _ = job.GetFailureCount();
                _ = job.SkippedCount;
                _ = job.LastSkippedAt;
                _ = job.LastSkipReason;
            }
        }));

        var act = () => Task.WhenAll(writers.Concat(readers));
        await act.Should().NotThrowAsync();

        job.GetHistory().Should().HaveCount(10);
        job.SkippedCount.Should().Be(500);
    }
}
