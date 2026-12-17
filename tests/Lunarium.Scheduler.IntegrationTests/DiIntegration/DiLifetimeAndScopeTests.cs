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
using Lunarium.Scheduler.IntegrationTests.Helpers;

namespace Lunarium.Scheduler.IntegrationTests.DiIntegration;

/// <summary>
/// 真实 Microsoft.Extensions.DependencyInjection 容器集成测试（启用 ValidateScopes）：
/// 验证 Scoped / Transient / Singleton 生命周期、多层依赖图、异步作用域释放与缺依赖隔离
/// </summary>
[Trait("Category", "Integration")]
public class DiLifetimeAndScopeTests
{
    // ─────────────────────────────────────────────────────────────────────────
    // 1. 多层 Scoped 依赖图 + 同步/异步资源作用域释放
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task ScopedMultiLayerGraph_WithValidateScopes_CreatesAndDisposesFreshScopeEachRun()
    {
        var time = new IntegrationFakeTimeProvider();
        var audit = new LifetimeAuditLog();
        var logProvider = new InMemoryLoggerProvider();

        await using var provider = new ServiceCollection()
            .AddLogging(b => b.AddProvider(logProvider))
            .AddSingleton(audit)
            .AddScoped<AuditedScopedRepository>()
            .AddScoped<AuditedAsyncScopedResource>()
            .AddScoped<AuditedScopedService>()
            .AddScoped<ComplexScopedAsyncJob>()
            .BuildServiceProvider(new ServiceProviderOptions
            {
                ValidateScopes = true,
                ValidateOnBuild = true
            });

        var logger = provider.GetRequiredService<ILogger<LunariumScheduler>>();
        await using var scheduler = new LunariumScheduler(provider, logger, time);

        scheduler.ScheduleAsync<ComplexScopedAsyncJob>("* * * * *", name: "ScopedPipeline");
        scheduler.Start();

        for (int run = 1; run <= 3; run++)
        {
            await time.WaitForTimersAsync(run);
            time.Advance(TimeSpan.FromMinutes(1));
            int expected = run;
            await IntegrationWaitHelper.WaitUntilAsync(() =>
                audit.Events.Count(e => e.StartsWith("dispose-async:", StringComparison.Ordinal)) == expected
                && audit.Events.Count(e => e.StartsWith("dispose-sync:", StringComparison.Ordinal)) == expected
                && !scheduler.GetJob("ScopedPipeline")!.IsExecuting);
        }

        var syncDisposes = audit.Events.Where(e => e.StartsWith("dispose-sync:", StringComparison.Ordinal)).ToList();
        var asyncDisposes = audit.Events.Where(e => e.StartsWith("dispose-async:", StringComparison.Ordinal)).ToList();

        syncDisposes.Should().HaveCount(3);
        syncDisposes.Distinct().Should().HaveCount(3, "each execution must resolve a distinct scoped repository");
        asyncDisposes.Should().HaveCount(3);
        asyncDisposes.Distinct().Should().HaveCount(3, "each execution must resolve and DisposeAsync a distinct async resource");

        scheduler.GetJob("ScopedPipeline")!.SuccessCount.Should().Be(3);
        logProvider.Records.Should().Contain(r => r.Message.Contains("ScopedService executing for ScopedPipeline"));
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 2. Singleton vs Transient 任务实例生命周期语义
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task SingletonAndTransientJobs_PreserveRespectiveDiLifetimes()
    {
        var time = new IntegrationFakeTimeProvider();
        var transientInstances = new ConcurrentBag<Guid>();

        await using var provider = new ServiceCollection()
            .AddSingleton(transientInstances)
            .AddSingleton<SingletonCounterJob>()
            .AddTransient<TransientInstanceJob>()
            .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });

        await using var scheduler = new LunariumScheduler(provider, null, time);
        scheduler.Schedule<SingletonCounterJob>("* * * * *", name: "SingletonJob");
        scheduler.Schedule<TransientInstanceJob>("* * * * *", name: "TransientJob");

        scheduler.Start();

        for (int run = 1; run <= 3; run++)
        {
            await time.WaitForTimersAsync(run * 2);
            time.Advance(TimeSpan.FromMinutes(1));
            int expected = run;
            await IntegrationWaitHelper.WaitUntilAsync(() =>
                provider.GetRequiredService<SingletonCounterJob>().Runs == expected
                && transientInstances.Count == expected
                && scheduler.GetJobs().All(j => !j.IsExecuting));
        }

        provider.GetRequiredService<SingletonCounterJob>().Runs.Should().Be(3);
        transientInstances.Should().HaveCount(3);
        transientInstances.Distinct().Should().HaveCount(3, "transient job must be instantiated fresh each execution");
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 3. 缺依赖失败隔离：不破坏同容器内健康任务
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task MissingDependency_FailsOnlyBrokenJobWhileHealthyJobContinues()
    {
        var time = new IntegrationFakeTimeProvider();
        await using var provider = new ServiceCollection()
            .AddSingleton<SingletonCounterJob>()
            .AddTransient<BrokenDependencyJob>() // 故意未注册 IDisposable 依赖
            .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        await using var scheduler = new LunariumScheduler(provider, null, time);
        scheduler.Schedule<BrokenDependencyJob>("* * * * *", name: "Broken");
        scheduler.Schedule<SingletonCounterJob>("* * * * *", name: "Healthy");

        scheduler.Start();
        await time.WaitForTimersAsync(2);

        time.Advance(TimeSpan.FromMinutes(1));
        await IntegrationWaitHelper.WaitUntilAsync(() =>
            scheduler.GetJob("Broken")!.FailureCount == 1
            && scheduler.GetJob("Healthy")!.SuccessCount == 1);

        scheduler.GetJob("Broken")!.LastExecution!.ErrorMessage.Should().Contain(nameof(IDisposable));
        provider.GetRequiredService<SingletonCounterJob>().Runs.Should().Be(1);
    }
}
