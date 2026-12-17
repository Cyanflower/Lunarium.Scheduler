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
/// LunariumScheduler 查询 API（GetJobs / GetJob / GetJobInfo / GetAllJobsInfo）一致性与格式化测试
/// </summary>
[Trait("Category", "Unit")]
public class SchedulerQueryAndFormattingTests
{
    [Fact]
    public async Task GetJobs_ReturnsSnapshotsInRegistrationOrder()
    {
        await using var provider = new ServiceCollection().BuildServiceProvider();
        await using var scheduler = new LunariumScheduler(provider);

        scheduler.GetJobs().Should().BeEmpty();

        scheduler.Schedule<SimpleSyncJob>("0 1 * * *", name: "First");
        scheduler.ScheduleAsync<SimpleAsyncJob>("0 2 * * *", name: "Second");
        scheduler.Schedule<SecondSyncJob>("0 3 * * *", name: "Third");

        var jobs = scheduler.GetJobs();
        jobs.Select(j => j.Name).Should().Equal("First", "Second", "Third");
    }

    [Fact]
    public async Task GetJob_GenericAndByName_HandlesFoundMissingAndWhitespace()
    {
        await using var provider = new ServiceCollection().BuildServiceProvider();
        await using var scheduler = new LunariumScheduler(provider);

        scheduler.Schedule<SimpleSyncJob>("0 1 * * *", name: "SyncOne");
        scheduler.ScheduleAsync<SimpleAsyncJob>("0 2 * * *", name: "AsyncOne");

        // GetJob<T> 同时支持同步与异步任务
        scheduler.GetJob<SimpleSyncJob>()!.Name.Should().Be("SyncOne");
        scheduler.GetJob<SimpleAsyncJob>()!.Name.Should().Be("AsyncOne");
        scheduler.GetJob<SecondSyncJob>().Should().BeNull();

        // GetJob(string)
        scheduler.GetJob("SyncOne")!.JobType.Should().Be(typeof(SimpleSyncJob));
        scheduler.GetJob("AsyncOne")!.JobType.Should().Be(typeof(SimpleAsyncJob));
        scheduler.GetJob("Missing").Should().BeNull();
        scheduler.GetJob(null!).Should().BeNull();
        scheduler.GetJob("").Should().BeNull();
        scheduler.GetJob("   ").Should().BeNull();
    }

    [Fact]
    public async Task GetJobInfo_MatchesJobInfoToStringExactly_AndReturnsNullWhenMissing()
    {
        await using var provider = new ServiceCollection().BuildServiceProvider();
        await using var scheduler = new LunariumScheduler(provider);

        scheduler.Schedule<SimpleSyncJob>("0 4 * * *", name: "DailyReport");
        scheduler.ScheduleAsync<SimpleAsyncJob>("*/5 * * * *", name: "AsyncSync");

        scheduler.GetJobInfo<SimpleSyncJob>().Should().Be(scheduler.GetJob<SimpleSyncJob>()!.ToString());
        scheduler.GetJobInfo("DailyReport").Should().Be(scheduler.GetJob("DailyReport")!.ToString());
        scheduler.GetJobInfo("AsyncSync").Should().Be(scheduler.GetJob("AsyncSync")!.ToString());

        scheduler.GetJobInfo<SecondSyncJob>().Should().BeNull();
        scheduler.GetJobInfo("DoesNotExist").Should().BeNull();
        scheduler.GetJobInfo("   ").Should().BeNull();
    }

    [Fact]
    public async Task GetAllJobsInfo_EmptyAndPopulated_ReflectsStateAndJobSections()
    {
        var time = SchedulerTestHelper.CreateFakeTime();
        await using var provider = new ServiceCollection().BuildServiceProvider();
        await using var scheduler = new LunariumScheduler(provider, null, time);

        // 停止且无任务
        var emptyText = scheduler.GetAllJobsInfo();
        emptyText.Should().Contain("调度器状态: 已停止");
        emptyText.Should().Contain("已注册任务数: 0");
        emptyText.Should().Contain("尚未注册任何任务");

        // 注册两个任务并启动
        scheduler.Schedule<SimpleSyncJob>("0 4 * * *", name: "JobA");
        scheduler.ScheduleAsync<SimpleAsyncJob>("0 5 * * *", name: "JobB");
        scheduler.Start();
        await time.WaitForTimersAsync(2);

        var runningText = scheduler.GetAllJobsInfo();
        runningText.Should().Contain("调度器状态: 运行中");
        runningText.Should().Contain("已注册任务数: 2");
        runningText.Should().Contain("-------------------- 任务 [1] --------------------");
        runningText.Should().Contain("-------------------- 任务 [2] --------------------");
        runningText.Should().Contain("任务名称: JobA");
        runningText.Should().Contain("任务名称: JobB");
    }
}
