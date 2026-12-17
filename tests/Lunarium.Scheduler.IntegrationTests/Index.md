# Lunarium.Scheduler.IntegrationTests 代码索引

此索引专为 AI 和开发者提供，记录了各个端到端集成测试文件所覆盖的 **目标场景** 与 **测试用例**。
集成测试基于真实的 `Microsoft.Extensions.DependencyInjection`（开启 `ValidateScopes`）、`Microsoft.Extensions.Hosting`（Generic Host）、`ILoggerFactory` 与真实系统时钟验证跨组件协作。

---

## Helpers/（集成测试辅助）

- `IntegrationTestJobs.cs`：内存 `InMemoryLoggerProvider` 及多模块业务服务与任务定义。
- `IntegrationHelpers.cs`：`IntegrationFakeTimeProvider`、`IntegrationWaitHelper`、生命周期审计依赖链（含 `IDisposable` 与仅 `IAsyncDisposable` 的 Scoped 服务）、Singleton/Transient 任务及缺依赖故障任务。

---

## DiIntegration/（真实 DI 容器与私有容器隔离）

### DiLifetimeAndScopeTests.cs
- **目标类**: `LunariumScheduler` + `Microsoft.Extensions.DependencyInjection`
- **主要测试场景**:
  - `ScopedMultiLayerGraph_WithValidateScopes_CreatesAndDisposesFreshScopeEachRun`：在 `ValidateScopes = true` + `ValidateOnBuild = true` 下运行多层 Scoped 依赖图，验证每轮创建独立作用域并在结束时同时释放同步 `IDisposable` 与异步 `IAsyncDisposable` 服务。
  - `SingletonAndTransientJobs_PreserveRespectiveDiLifetimes`：验证 Singleton 任务跨周期复用同一实例，Transient 任务每次执行重新实例化。
  - `MissingDependency_FailsOnlyBrokenJobWhileHealthyJobContinues`：验证缺依赖任务失败被安全隔离，同容器内健康任务不受影响。

### PrivateContainerIsolationTests.cs
- **目标类**: 多实例 `LunariumScheduler` + 嵌套私有 `ServiceProvider`
- **主要测试场景**:
  - `TwoPrivateContainers_ExecuteSameJobTypesAgainstIsolatedPrivateDependencies`：两个模块各自构建私有容器并注册相同任务类型，验证依赖解析完全隔离，且销毁 Module A 不影响 Module B 持续运行。
  - `TwoSchedulers_WithIdenticalMutexGroupName_DoNotBlockEachOther`：验证不同私有容器中的独立调度器使用同名互斥组时彼此完全隔离、互不阻塞。

---

## Hosting/（Generic Host 宿主集成）

### HostedServiceLifecycleTests.cs
- **目标类**: `LunariumScheduler` + `IHost` / `IHostedService` / `ILoggerFactory`
- **主要测试场景**:
  - `GenericHost_WithPrivateContainerHostedService_WaitsForInFlightJobOnStopAsync`：在真实 `Host.CreateDefaultBuilder()` 中托管封装私有容器与 `LunariumScheduler` 的 `IHostedService`，验证 `StartAsync`、运行期 `ILoggerFactory` 结构化日志输出，以及 `StopAsync` 优雅停机挂起等待在途任务完成后再销毁私有容器。

---

## EndToEnd/（真实系统时钟端到端冒烟）

### RealClockSmokeTests.cs
- **目标类**: `LunariumScheduler`（纯公开构造函数 / `TimeProvider.System`）、`JobGroupGate`
- **主要测试场景**:
  - `PublicApi_WithRealSystemClock_SchedulesMultiTimeZoneJobsAndDisposesCleanly`：纯公开 API + 真实系统时钟调度多时区（东京 / 纽约）任务，验证快照、格式化文本、重启与 `DisposeAsync`。
  - `JobGroupGate_WithRealSystemTimer_EnforcesRealWaitTimeout`：验证真实系统计时器驱动 `JobGroupGate` 短超时（80ms）按预期触发。
  - `RealWallClock_EveryMinuteCron_FiresEndToEndWithin65Seconds`（`[Trait("Category", "Slow")]`）：真实墙钟等待跨整分钟触发 `* * * * *` 异步任务，端到端验证真实 Cronos + 真实 `Task.Delay` + `JobExecutionContext.Current`（默认常规 CI 通过 `--filter "Category!=Slow"` 跳过，可按需开启）。
