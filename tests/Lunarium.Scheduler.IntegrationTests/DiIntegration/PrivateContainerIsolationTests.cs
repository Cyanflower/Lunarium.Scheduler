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

namespace Lunarium.Scheduler.IntegrationTests.DiIntegration;

/// <summary>
/// 私有嵌套 DI 容器多模块隔离集成测试（验证 Lunarium.Scheduler 的核心架构场景）：
/// 多个独立模块各自持有私有 ServiceProvider 与 LunariumScheduler，依赖、互斥组与生命周期完全隔离
/// </summary>
[Trait("Category", "Integration")]
public class PrivateContainerIsolationTests
{
    private sealed class ModuleContainer : IAsyncDisposable
    {
        public ServiceProvider PrivateProvider { get; }
        public IModuleDataService DataService { get; }
        public LunariumScheduler Scheduler { get; }

        public ModuleContainer(string moduleName, TimeProvider timeProvider, ILoggerFactory loggerFactory)
        {
            PrivateProvider = new ServiceCollection()
                .AddSingleton<IModuleDataService>(new ModuleDataService(moduleName))
                .AddScoped<ModuleSyncJob>()
                .AddScoped<ModuleAsyncJob>()
                .AddSingleton(sp => new LunariumScheduler(
                    sp,
                    loggerFactory.CreateLogger($"Module.{moduleName}"),
                    timeProvider))
                .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });

            DataService = PrivateProvider.GetRequiredService<IModuleDataService>();
            Scheduler = PrivateProvider.GetRequiredService<LunariumScheduler>();
        }

        public async ValueTask DisposeAsync()
        {
            await Scheduler.DisposeAsync();
            await PrivateProvider.DisposeAsync();
        }
    }

    private sealed record BlockingJobSignals(TaskCompletionSource Started, TaskCompletionSource Release);

    private sealed class BlockingGroupJob(BlockingJobSignals signals) : IAsyncJob
    {
        public async Task ExecuteAsync()
        {
            signals.Started.TrySetResult();
            await signals.Release.Task;
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 1. 双私有容器服务解析与执行完全隔离
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task TwoPrivateContainers_ExecuteSameJobTypesAgainstIsolatedPrivateDependencies()
    {
        var timeA = new IntegrationFakeTimeProvider();
        var timeB = new IntegrationFakeTimeProvider();
        using var loggerFactory = LoggerFactory.Create(b => b.AddProvider(new InMemoryLoggerProvider()));

        await using var moduleA = new ModuleContainer("OrderModule", timeA, loggerFactory);
        await using var moduleB = new ModuleContainer("BillingModule", timeB, loggerFactory);

        moduleA.Scheduler.Schedule<ModuleSyncJob>("* * * * *", name: "Sync");
        moduleA.Scheduler.ScheduleAsync<ModuleAsyncJob>("* * * * *", name: "Async");

        moduleB.Scheduler.Schedule<ModuleSyncJob>("* * * * *", name: "Sync");
        moduleB.Scheduler.ScheduleAsync<ModuleAsyncJob>("* * * * *", name: "Async");

        moduleA.Scheduler.Start();
        moduleB.Scheduler.Start();
        await Task.WhenAll(timeA.WaitForTimersAsync(2), timeB.WaitForTimersAsync(2));

        // 仅推进 Module A，Module B 应完全不受影响
        timeA.Advance(TimeSpan.FromMinutes(1));
        await IntegrationWaitHelper.WaitUntilAsync(() => moduleA.DataService.Calls.Count == 2);

        moduleA.DataService.Calls.Should().BeEquivalentTo(["OrderModule:Sync", "OrderModule:Async"]);
        moduleB.DataService.Calls.Should().BeEmpty();

        // 停止并释放 Module A，Module B 仍可独立正常调度执行
        await moduleA.DisposeAsync();

        timeB.Advance(TimeSpan.FromMinutes(1));
        await IntegrationWaitHelper.WaitUntilAsync(() => moduleB.DataService.Calls.Count == 2);
        moduleB.DataService.Calls.Should().BeEquivalentTo(["BillingModule:Sync", "BillingModule:Async"]);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 2. 不同私有容器内同名互斥组互不阻塞
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task TwoSchedulers_WithIdenticalMutexGroupName_DoNotBlockEachOther()
    {
        var timeA = new IntegrationFakeTimeProvider();
        var timeB = new IntegrationFakeTimeProvider();
        var startedA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var signalsA = new BlockingJobSignals(startedA, releaseA);
        await using var providerA = new ServiceCollection()
            .AddSingleton(signalsA)
            .AddTransient<BlockingGroupJob>()
            .BuildServiceProvider();

        var dataB = new ModuleDataService("IndependentB");
        await using var providerB = new ServiceCollection()
            .AddSingleton<IModuleDataService>(dataB)
            .AddTransient<ModuleAsyncJob>()
            .BuildServiceProvider();

        await using var schedulerA = new LunariumScheduler(providerA, null, timeA);
        await using var schedulerB = new LunariumScheduler(providerB, null, timeB);

        // 两个调度器都使用名为 "shared-sync" 的互斥组
        schedulerA.ScheduleAsync<BlockingGroupJob>("* * * * *", new JobOptions
        {
            Name = "BlockerA",
            Group = "shared-sync",
            Priority = 100,
            BusyPolicy = JobBusyPolicy.Skip
        });
        schedulerB.ScheduleAsync<ModuleAsyncJob>("* * * * *", new JobOptions
        {
            Name = "RunnerB",
            Group = "shared-sync",
            Priority = 0,
            BusyPolicy = JobBusyPolicy.Skip
        });

        schedulerA.Start();
        schedulerB.Start();
        await Task.WhenAll(timeA.WaitForTimersAsync(1), timeB.WaitForTimersAsync(1));

        // A 占住自己的 "shared-sync" 门并阻塞
        timeA.Advance(TimeSpan.FromMinutes(1));
        await startedA.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // B 的同名组 "shared-sync" 必须独立空闲、立刻成功执行
        timeB.Advance(TimeSpan.FromMinutes(1));
        await IntegrationWaitHelper.WaitUntilAsync(() => dataB.Calls.Count == 1);

        schedulerB.GetJob("RunnerB")!.SkippedCount.Should().Be(0);
        schedulerB.GetJob("RunnerB")!.SuccessCount.Should().Be(1);

        releaseA.SetResult();
    }
}
