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
/// LunariumScheduler 构造、任务注册、重复防御、动态注册、移除与日志验证测试
/// </summary>
[Trait("Category", "Unit")]
public class SchedulerRegistrationTests
{
    private static ServiceProvider EmptyProvider() => new ServiceCollection().BuildServiceProvider();

    // ─────────────────────────────────────────────────────────────────────────
    // 1. 构造函数验证
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Ctor_NullServiceProvider_ThrowsArgumentNullException()
    {
        var act = () => new LunariumScheduler(null!);

        act.Should().Throw<ArgumentNullException>()
            .WithParameterName("serviceProvider");
    }

    [Fact]
    public async Task Ctor_NullLogger_UsesNullLoggerAndOperatesNormally()
    {
        await using var provider = EmptyProvider();
        await using var scheduler = new LunariumScheduler(provider, logger: null);

        scheduler.IsRunning.Should().BeFalse();
        scheduler.GetJobs().Should().BeEmpty();
        scheduler.Schedule<SimpleSyncJob>("* * * * *");
        scheduler.Start();
        scheduler.IsRunning.Should().BeTrue();
        scheduler.Stop();
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 2. 四种注册重载与参数校验
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Schedule_AndScheduleAsync_NullOptions_ThrowsArgumentNullException()
    {
        await using var provider = EmptyProvider();
        await using var scheduler = new LunariumScheduler(provider);

        ((Action)(() => scheduler.Schedule<SimpleSyncJob>("* * * * *", (JobOptions)null!)))
            .Should().Throw<ArgumentNullException>().WithParameterName("options");

        ((Action)(() => scheduler.ScheduleAsync<SimpleAsyncJob>("* * * * *", (JobOptions)null!)))
            .Should().Throw<ArgumentNullException>().WithParameterName("options");
    }

    [Fact]
    public async Task Schedule_DualInterfaceJob_ThrowsArgumentException()
    {
        await using var provider = EmptyProvider();
        await using var scheduler = new LunariumScheduler(provider);

        ((Action)(() => scheduler.Schedule<DualInterfaceJob>("* * * * *")))
            .Should().Throw<ArgumentException>().WithParameterName("jobType");

        ((Action)(() => scheduler.ScheduleAsync<DualInterfaceJob>("* * * * *")))
            .Should().Throw<ArgumentException>().WithParameterName("jobType");
    }

    [Fact]
    public async Task Schedule_AndScheduleAsync_WithOptions_StoresAllConfigurationAndLogs()
    {
        await using var provider = EmptyProvider();
        var logger = new RecordingLogger();
        await using var scheduler = new LunariumScheduler(provider, logger);

        scheduler.Schedule<SimpleSyncJob>("0 8 * * *", new JobOptions
        {
            Name = "同步任务",
            TimeZone = TimeZoneTestHelper.Tokyo,
            Group = "g",
            Priority = 10,
            BusyPolicy = JobBusyPolicy.Skip
        });

        scheduler.ScheduleAsync<SimpleAsyncJob>("*/5 * * * *", new JobOptions
        {
            Name = "异步任务",
            Group = "g",
            Priority = 5,
            BusyPolicy = JobBusyPolicy.Wait,
            WaitTimeout = TimeSpan.FromSeconds(10)
        });

        var syncInfo = scheduler.GetJob<SimpleSyncJob>()!;
        syncInfo.Name.Should().Be("同步任务");
        syncInfo.ExecutionMode.Should().Be(JobExecutionMode.Sync);
        syncInfo.Group!.Priority.Should().Be(10);

        var asyncInfo = scheduler.GetJob<SimpleAsyncJob>()!;
        asyncInfo.Name.Should().Be("异步任务");
        asyncInfo.ExecutionMode.Should().Be(JobExecutionMode.Async);
        asyncInfo.Group!.WaitTimeout.Should().Be(TimeSpan.FromSeconds(10));

        logger.Logs.Should().Contain(l => l.Level == LogLevel.Information && l.Message.Contains("已注册任务: 同步任务"));
        logger.Logs.Should().Contain(l => l.Level == LogLevel.Information && l.Message.Contains("已注册异步任务: 异步任务"));
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 3. 重复类型 / 重复名称 / 未设组提示警告
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Schedule_DuplicateJobType_ThrowsArgumentException()
    {
        await using var provider = EmptyProvider();
        await using var scheduler = new LunariumScheduler(provider);

        scheduler.Schedule<SimpleSyncJob>("* * * * *", name: "first");

        var act = () => scheduler.Schedule<SimpleSyncJob>("*/5 * * * *", name: "second");

        act.Should().Throw<ArgumentException>()
            .WithMessage("*SimpleSyncJob*不允许重复注册*");
        scheduler.GetJobs().Should().HaveCount(1);
        scheduler.GetJob<SimpleSyncJob>()!.Name.Should().Be("first");
    }

    [Fact]
    public async Task Schedule_DuplicateNameDifferentTypes_LogsWarningAndIgnoresSecond()
    {
        await using var provider = EmptyProvider();
        var logger = new RecordingLogger();
        await using var scheduler = new LunariumScheduler(provider, logger);

        scheduler.Schedule<SimpleSyncJob>("* * * * *", name: "shared-name");
        scheduler.Schedule<SecondSyncJob>("*/5 * * * *", name: "shared-name");

        scheduler.GetJobs().Should().HaveCount(1);
        scheduler.GetJob<SimpleSyncJob>().Should().NotBeNull();
        scheduler.GetJob<SecondSyncJob>().Should().BeNull();
        logger.Logs.Should().Contain(l => l.Level == LogLevel.Warning && l.Message.Contains("shared-name") && l.Message.Contains("忽略本次注册"));
    }

    [Fact]
    public async Task Schedule_WhitespaceName_FallsBackToJobTypeNameAndRemainsQueryable()
    {
        await using var provider = EmptyProvider();
        await using var scheduler = new LunariumScheduler(provider);

        scheduler.Schedule<SimpleSyncJob>("* * * * *", name: "   ");

        var info = scheduler.GetJob(nameof(SimpleSyncJob));
        info.Should().NotBeNull();
        scheduler.Remove(nameof(SimpleSyncJob)).Should().BeTrue();
    }

    [Theory]
    [InlineData(JobBusyPolicy.Skip, true)]
    [InlineData(JobBusyPolicy.Wait, true)]
    [InlineData(JobBusyPolicy.Ignore, false)]
    public async Task Schedule_WithoutGroup_LogsWarningOnlyWhenBusyPolicyIsNotIgnore(
        JobBusyPolicy policy,
        bool expectWarning)
    {
        await using var provider = EmptyProvider();
        var logger = new RecordingLogger();
        await using var scheduler = new LunariumScheduler(provider, logger);

        scheduler.Schedule<SimpleSyncJob>("* * * * *", new JobOptions
        {
            Group = "   ", // 空白组名归一化为 null
            BusyPolicy = policy
        });

        var hasWarning = logger.Logs.Any(l =>
            l.Level == LogLevel.Warning && l.Message.Contains("未设置互斥组"));

        hasWarning.Should().Be(expectWarning);
        scheduler.GetJobs().Should().HaveCount(1);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 4. 运行中动态注册
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Schedule_WhileRunning_StartsJobLoopImmediatelyAndExecutes()
    {
        var time = SchedulerTestHelper.CreateFakeTime();
        var logger = new RecordingLogger();
        var (provider, controller) = SchedulerTestHelper.CreateSyncProvider<Tag1>();
        await using var _ = provider;
        await using var scheduler = new LunariumScheduler(provider, logger, time);

        scheduler.Start();
        scheduler.Schedule<ControlledSyncJob<Tag1>>("* * * * *", name: "DynamicJob");

        await time.WaitForTimersAsync(1);
        scheduler.GetJob("DynamicJob")!.IsScheduled.Should().BeTrue();
        logger.Logs.Should().Contain(l => l.Level == LogLevel.Debug && l.Message.Contains("立即为任务 DynamicJob 创建调度"));

        time.Advance(TimeSpan.FromMinutes(1));
        await controller.WaitForExecutionAsync(1);

        controller.ExecutionCount.Should().Be(1);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 5. 移除任务（按类型与按名称）
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task RemoveGeneric_ExistingSyncJob_RemovesAndAllowsReRegistration()
    {
        var time = SchedulerTestHelper.CreateFakeTime();
        var logger = new RecordingLogger();
        var (provider, controller) = SchedulerTestHelper.CreateSyncProvider<Tag1>();
        await using var _ = provider;
        await using var scheduler = new LunariumScheduler(provider, logger, time);

        scheduler.Schedule<ControlledSyncJob<Tag1>>("* * * * *", name: "RemovableSync");
        scheduler.Start();
        await time.WaitForTimersAsync(1);

        scheduler.Remove<ControlledSyncJob<Tag1>>().Should().BeTrue();
        scheduler.GetJobs().Should().BeEmpty();

        // 推进时间确认已取消的循环不再执行
        time.Advance(TimeSpan.FromMinutes(5));
        await Task.Delay(30);
        controller.ExecutionCount.Should().Be(0);

        // 再次移除返回 false 并记警告
        scheduler.Remove<ControlledSyncJob<Tag1>>().Should().BeFalse();
        logger.Logs.Should().Contain(l => l.Level == LogLevel.Warning && l.Message.Contains("尝试移除不存在的任务"));

        // 移除后允许重新注册同一类型
        scheduler.Schedule<ControlledSyncJob<Tag1>>("* * * * *", name: "ReAdded");
        scheduler.GetJob("ReAdded").Should().NotBeNull();
    }

    [Fact]
    public async Task RemoveByName_HandlesValidAsyncJobAndInvalidOrMissingNames()
    {
        var time = SchedulerTestHelper.CreateFakeTime();
        var logger = new RecordingLogger();
        var (provider, controller) = SchedulerTestHelper.CreateAsyncProvider<Tag2>();
        await using var _ = provider;
        await using var scheduler = new LunariumScheduler(provider, logger, time);

        scheduler.ScheduleAsync<ControlledAsyncJob<Tag2>>("* * * * *", name: "AsyncToRemove");
        scheduler.Start();
        await time.WaitForTimersAsync(1);

        scheduler.Remove(null!).Should().BeFalse();
        scheduler.Remove("").Should().BeFalse();
        scheduler.Remove("   ").Should().BeFalse();
        scheduler.Remove("NonExistent").Should().BeFalse();
        logger.Logs.Should().Contain(l => l.Level == LogLevel.Warning && l.Message.Contains("NonExistent"));

        scheduler.Remove("AsyncToRemove").Should().BeTrue();
        scheduler.GetJob("AsyncToRemove").Should().BeNull();

        time.Advance(TimeSpan.FromMinutes(3));
        await Task.Delay(30);
        controller.ExecutionCount.Should().Be(0);
    }
}
