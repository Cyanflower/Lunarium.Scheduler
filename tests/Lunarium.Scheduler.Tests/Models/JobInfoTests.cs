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

namespace Lunarium.Scheduler.Tests.Models;

/// <summary>
/// JobInfo / JobGroupInfo 快照属性映射、深拷贝隔离与 ToString() 全分支格式化测试
/// </summary>
[Trait("Category", "Unit")]
public class JobInfoTests
{
    // ─────────────────────────────────────────────────────────────────────────
    // 1. 快照属性与深拷贝隔离
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void JobInfo_CapturesAllPropertiesFromScheduledJob()
    {
        var time = SchedulerTestHelper.CreateFakeTime();
        var tokyo = TimeZoneTestHelper.Tokyo;
        var job = new ScheduledJob(
            typeof(SimpleAsyncJob),
            "0 9 * * *",
            name: null,
            timeZone: null,
            options: new JobOptions
            {
                Name = "东京同步",
                TimeZone = tokyo,
                Group = "sync",
                Priority = 50,
                BusyPolicy = JobBusyPolicy.Wait,
                WaitTimeout = TimeSpan.FromSeconds(30)
            },
            timeProvider: time);

        var nextRun = SchedulerTestHelper.DefaultStartUtc.AddHours(1);
        var lastRun = SchedulerTestHelper.DefaultStartUtc.AddHours(-1);
        job.NextRun = nextRun;
        job.LastRun = lastRun;
        job.TryBeginExecution().Should().BeTrue();
        var loopTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        job.LoopTask = loopTcs.Task;
        job.RecordSkip("互斥组忙碌");
        job.RecordExecution(new JobExecutionHistory
        {
            ExecutedAt = lastRun,
            Duration = TimeSpan.FromMilliseconds(42.5),
            Success = true
        });

        var info = new JobInfo(job);

        info.Name.Should().Be("东京同步");
        info.JobType.Should().Be(typeof(SimpleAsyncJob));
        info.Cron.Should().Be("0 9 * * *");
        info.ExecutionMode.Should().Be(JobExecutionMode.Async);
        info.TimeZone.Should().BeSameAs(tokyo);
        info.NextRun.Should().Be(nextRun);
        info.LastRun.Should().Be(lastRun);
        info.IsScheduled.Should().BeTrue();
        info.IsExecuting.Should().BeTrue();

        info.Group.Should().NotBeNull();
        info.Group!.Name.Should().Be("sync");
        info.Group.Priority.Should().Be(50);
        info.Group.BusyPolicy.Should().Be(JobBusyPolicy.Wait);
        info.Group.WaitTimeout.Should().Be(TimeSpan.FromSeconds(30));

        info.SkippedCount.Should().Be(1);
        info.LastSkippedAt.Should().Be(SchedulerTestHelper.DefaultStartUtc);
        info.LastSkipReason.Should().Be("互斥组忙碌");

        info.History.Should().HaveCount(1);
        info.SuccessCount.Should().Be(1);
        info.FailureCount.Should().Be(0);
        info.LastExecution.Should().NotBeNull();
        info.LastExecution!.Duration.Should().Be(TimeSpan.FromMilliseconds(42.5));

        loopTcs.SetResult();
    }

    [Fact]
    public void JobInfo_IsIsolatedSnapshot_AndDeepCopiesHistory()
    {
        var job = new ScheduledJob(typeof(SimpleSyncJob), "* * * * *");
        job.RecordExecution(new JobExecutionHistory
        {
            ExecutedAt = SchedulerTestHelper.DefaultStartUtc,
            Duration = TimeSpan.FromMilliseconds(10),
            Success = false,
            ErrorMessage = "original error",
            StackTrace = "original stack"
        });

        var snapshot1 = new JobInfo(job);

        // 篡改快照内的历史对象
        snapshot1.History[0].ErrorMessage = "tampered";
        snapshot1.History[0].Success = true;

        // 变更原始 ScheduledJob 状态
        job.RecordExecution(new JobExecutionHistory { Success = true });
        job.RecordSkip("later skip");
        job.TryBeginExecution();

        // snapshot1 不受后续 ScheduledJob 变更影响
        snapshot1.History.Should().HaveCount(1);
        snapshot1.SkippedCount.Should().Be(0);
        snapshot1.IsExecuting.Should().BeFalse();

        // 再次采集快照不受 snapshot1 篡改影响
        var snapshot2 = new JobInfo(job);
        snapshot2.History.Should().HaveCount(2);
        snapshot2.History[0].ErrorMessage.Should().Be("original error");
        snapshot2.History[0].Success.Should().BeFalse();
        snapshot2.History[0].StackTrace.Should().Be("original stack");
    }

    [Fact]
    public void JobInfo_IsScheduled_FalseWhenLoopTaskNullOrCompleted()
    {
        var job = new ScheduledJob(typeof(SimpleSyncJob), "* * * * *");
        new JobInfo(job).IsScheduled.Should().BeFalse();

        job.LoopTask = Task.CompletedTask;
        new JobInfo(job).IsScheduled.Should().BeFalse();
    }

