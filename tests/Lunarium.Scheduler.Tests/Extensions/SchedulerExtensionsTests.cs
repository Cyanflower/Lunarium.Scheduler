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

namespace Lunarium.Scheduler.Tests.Extensions;

/// <summary>
/// SchedulerExtensions 全部 10 个同步/异步便捷扩展方法的 Cron 映射、边界防御与链式调用测试
/// </summary>
[Trait("Category", "Unit")]
public class SchedulerExtensionsTests
{
    private static LunariumScheduler CreateScheduler()
    {
        var sp = new ServiceCollection().BuildServiceProvider();
        return new LunariumScheduler(sp);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 1. Null 调度器防御（全 10 个方法）
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void AllSyncExtensions_NullScheduler_ThrowArgumentNullException()
    {
        LunariumScheduler nullScheduler = null!;

        ((Action)(() => nullScheduler.ScheduleDaily<SimpleSyncJob>(8))).Should().Throw<ArgumentNullException>().WithParameterName("scheduler");
        ((Action)(() => nullScheduler.ScheduleWeekly<SimpleSyncJob>(DayOfWeek.Monday, 8))).Should().Throw<ArgumentNullException>().WithParameterName("scheduler");
        ((Action)(() => nullScheduler.ScheduleMonthly<SimpleSyncJob>(1, 8))).Should().Throw<ArgumentNullException>().WithParameterName("scheduler");
        ((Action)(() => nullScheduler.ScheduleInterval<SimpleSyncJob>(5))).Should().Throw<ArgumentNullException>().WithParameterName("scheduler");
        ((Action)(() => nullScheduler.ScheduleHourly<SimpleSyncJob>(15))).Should().Throw<ArgumentNullException>().WithParameterName("scheduler");
    }

    [Fact]
    public void AllAsyncExtensions_NullScheduler_ThrowArgumentNullException()
    {
        LunariumScheduler nullScheduler = null!;

        ((Action)(() => nullScheduler.ScheduleDailyAsync<SimpleAsyncJob>(8))).Should().Throw<ArgumentNullException>().WithParameterName("scheduler");
        ((Action)(() => nullScheduler.ScheduleWeeklyAsync<SimpleAsyncJob>(DayOfWeek.Monday, 8))).Should().Throw<ArgumentNullException>().WithParameterName("scheduler");
        ((Action)(() => nullScheduler.ScheduleMonthlyAsync<SimpleAsyncJob>(1, 8))).Should().Throw<ArgumentNullException>().WithParameterName("scheduler");
        ((Action)(() => nullScheduler.ScheduleIntervalAsync<SimpleAsyncJob>(5))).Should().Throw<ArgumentNullException>().WithParameterName("scheduler");
        ((Action)(() => nullScheduler.ScheduleHourlyAsync<SimpleAsyncJob>(15))).Should().Throw<ArgumentNullException>().WithParameterName("scheduler");
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 2. ScheduleDaily / ScheduleDailyAsync
    // ─────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(0, 0, "0 0 * * *")]
    [InlineData(4, 0, "0 4 * * *")]
    [InlineData(23, 59, "59 23 * * *")]
    public void ScheduleDaily_ValidTime_GeneratesExpectedCron(int hour, int minute, string expectedCron)
    {
        var scheduler = CreateScheduler();
        var returned = scheduler.ScheduleDaily<SimpleSyncJob>(hour, minute, name: "daily", timeZone: TimeZoneTestHelper.Tokyo);

        returned.Should().BeSameAs(scheduler);
        var info = scheduler.GetJob<SimpleSyncJob>()!;
        info.Cron.Should().Be(expectedCron);
        info.ExecutionMode.Should().Be(JobExecutionMode.Sync);
        info.Name.Should().Be("daily");
        info.TimeZone.Should().BeSameAs(TimeZoneTestHelper.Tokyo);
    }

    [Theory]
    [InlineData(0, 0, "0 0 * * *")]
    [InlineData(9, 30, "30 9 * * *")]
    [InlineData(23, 59, "59 23 * * *")]
    public void ScheduleDailyAsync_ValidTime_GeneratesExpectedCron(int hour, int minute, string expectedCron)
    {
        var scheduler = CreateScheduler();
        var returned = scheduler.ScheduleDailyAsync<SimpleAsyncJob>(hour, minute);

        returned.Should().BeSameAs(scheduler);
        var info = scheduler.GetJob<SimpleAsyncJob>()!;
        info.Cron.Should().Be(expectedCron);
        info.ExecutionMode.Should().Be(JobExecutionMode.Async);
    }

    [Theory]
    [InlineData(-1, 0, "hour")]
    [InlineData(24, 0, "hour")]
    [InlineData(10, -1, "minute")]
    [InlineData(10, 60, "minute")]
    public void ScheduleDaily_AndAsync_InvalidTime_ThrowsArgumentOutOfRange(int hour, int minute, string paramName)
    {
        var scheduler = CreateScheduler();

        ((Action)(() => scheduler.ScheduleDaily<SimpleSyncJob>(hour, minute)))
            .Should().Throw<ArgumentOutOfRangeException>().WithParameterName(paramName);
        ((Action)(() => scheduler.ScheduleDailyAsync<SimpleAsyncJob>(hour, minute)))
            .Should().Throw<ArgumentOutOfRangeException>().WithParameterName(paramName);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 3. ScheduleWeekly / ScheduleWeeklyAsync
    // ─────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(DayOfWeek.Sunday, 0)]
    [InlineData(DayOfWeek.Monday, 1)]
    [InlineData(DayOfWeek.Tuesday, 2)]
    [InlineData(DayOfWeek.Wednesday, 3)]
    [InlineData(DayOfWeek.Thursday, 4)]
    [InlineData(DayOfWeek.Friday, 5)]
    [InlineData(DayOfWeek.Saturday, 6)]
    public void ScheduleWeekly_AndAsync_MapsAllDaysOfWeekCorrectly(DayOfWeek dayOfWeek, int expectedDayNum)
    {
        var scheduler = CreateScheduler();

        scheduler.ScheduleWeekly<SimpleSyncJob>(dayOfWeek, 8, 15).Should().BeSameAs(scheduler);
        scheduler.ScheduleWeeklyAsync<SimpleAsyncJob>(dayOfWeek, 20, 45).Should().BeSameAs(scheduler);

        scheduler.GetJob<SimpleSyncJob>()!.Cron.Should().Be($"15 8 * * {expectedDayNum}");
        scheduler.GetJob<SimpleAsyncJob>()!.Cron.Should().Be($"45 20 * * {expectedDayNum}");
    }

    [Theory]
    [InlineData(-1, 0, "hour")]
    [InlineData(24, 0, "hour")]
    [InlineData(8, -1, "minute")]
    [InlineData(8, 60, "minute")]
    public void ScheduleWeekly_AndAsync_InvalidTime_ThrowsArgumentOutOfRange(int hour, int minute, string paramName)
    {
        var scheduler = CreateScheduler();

        ((Action)(() => scheduler.ScheduleWeekly<SimpleSyncJob>(DayOfWeek.Monday, hour, minute)))
            .Should().Throw<ArgumentOutOfRangeException>().WithParameterName(paramName);
        ((Action)(() => scheduler.ScheduleWeeklyAsync<SimpleAsyncJob>(DayOfWeek.Monday, hour, minute)))
            .Should().Throw<ArgumentOutOfRangeException>().WithParameterName(paramName);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 4. ScheduleMonthly / ScheduleMonthlyAsync
    // ─────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(1, 0, 0, "0 0 1 * *")]
    [InlineData(15, 12, 30, "30 12 15 * *")]
    [InlineData(31, 23, 59, "59 23 31 * *")]
    public void ScheduleMonthly_AndAsync_ValidArgs_GenerateExpectedCron(int day, int hour, int minute, string expectedCron)
    {
        var scheduler = CreateScheduler();

        scheduler.ScheduleMonthly<SimpleSyncJob>(day, hour, minute).Should().BeSameAs(scheduler);
        scheduler.ScheduleMonthlyAsync<SimpleAsyncJob>(day, hour, minute).Should().BeSameAs(scheduler);

        scheduler.GetJob<SimpleSyncJob>()!.Cron.Should().Be(expectedCron);
        scheduler.GetJob<SimpleAsyncJob>()!.Cron.Should().Be(expectedCron);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(32)]
    public void ScheduleMonthly_AndAsync_InvalidDay_ThrowsArgumentOutOfRange(int day)
    {
        var scheduler = CreateScheduler();

        ((Action)(() => scheduler.ScheduleMonthly<SimpleSyncJob>(day, 9, 0)))
            .Should().Throw<ArgumentOutOfRangeException>().WithParameterName("day");
        ((Action)(() => scheduler.ScheduleMonthlyAsync<SimpleAsyncJob>(day, 9, 0)))
            .Should().Throw<ArgumentOutOfRangeException>().WithParameterName("day");
    }

    [Fact]
    public void ScheduleMonthly_AndAsync_InvalidTime_ThrowsArgumentOutOfRange()
    {
        var scheduler = CreateScheduler();

        ((Action)(() => scheduler.ScheduleMonthly<SimpleSyncJob>(1, 24, 0)))
            .Should().Throw<ArgumentOutOfRangeException>().WithParameterName("hour");
        ((Action)(() => scheduler.ScheduleMonthlyAsync<SimpleAsyncJob>(1, 0, 60)))
            .Should().Throw<ArgumentOutOfRangeException>().WithParameterName("minute");
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 5. ScheduleInterval / ScheduleIntervalAsync
    // ─────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(1, "*/1 * * * *")]
    [InlineData(5, "*/5 * * * *")]
    [InlineData(59, "*/59 * * * *")]
    public void ScheduleInterval_AndAsync_ValidMinutes_GenerateExpectedCron(int interval, string expectedCron)
    {
        var scheduler = CreateScheduler();

        scheduler.ScheduleInterval<SimpleSyncJob>(interval).Should().BeSameAs(scheduler);
        scheduler.ScheduleIntervalAsync<SimpleAsyncJob>(interval).Should().BeSameAs(scheduler);

        scheduler.GetJob<SimpleSyncJob>()!.Cron.Should().Be(expectedCron);
        scheduler.GetJob<SimpleAsyncJob>()!.Cron.Should().Be(expectedCron);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(60)]
    public void ScheduleInterval_AndAsync_InvalidMinutes_ThrowsArgumentOutOfRange(int interval)
    {
        var scheduler = CreateScheduler();

        ((Action)(() => scheduler.ScheduleInterval<SimpleSyncJob>(interval)))
            .Should().Throw<ArgumentOutOfRangeException>().WithParameterName("intervalMinutes");
        ((Action)(() => scheduler.ScheduleIntervalAsync<SimpleAsyncJob>(interval)))
            .Should().Throw<ArgumentOutOfRangeException>().WithParameterName("intervalMinutes");
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 6. ScheduleHourly / ScheduleHourlyAsync
    // ─────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(0, "0 * * * *")]
    [InlineData(30, "30 * * * *")]
    [InlineData(59, "59 * * * *")]
    public void ScheduleHourly_AndAsync_ValidMinute_GenerateExpectedCron(int minute, string expectedCron)
    {
        var scheduler = CreateScheduler();

        scheduler.ScheduleHourly<SimpleSyncJob>(minute).Should().BeSameAs(scheduler);
        scheduler.ScheduleHourlyAsync<SimpleAsyncJob>(minute).Should().BeSameAs(scheduler);

        scheduler.GetJob<SimpleSyncJob>()!.Cron.Should().Be(expectedCron);
        scheduler.GetJob<SimpleAsyncJob>()!.Cron.Should().Be(expectedCron);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(60)]
    public void ScheduleHourly_AndAsync_InvalidMinute_ThrowsArgumentOutOfRange(int minute)
    {
        var scheduler = CreateScheduler();

        ((Action)(() => scheduler.ScheduleHourly<SimpleSyncJob>(minute)))
            .Should().Throw<ArgumentOutOfRangeException>().WithParameterName("minute");
        ((Action)(() => scheduler.ScheduleHourlyAsync<SimpleAsyncJob>(minute)))
            .Should().Throw<ArgumentOutOfRangeException>().WithParameterName("minute");
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 7. Fluent 链式组合
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void FluentChaining_AllTenExtensionMethods_RegistersAllInOrder()
    {
        var scheduler = CreateScheduler();
        var tokyo = TimeZoneTestHelper.Tokyo;

        var result = scheduler
            .ScheduleDaily<ControlledSyncJob<Tag1>>(1, 10, "s-daily", tokyo)
            .ScheduleWeekly<ControlledSyncJob<Tag2>>(DayOfWeek.Friday, 2, 20, "s-weekly")
            .ScheduleMonthly<ControlledSyncJob<Tag3>>(10, 3, 30, "s-monthly")
            .ScheduleInterval<ControlledSyncJob<Tag4>>(15, "s-interval")
            .ScheduleHourly<ControlledSyncJob<Tag5>>(45, "s-hourly")
            .ScheduleDailyAsync<ControlledAsyncJob<Tag6>>(4, 5, "a-daily")
            .ScheduleWeeklyAsync<ControlledAsyncJob<Tag7>>(DayOfWeek.Sunday, 5, 15, "a-weekly")
            .ScheduleMonthlyAsync<ControlledAsyncJob<Tag8>>(20, 6, 25, "a-monthly")
            .ScheduleIntervalAsync<ControlledAsyncJob<Tag9>>(30, "a-interval")
            .ScheduleHourlyAsync<ControlledAsyncJob<Tag10>>(55, "a-hourly", tokyo);

        result.Should().BeSameAs(scheduler);
        var jobs = scheduler.GetJobs();
        jobs.Select(j => j.Name).Should().Equal(
            "s-daily", "s-weekly", "s-monthly", "s-interval", "s-hourly",
            "a-daily", "a-weekly", "a-monthly", "a-interval", "a-hourly");
        jobs[0].TimeZone.Should().BeSameAs(tokyo);
        jobs[^1].TimeZone.Should().BeSameAs(tokyo);
    }
}
