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

using System.Collections.Concurrent;
using Lunarium.Scheduler.Tests.Helpers;

namespace Lunarium.Scheduler.Tests.Core;

/// <summary>
/// LunariumScheduler 多线程 API 安全性与多任务并发执行上下文隔离压测
/// </summary>
[Collection("Stress")]
[Trait("Category", "Concurrency")]
public class SchedulerConcurrencyTests
{
    private static readonly TimeSpan AssertTimeout = TimeSpan.FromSeconds(10);

    // ─────────────────────────────────────────────────────────────────────────
    // 1. 并发混合调用 Register / Remove / GetJobs / GetAllJobsInfo / Start / Stop
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task ConcurrentPublicApiCalls_NeverThrowCollectionModifiedOrTornRead()
    {
        var time = SchedulerTestHelper.CreateFakeTime();
        await using var provider = new ServiceCollection()
            .AddTransient<ControlledSyncJob<Tag1>>()
            .AddTransient<ControlledSyncJob<Tag2>>()
            .AddTransient<ControlledSyncJob<Tag3>>()
            .AddTransient<ControlledAsyncJob<Tag4>>()
            .AddTransient<ControlledAsyncJob<Tag5>>()
            .AddSingleton(new JobController<Tag1>())
            .AddSingleton(new JobController<Tag2>())
            .AddSingleton(new JobController<Tag3>())
            .AddSingleton(new JobController<Tag4>())
            .AddSingleton(new JobController<Tag5>())
            .BuildServiceProvider();

        await using var scheduler = new LunariumScheduler(provider, null, time);
        scheduler.Start();

        var mutators = new[]
        {
            Task.Run(() => ToggleJob<ControlledSyncJob<Tag1>>(scheduler, "J1", isAsync: false)),
            Task.Run(() => ToggleJob<ControlledSyncJob<Tag2>>(scheduler, "J2", isAsync: false)),
            Task.Run(() => ToggleJob<ControlledSyncJob<Tag3>>(scheduler, "J3", isAsync: false)),
            Task.Run(() => ToggleJob<ControlledAsyncJob<Tag4>>(scheduler, "J4", isAsync: true)),
            Task.Run(() => ToggleJob<ControlledAsyncJob<Tag5>>(scheduler, "J5", isAsync: true))
        };

        var readers = Enumerable.Range(0, 8).Select(readerIdx => Task.Run(() =>
        {
            _ = readerIdx;
            for (int i = 0; i < 100; i++)
            {
                _ = scheduler.IsRunning;
                var jobs = scheduler.GetJobs();
                jobs.Count.Should().BeLessThanOrEqualTo(5);
                _ = scheduler.GetJob("J1");
                _ = scheduler.GetJob<ControlledAsyncJob<Tag4>>();
                _ = scheduler.GetAllJobsInfo();
            }
        }));

        var lifecycles = Task.Run(() =>
        {
            for (int i = 0; i < 20; i++)
            {
                scheduler.Stop();
                scheduler.Start();
            }
        });

        var act = () => Task.WhenAll(mutators.Concat(readers).Append(lifecycles)).WaitAsync(AssertTimeout);
        await act.Should().NotThrowAsync();
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 2. 多个并发异步任务同时运行，JobExecutionContext 零串扰
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task ConcurrentJobExecutions_IsolateExecutionContextAcrossAllJobs()
    {
        var time = SchedulerTestHelper.CreateFakeTime();
        var mismatches = new ConcurrentBag<string>();

        var c1 = CreateContextVerifyingController<Tag1>("Alpha", mismatches);
        var c2 = CreateContextVerifyingController<Tag2>("Beta", mismatches);
        var c3 = CreateContextVerifyingController<Tag3>("Gamma", mismatches);
        var c4 = CreateContextVerifyingController<Tag4>("Delta", mismatches);
        var c5 = CreateContextVerifyingController<Tag5>("Epsilon", mismatches);
        var c6 = CreateContextVerifyingController<Tag6>("Zeta", mismatches);

        await using var provider = new ServiceCollection()
            .AddSingleton(c1).AddTransient<ControlledAsyncJob<Tag1>>()
            .AddSingleton(c2).AddTransient<ControlledAsyncJob<Tag2>>()
            .AddSingleton(c3).AddTransient<ControlledAsyncJob<Tag3>>()
            .AddSingleton(c4).AddTransient<ControlledAsyncJob<Tag4>>()
            .AddSingleton(c5).AddTransient<ControlledAsyncJob<Tag5>>()
            .AddSingleton(c6).AddTransient<ControlledAsyncJob<Tag6>>()
            .BuildServiceProvider();

        await using var scheduler = new LunariumScheduler(provider, null, time);
        scheduler.ScheduleAsync<ControlledAsyncJob<Tag1>>("* * * * *", name: "Alpha");
        scheduler.ScheduleAsync<ControlledAsyncJob<Tag2>>("* * * * *", name: "Beta");
        scheduler.ScheduleAsync<ControlledAsyncJob<Tag3>>("* * * * *", name: "Gamma");
        scheduler.ScheduleAsync<ControlledAsyncJob<Tag4>>("* * * * *", name: "Delta");
        scheduler.ScheduleAsync<ControlledAsyncJob<Tag5>>("* * * * *", name: "Epsilon");
        scheduler.ScheduleAsync<ControlledAsyncJob<Tag6>>("* * * * *", name: "Zeta");

        scheduler.Start();

        for (int tick = 1; tick <= 5; tick++)
        {
            await time.WaitForTimersAsync(tick * 6);
            time.Advance(TimeSpan.FromMinutes(1));
            await Task.WhenAll(
                c1.WaitForExecutionAsync(tick),
                c2.WaitForExecutionAsync(tick),
                c3.WaitForExecutionAsync(tick),
                c4.WaitForExecutionAsync(tick),
                c5.WaitForExecutionAsync(tick),
                c6.WaitForExecutionAsync(tick));
            await SchedulerTestHelper.WaitUntilConditionAsync(() => scheduler.GetJobs().All(j => !j.IsExecuting));
        }

        mismatches.Should().BeEmpty("each concurrent job must observe only its own JobExecutionContext");
    }

    private static JobController<TTag> CreateContextVerifyingController<TTag>(
        string expectedName,
        ConcurrentBag<string> mismatches)
    {
        var ctrl = new JobController<TTag>();
        ctrl.OnExecuteAsync = async () =>
        {
            if (JobExecutionContext.Current?.Name != expectedName)
            {
                mismatches.Add($"before-await expected={expectedName} actual={JobExecutionContext.Current?.Name}");
            }

            await Task.Delay(Random.Shared.Next(1, 8));

            if (JobExecutionContext.Current?.Name != expectedName)
            {
                mismatches.Add($"after-await expected={expectedName} actual={JobExecutionContext.Current?.Name}");
            }
        };
        return ctrl;
    }

    private static void ToggleJob<TJob>(LunariumScheduler scheduler, string name, bool isAsync)
    {
        for (int i = 0; i < 40; i++)
        {
            try
            {
                if (isAsync)
                {
                    typeof(LunariumScheduler)
                        .GetMethod(nameof(LunariumScheduler.ScheduleAsync), [typeof(string), typeof(string), typeof(TimeZoneInfo)])!
                        .MakeGenericMethod(typeof(TJob))
                        .Invoke(scheduler, ["* * * * *", name, null]);
                }
                else
                {
                    typeof(LunariumScheduler)
                        .GetMethod(nameof(LunariumScheduler.Schedule), [typeof(string), typeof(string), typeof(TimeZoneInfo)])!
                        .MakeGenericMethod(typeof(TJob))
                        .Invoke(scheduler, ["* * * * *", name, null]);
                }
            }
            catch (System.Reflection.TargetInvocationException ex) when (ex.InnerException is ArgumentException)
            {
                // 并发重复注册被正确拒绝
            }

            scheduler.Remove(name);
        }
    }
}
