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

using Lunarium.Scheduler.IntegrationTests.Helpers;
using Lunarium.Scheduler.Internal;

namespace Lunarium.Scheduler.IntegrationTests.EndToEnd;

/// <summary>
/// 真实系统时钟（仅使用公开构造函数与 TimeProvider.System）端到端冒烟测试
/// </summary>
[Trait("Category", "Integration")]
public class RealClockSmokeTests
{
    private static TimeZoneInfo FindTz(string ianaId, string windowsId)
        => TimeZoneInfo.TryFindSystemTimeZoneById(ianaId, out var tz) ? tz : TimeZoneInfo.FindSystemTimeZoneById(windowsId);

    // ─────────────────────────────────────────────────────────────────────────
    // 1. 公开 API + 真实 TimeProvider.System 快速全流程冒烟（毫秒级）
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task PublicApi_WithRealSystemClock_SchedulesMultiTimeZoneJobsAndDisposesCleanly()
    {
        var logProvider = new InMemoryLoggerProvider();
        using var loggerFactory = LoggerFactory.Create(b => b.AddProvider(logProvider));

        await using var provider = new ServiceCollection()
            .AddSingleton<IModuleDataService>(new ModuleDataService("Smoke"))
            .AddScoped<ModuleSyncJob>()
            .AddScoped<ModuleAsyncJob>()
            .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });

        // 仅使用公开构造函数（真实 TimeProvider.System）
        var scheduler = new LunariumScheduler(provider, loggerFactory.CreateLogger<LunariumScheduler>());

        var tokyo = FindTz("Asia/Tokyo", "Tokyo Standard Time");
        var ny = FindTz("America/New_York", "Eastern Standard Time");

        scheduler
            .ScheduleDaily<ModuleSyncJob>(4, 30, name: "东京每日", timeZone: tokyo)
            .ScheduleWeeklyAsync<ModuleAsyncJob>(DayOfWeek.Monday, 9, 0, name: "纽约每周", timeZone: ny);

        scheduler.Start();
        scheduler.IsRunning.Should().BeTrue();

        await IntegrationWaitHelper.WaitUntilAsync(() =>
            scheduler.GetJobs().All(j => j.IsScheduled && j.NextRun.HasValue));

        var now = DateTimeOffset.UtcNow;
        var jobs = scheduler.GetJobs();
        jobs.Should().HaveCount(2);
        jobs[0].NextRun!.Value.Should().BeAfter(now.AddSeconds(-5));
        jobs[1].NextRun!.Value.Should().BeAfter(now.AddSeconds(-5));
        TimeZoneInfo.ConvertTime(jobs[0].NextRun!.Value, tokyo).Hour.Should().Be(4);
        TimeZoneInfo.ConvertTime(jobs[0].NextRun!.Value, tokyo).Minute.Should().Be(30);

        var summary = scheduler.GetAllJobsInfo();
        summary.Should().Contain("调度器状态: 运行中");
        summary.Should().Contain("东京每日");
        summary.Should().Contain("纽约每周");

        // 重启与销毁
        scheduler.Stop();
        scheduler.IsRunning.Should().BeFalse();
        scheduler.Start();
        scheduler.IsRunning.Should().BeTrue();

        await scheduler.DisposeAsync();
        scheduler.IsRunning.Should().BeFalse();
        scheduler.GetJobs().Should().BeEmpty();
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 2. 真实系统计时器驱动 JobGroupGate 短超时与释放
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task JobGroupGate_WithRealSystemTimer_EnforcesRealWaitTimeout()
    {
        var gate = new JobGroupGate(); // 默认 TimeProvider.System
        var holder = await gate.EnterAsync(10, JobBusyPolicy.Skip, null, CancellationToken.None);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var timedOut = await gate.EnterAsync(5, JobBusyPolicy.Wait, TimeSpan.FromMilliseconds(80), CancellationToken.None);
        sw.Stop();

        timedOut.Outcome.Should().Be(JobGateOutcome.TimedOut);
        timedOut.Lease.Should().BeNull();
        sw.ElapsedMilliseconds.Should().BeGreaterThanOrEqualTo(50);

        holder.Lease!.Dispose();
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 3. 真实墙钟跨整分钟端到端触发（标记 Category=Slow，常规 CI 过滤跳过）
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    [Trait("Category", "Slow")]
    public async Task RealWallClock_EveryMinuteCron_FiresEndToEndWithin65Seconds()
    {
        var fired = new TaskCompletionSource<JobExecutionContext?>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var provider = new ServiceCollection()
            .AddSingleton(fired)
            .AddScoped<WallClockProbeJob>()
            .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        await using var scheduler = new LunariumScheduler(provider);
        scheduler.ScheduleAsync<WallClockProbeJob>("* * * * *", name: "WallClockSmoke");
        scheduler.Start();

        var ctx = await fired.Task.WaitAsync(TimeSpan.FromSeconds(65));
        ctx.Should().NotBeNull();
        ctx!.Name.Should().Be("WallClockSmoke");
        ctx.Job.IsExecuting.Should().BeTrue();
    }

    private sealed class WallClockProbeJob(TaskCompletionSource<JobExecutionContext?> fired) : IAsyncJob
    {
        public Task ExecuteAsync()
        {
            fired.TrySetResult(JobExecutionContext.Current);
            return Task.CompletedTask;
        }
    }
}