    [Fact]
    public void JobInfo_WhenScheduledJobNameClearedToNull_FallsBackToEmptyString()
    {
        var job = new ScheduledJob(typeof(SimpleSyncJob), "* * * * *") { Name = null };

        var info = new JobInfo(job);

        info.Name.Should().BeEmpty();
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 2. ToString() 全分支格式化验证
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void ToString_MinimalSyncJobUnscheduledNoHistory_ContainsExpectedFallbackLabels()
    {
        var job = new ScheduledJob(typeof(SimpleSyncJob), "0 4 * * *", name: "最小任务");
        var text = new JobInfo(job).ToString();

        text.Should().Contain("任务名称: 最小任务");
        text.Should().Contain("任务类型: SimpleSyncJob");
        text.Should().Contain("Cron 表达式: 0 4 * * *");
        text.Should().Contain("任务模式: 同步");
        text.Should().Contain("下次执行: 未调度");
        text.Should().Contain("上次执行: 从未执行");
        text.Should().Contain("运行状态: 未调度");
        text.Should().Contain("是否正在执行: 否");
        text.Should().Contain("执行历史: 无");
        text.Should().NotContain("互斥组:");
        text.Should().NotContain("跳过次数:");
    }

    [Theory]
    [InlineData(JobBusyPolicy.Ignore, "忽略(并发执行)")]
    [InlineData(JobBusyPolicy.Skip, "跳过")]
    [InlineData(JobBusyPolicy.Wait, "等待")]
    public void ToString_WithGroupAndBusyPolicy_RendersPolicyDescription(JobBusyPolicy policy, string expectedText)
    {
        var job = new ScheduledJob(typeof(SimpleAsyncJob), "* * * * *", options: new JobOptions
        {
            Group = "g1",
            Priority = 7,
            BusyPolicy = policy
        });

        var text = new JobInfo(job).ToString();

        text.Should().Contain("任务模式: 异步");
        text.Should().Contain("互斥组: g1");
        text.Should().Contain("优先级: 7");
        text.Should().Contain($"占用策略: {expectedText}");
        text.Should().NotContain("等待超时:");
    }

    [Fact]
    public void ToString_WithWaitTimeoutAndNonUtcTimeZoneAndSkipAndFailedHistory_RendersAllSections()
    {
        var time = SchedulerTestHelper.CreateFakeTime();
        var tokyo = TimeZoneTestHelper.Tokyo;
        var job = new ScheduledJob(
            typeof(SimpleSyncJob),
            "0 9 * * *",
            name: null,
            timeZone: null,
            options: new JobOptions
            {
                Name = "完整展示",
                TimeZone = tokyo,
                Group = "batch",
                Priority = 10,
                BusyPolicy = JobBusyPolicy.Wait,
                WaitTimeout = TimeSpan.FromSeconds(12.5)
            },
            timeProvider: time);

        var utcNext = new DateTimeOffset(2026, 6, 16, 0, 0, 0, TimeSpan.Zero); // Tokyo 09:00 +09:00
        var utcLast = new DateTimeOffset(2026, 6, 15, 0, 0, 0, TimeSpan.Zero);
        job.NextRun = utcNext;
        job.LastRun = utcLast;
        job.TryBeginExecution();
        var loopTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        job.LoopTask = loopTcs.Task;
        job.RecordSkip("互斥组忙碌");
        job.RecordExecution(new JobExecutionHistory
        {
            ExecutedAt = utcLast,
            Duration = TimeSpan.FromMilliseconds(250.25),
            Success = false,
            ErrorMessage = "数据库连接失败"
        });

        var text = new JobInfo(job).ToString();

        text.Should().Contain("下次执行 (UTC): 2026-06-16 00:00:00 +00:00");
        text.Should().Contain("下次执行 (本地): 2026-06-16 09:00:00 +09:00");
        text.Should().Contain("上次执行 (UTC): 2026-06-15 00:00:00 +00:00");
        text.Should().Contain("上次执行 (本地): 2026-06-15 09:00:00 +09:00");
        text.Should().Contain("运行状态: 已调度");
        text.Should().Contain("是否正在执行: 是");
        text.Should().Contain("等待超时: 12.5 秒");
        text.Should().Contain("跳过次数: 1");
        text.Should().Contain("最近跳过:");
        text.Should().Contain("(互斥组忙碌)");
        text.Should().Contain("执行历史记录数: 1");
        text.Should().Contain("成功次数: 0");
        text.Should().Contain("失败次数: 1");
        text.Should().Contain("结果: 失败");
        text.Should().Contain("错误: 数据库连接失败");

        loopTcs.SetResult();
    }

    [Fact]
    public void ToString_WithSucceededHistory_OmitsErrorLine()
    {
        var job = new ScheduledJob(typeof(SimpleSyncJob), "* * * * *");
        job.RecordExecution(new JobExecutionHistory
        {
            ExecutedAt = SchedulerTestHelper.DefaultStartUtc,
            Duration = TimeSpan.FromMilliseconds(5),
            Success = true
        });

        var text = new JobInfo(job).ToString();

        text.Should().Contain("结果: 成功");
        text.Should().NotContain("错误:");
    }

    [Fact]
    public void ToString_WithFailedHistoryButEmptyErrorMessage_OmitsErrorLine()
    {
        var job = new ScheduledJob(typeof(SimpleSyncJob), "* * * * *");
        job.RecordExecution(new JobExecutionHistory
        {
            ExecutedAt = SchedulerTestHelper.DefaultStartUtc,
            Duration = TimeSpan.FromMilliseconds(5),
            Success = false,
            ErrorMessage = null
        });

        var text = new JobInfo(job).ToString();

        text.Should().Contain("结果: 失败");
        text.Should().NotContain("错误:");
    }
}
