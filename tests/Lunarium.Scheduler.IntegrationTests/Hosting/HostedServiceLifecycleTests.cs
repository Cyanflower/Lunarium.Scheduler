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

namespace Lunarium.Scheduler.IntegrationTests.Hosting;

/// <summary>
/// Microsoft.Extensions.Hosting Generic Host + IHostedService 端到端集成测试：
/// 验证私有容器模块在真实 Host 启动、运行、日志输出与优雅停机等待在途任务全流程
/// </summary>
[Trait("Category", "Integration")]
public class HostedServiceLifecycleTests
{
    private sealed record GracefulJobSignals(
        TaskCompletionSource Started,
        TaskCompletionSource AllowFinish,
        TaskCompletionSource Finished);

    private sealed class GracefulJob(GracefulJobSignals signals) : IAsyncJob
    {
        public async Task ExecuteAsync()
        {
            signals.Started.TrySetResult();
            await signals.AllowFinish.Task;
            signals.Finished.TrySetResult();
        }
    }

    private sealed class SchedulerModuleHostedService : IHostedService
    {
        private readonly ServiceProvider _privateServices;
        public LunariumScheduler Scheduler { get; }

        public SchedulerModuleHostedService(
            ILoggerFactory loggerFactory,
            TimeProvider timeProvider,
            GracefulJobSignals signals)
        {
            _privateServices = new ServiceCollection()
                .AddSingleton(signals)
                .AddScoped<GracefulJob>()
                .AddSingleton(sp => new LunariumScheduler(
                    sp,
                    loggerFactory.CreateLogger<LunariumScheduler>(),
                    timeProvider))
                .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });

            Scheduler = _privateServices.GetRequiredService<LunariumScheduler>();
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            Scheduler.ScheduleAsync<GracefulJob>("* * * * *", name: "GracefulModuleJob");
            Scheduler.Start();
            return Task.CompletedTask;
        }

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            Scheduler.Stop();
            await Scheduler.DisposeAsync();
            await _privateServices.DisposeAsync();
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 1. Generic Host 启动、执行、结构化日志与优雅停机等待在途任务
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task GenericHost_WithPrivateContainerHostedService_WaitsForInFlightJobOnStopAsync()
    {
        var time = new IntegrationFakeTimeProvider();
        var logProvider = new InMemoryLoggerProvider();
        var signals = new GracefulJobSignals(
            Started: new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            AllowFinish: new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            Finished: new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

        using var host = Host.CreateDefaultBuilder()
            .ConfigureLogging(logging =>
            {
                logging.ClearProviders();
                logging.SetMinimumLevel(LogLevel.Debug);
                logging.AddProvider(logProvider);
            })
            .ConfigureServices(services =>
            {
                services.AddSingleton<TimeProvider>(time);
                services.AddSingleton(signals);
                services.AddSingleton<SchedulerModuleHostedService>();
                services.AddHostedService(sp => sp.GetRequiredService<SchedulerModuleHostedService>());
            })
            .Build();

        var hostedModule = host.Services.GetRequiredService<SchedulerModuleHostedService>();

        await host.StartAsync();
        hostedModule.Scheduler.IsRunning.Should().BeTrue();
        await time.WaitForTimersAsync(1);

        // 触发任务进入运行状态
        time.Advance(TimeSpan.FromMinutes(1));
        await signals.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // 发起 Host 优雅停机：在途任务未结束前 StopAsync 不得提前返回
        var stopTask = host.StopAsync();
        await Task.Delay(50);
        stopTask.IsCompleted.Should().BeFalse("Host StopAsync must await Scheduler.DisposeAsync finishing in-flight jobs");

        // 放行在途任务 → 任务完整结束且 Host 优雅退出
        signals.AllowFinish.SetResult();
        await signals.Finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await stopTask.WaitAsync(TimeSpan.FromSeconds(5));

        hostedModule.Scheduler.IsRunning.Should().BeFalse();
        hostedModule.Scheduler.GetJobs().Should().BeEmpty();

        // 验证真实 ILoggerFactory 管道采集到了完整生命周期日志
        logProvider.Records.Should().Contain(r => r.Category.Contains(nameof(LunariumScheduler)) && r.Message.Contains("调度器启动完成"));
        logProvider.Records.Should().Contain(r => r.Message.Contains("异步任务执行成功: GracefulModuleJob"));
        logProvider.Records.Should().Contain(r => r.Message.Contains("调度器资源已释放"));
    }
}
