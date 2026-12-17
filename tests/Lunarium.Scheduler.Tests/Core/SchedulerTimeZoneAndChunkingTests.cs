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
/// 时区感知、夏令时（DST）、超长间隔自动分片（WaitUntilAsync）与无下次命中 Cron 退出测试
/// </summary>
[Trait("Category", "Unit")]
public class SchedulerTimeZoneAndChunkingTests
{
    private static readonly TimeSpan AssertTimeout = TimeSpan.FromSeconds(5);

    // ─────────────────────────────────────────────────────────────────────────
    // 1. 跨时区计算 NextRun（UTC / Asia/Tokyo / America/New_York）
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task TimeZones_SameCronNineAm_ComputesDistinctUtcNextRuns()
    {
        // 基准：2026-06-15 00:00:00 UTC（东京 09:00 刚好到达，下一跳是次日 09:00 +09:00 = 2026-06-16 00:00 UTC；
        // UTC 下一跳是 2026-06-15 09:00 UTC；纽约夏令时 EDT(-4) 下一跳是 2026-06-15 13:00 UTC）
        var startUtc = new DateTimeOffset(2026, 6, 15, 0, 0, 0, TimeSpan.Zero);
        var time = SchedulerTestHelper.CreateFakeTime(startUtc);
        var tokyo = TimeZoneTestHelper.Tokyo;
        var ny = TimeZoneTestHelper.NewYork;

        await using var provider = new ServiceCollection().BuildServiceProvider();
        await using var scheduler = new LunariumScheduler(provider, null, time);

        scheduler.Schedule<ControlledSyncJob<Tag1>>("0 9 * * *", name: "UtcJob", timeZone: TimeZoneInfo.Utc);
        scheduler.Schedule<ControlledSyncJob<Tag2>>("0 9 * * *", name: "TokyoJob", timeZone: tokyo);
        scheduler.Schedule<ControlledSyncJob<Tag3>>("0 9 * * *", name: "NyJob", timeZone: ny);

        scheduler.Start();
        await time.WaitForTimersAsync(3);

        var utcNext = scheduler.GetJob("UtcJob")!.NextRun!.Value;
        var tokyoNext = scheduler.GetJob("TokyoJob")!.NextRun!.Value;
        var nyNext = scheduler.GetJob("NyJob")!.NextRun!.Value;

        utcNext.Should().Be(new DateTimeOffset(2026, 6, 15, 9, 0, 0, TimeSpan.Zero));
        tokyoNext.Should().Be(new DateTimeOffset(2026, 6, 16, 0, 0, 0, TimeSpan.Zero));
        nyNext.Should().Be(new DateTimeOffset(2026, 6, 15, 13, 0, 0, TimeSpan.Zero));

        TimeZoneInfo.ConvertTime(tokyoNext, tokyo).Hour.Should().Be(9);
        TimeZoneInfo.ConvertTime(nyNext, ny).Hour.Should().Be(9);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 2. 夏令时（DST）春季跳变与秋季回拨
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Dst_SpringForward_SkippedLocalTimeDoesNotThrowAndAdvancesCleanly()
    {
        // 美国东部夏令时 2026-03-08 02:00 EST(-5) 跳至 03:00 EDT(-4)，02:30 不存在
        var ny = TimeZoneTestHelper.NewYork;
        var startUtc = new DateTimeOffset(2026, 3, 8, 6, 0, 0, TimeSpan.Zero); // 01:00 EST
        var time = SchedulerTestHelper.CreateFakeTime(startUtc);
        var (provider, controller) = SchedulerTestHelper.CreateSyncProvider<Tag1>();
        await using var _ = provider;
        await using var scheduler = new LunariumScheduler(provider, null, time);

        scheduler.Schedule<ControlledSyncJob<Tag1>>("30 2 * * *", name: "SpringDst", timeZone: ny);
        scheduler.Start();
        await time.WaitForTimersAsync(1);

        var nextRun = scheduler.GetJob("SpringDst")!.NextRun!.Value;
        // Cronos 对缺失的 02:30 会调整到跳变后的合法时刻并可正常触发
        nextRun.Should().BeAfter(startUtc);

        time.Advance(nextRun - startUtc);
        await controller.WaitForExecutionAsync(1);
        controller.ExecutionCount.Should().Be(1);
    }

    [Fact]
    public async Task Dst_FallBack_AmbiguousHourFiresWithoutInfiniteLoop()
    {
        // 美国东部 2026-11-01 02:00 EDT(-4) 回拨为 01:00 EST(-5)，01:30 出现两次（05:30 UTC 与 06:30 UTC）
        var ny = TimeZoneTestHelper.NewYork;
        var startUtc = new DateTimeOffset(2026, 11, 1, 5, 0, 0, TimeSpan.Zero); // 01:00 EDT
        var time = SchedulerTestHelper.CreateFakeTime(startUtc);
        var (provider, controller) = SchedulerTestHelper.CreateSyncProvider<Tag2>();
        await using var _ = provider;
        await using var scheduler = new LunariumScheduler(provider, null, time);

        scheduler.Schedule<ControlledSyncJob<Tag2>>("30 1 * * *", name: "FallDst", timeZone: ny);
        scheduler.Start();
        await time.WaitForTimersAsync(1);

        var firstNext = scheduler.GetJob("FallDst")!.NextRun!.Value;
        firstNext.Should().Be(new DateTimeOffset(2026, 11, 1, 5, 30, 0, TimeSpan.Zero));

        time.Advance(TimeSpan.FromMinutes(30));
        await controller.WaitForExecutionAsync(1);
        await time.WaitForTimersAsync(2);

        // 下一次命中必须严格晚于第一次（绝不死循环停留在同一时刻）
        var secondNext = scheduler.GetJob("FallDst")!.NextRun!.Value;
        secondNext.Should().BeAfter(firstNext);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 3. 长间隔分片等待（WaitUntilAsync：> 1 天与 > 49.7 天上限）
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task WaitUntilAsync_TargetAlreadyPassed_ReturnsImmediately()
    {
        var time = SchedulerTestHelper.CreateFakeTime();
        var past = SchedulerTestHelper.DefaultStartUtc.AddSeconds(-5);

        await LunariumScheduler.WaitUntilAsync(past, time, CancellationToken.None).WaitAsync(AssertTimeout);
        time.CreatedTimerCount.Should().Be(0);
    }

    [Fact]
    public async Task WaitUntilAsync_IntervalExceeding50Days_ChunksByOneDayAndCompletesAtTarget()
    {
        var time = SchedulerTestHelper.CreateFakeTime();
        // 55 天 > Task.Delay 的 ~49.7 天单次上限
        var target = SchedulerTestHelper.DefaultStartUtc.AddDays(55).AddHours(3);

        var waitTask = LunariumScheduler.WaitUntilAsync(target, time, CancellationToken.None);

        for (int day = 1; day <= 55; day++)
        {
            await time.WaitForTimersAsync(day);
            waitTask.IsCompleted.Should().BeFalse();
            time.Advance(TimeSpan.FromDays(1));
        }

        // 最后剩余 3 小时分片
        await time.WaitForTimersAsync(56);
        waitTask.IsCompleted.Should().BeFalse();
        time.Advance(TimeSpan.FromHours(3));

        await waitTask.WaitAsync(AssertTimeout);
        time.CreatedTimerCount.Should().Be(56);
    }

    [Fact]
    public async Task Schedule_MultiDayCron_ChunksWaitAndFiresExactlyAtTarget()
    {
        // 从 2026-06-15 10:00 UTC 到 2026-06-18 10:00 UTC（3 天 = 3 个 1 天分片）
        var time = SchedulerTestHelper.CreateFakeTime(new DateTimeOffset(2026, 6, 15, 10, 0, 0, TimeSpan.Zero));
        var (provider, controller) = SchedulerTestHelper.CreateSyncProvider<Tag3>();
        await using var _ = provider;
        await using var scheduler = new LunariumScheduler(provider, null, time);

        scheduler.Schedule<ControlledSyncJob<Tag3>>("0 10 18 6 *", name: "ThreeDaysLater");
        scheduler.Start();

        for (int day = 1; day <= 2; day++)
        {
            await time.WaitForTimersAsync(day);
            time.Advance(TimeSpan.FromDays(1));
            controller.ExecutionCount.Should().Be(0);
        }

        await time.WaitForTimersAsync(3);
        time.Advance(TimeSpan.FromDays(1));
        await controller.WaitForExecutionAsync(1);

        controller.ExecutionCount.Should().Be(1);
    }

    [Fact]
    public async Task Schedule_LongWaitCanceledMidChunk_ExitsCleanly()
    {
        var time = SchedulerTestHelper.CreateFakeTime();
        var logger = new RecordingLogger();
        var (provider, controller) = SchedulerTestHelper.CreateSyncProvider<Tag4>();
        await using var _ = provider;
        await using var scheduler = new LunariumScheduler(provider, logger, time);

        scheduler.Schedule<ControlledSyncJob<Tag4>>("0 0 1 1 *", name: "YearlyJob");
        scheduler.Start();
        await time.WaitForTimersAsync(1);

        time.Advance(TimeSpan.FromDays(1));
        await time.WaitForTimersAsync(2);

        scheduler.Stop();
        await logger.WaitForLogAsync(l => l.Level == LogLevel.Debug && l.Message.Contains("调度循环被取消"));
        await SchedulerTestHelper.WaitUntilConditionAsync(() => !scheduler.GetJob("YearlyJob")!.IsScheduled);
        controller.ExecutionCount.Should().Be(0);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 4. 永无下次命中的 Cron（如 2 月 31 日）优雅退出循环
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Schedule_CronWithNoNextOccurrence_LogsWarningAndExitsLoop()
    {
        var time = SchedulerTestHelper.CreateFakeTime();
        var logger = new RecordingLogger();
        await using var provider = new ServiceCollection().BuildServiceProvider();
        await using var scheduler = new LunariumScheduler(provider, logger, time);

        // 2 月 31 日永不出现，Cronos.GetNextOccurrence 返回 null
        scheduler.Schedule<SimpleSyncJob>("0 0 31 2 *", name: "Feb31");
        scheduler.Start();

        await logger.WaitForLogAsync(l =>
            l.Level == LogLevel.Warning && l.Message.Contains("没有下次执行时间"));

        await SchedulerTestHelper.WaitUntilConditionAsync(() => !scheduler.GetJob("Feb31")!.IsScheduled);
        scheduler.GetJob("Feb31")!.NextRun.Should().BeNull();
    }
}
