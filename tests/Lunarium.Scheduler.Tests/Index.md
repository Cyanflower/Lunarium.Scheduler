# Lunarium.Scheduler.Tests 代码索引

此索引专为 AI 和开发者提供，记录了各个测试文件所覆盖的 **目标类 (Target Class)** 和详细的 **测试场景 (Test Cases)**。
在修改主库代码时，可通过搜索此文档快速定位受影响的测试类和方法，避免全局扫描。

---

## Helpers/（公共测试基础设施）

- `RecordingLogger.cs`：线程安全内存日志收集器，支持 `WaitForLogAsync` 异步等待日志到达。
- `TimeZoneTestHelper.cs`：跨 Linux / macOS / Windows 平台安全解析测试时区（`Asia/Tokyo`、`America/New_York`、`Asia/Shanghai`）。
- `TestJobs.cs`：泛型标记受控任务 `ControlledSyncJob<TTag>` / `ControlledAsyncJob<TTag>`、`JobController<TTag>`、双接口类 `DualInterfaceJob`、非任务类 `NotAJob` 及同步/异步 Scoped 依赖追踪类。
- `SchedulerTestHelper.cs`：`TrackingFakeTimeProvider`（追踪 `CreateTimer` 注册次数与 `dueTime`，实现 0 睡眠确定性推进）及公共测试工厂。

---

## Models/（配置与数据模型）

### JobOptionsTests.cs
- **目标类**: `JobOptions`、`JobExecutionHistory`
- **主要测试场景**:
  - `JobOptions_DefaultValues_AreExpected`：验证默认 `Name`/`TimeZone`/`Group`/`WaitTimeout` 为 `null`、`Priority == 0`、`BusyPolicy == Ignore`。
  - `JobOptions_SetAllProperties_RetainsValues`：完整属性赋值往返验证。
  - `JobExecutionHistory_Properties_RoundTripCorrectly`：验证执行时间、耗时、成功标记、错误信息与堆栈字段。

### ScheduledJobTests.cs
- **目标类**: `ScheduledJob`
- **主要测试场景**:
  - **构造参数防御（第 1 节）**：`jobType == null` 抛 `ArgumentNullException`；未实现接口类型抛 `ArgumentException`；同时实现 `IJob` 与 `IAsyncJob` 抛运行时互斥 `ArgumentException`；空/空白 Cron 与非法格式（含 6 位秒级 Cron）抛 `ArgumentException`（内含 `CronFormatException`）；`WaitTimeout <= 0` 抛 `ArgumentOutOfRangeException`。
  - **属性解析（第 2 节）**：同步/异步识别；保留原始未规范化 Cron；`Name` 优先级（`options.Name > name > jobType.Name`，空白自动回退）；`TimeZone` 优先级；空白 `Group` 归一化为 `null`；有效互斥组配置保留。
  - **执行状态守卫与等待（第 3 节）**：`TryBeginExecution` / `EndExecution` 防重入；`SetRunningTask(executionId, task)` 忽略过期代际任务；`WaitForCompletionAsync` 空任务立即返回、运行中等待完成、异常任务不向外传播。
  - **历史滑动窗口与跳过统计（第 4 节）**：空历史默认值；超过 10 条时严格 FIFO 淘汰最旧记录并保持窗口内成败统计精确；`RecordSkip` 使用 `TimeProvider` 记录时间、递增计数且不污染执行历史。
  - **并发安全（第 5 节）**：64 线程竞态 `TryBeginExecution` 恰好 1 个成功；多线程并发写历史/跳过与并发读取零异常且容量永不超过 10。

### JobInfoTests.cs
- **目标类**: `JobInfo`、`JobGroupInfo`、`JobExecutionMode`
- **主要测试场景**:
  - **属性映射与深拷贝隔离（第 1 节）**：完整映射同步/异步模式、时区、`NextRun`/`LastRun`、`IsScheduled`/`IsExecuting`、`Group`、跳过统计与历史；修改快照内的 `JobExecutionHistory` 或后续推进 `ScheduledJob` 均互不影响；`LoopTask` 为空或已完成时 `IsScheduled == false`；`Name == null` 回退空字符串。
  - **`ToString()` 全分支（第 2 节）**：未调度/无历史/无互斥组回退文案；三种 `BusyPolicy`（`Ignore`/`Skip`/`Wait`）中文描述；非 UTC 时区（东京 `+09:00`）UTC+本地双行时间、等待超时秒数、跳过统计、成功历史（不含错误行）、失败历史（有/无 `ErrorMessage` 两分支）。

### JobExecutionContextTests.cs
- **目标类**: `JobExecutionContext`
- **主要测试场景**:
  - **基础作用域（第 1 节）**：执行外 `Current == null`；`Enter` 绑定 `Name`/`Job`/`ScheduledFor`，`Dispose` 恢复 `null`。
  - **嵌套与幂等释放（第 2 节）**：LIFO 嵌套恢复；旧 `Scope` 重复 `Dispose()` 幂等且不破坏后进入的上下文；块内抛异常仍安全恢复。
  - **AsyncLocal 传播与并发隔离（第 3 节）**：跨 `await` 与 `Task.Run` 正确流向子任务；24 个兄弟并发任务完全隔离零串扰。

---

## Internal/（底层优先级互斥门）

### JobGroupGateTests.cs
- **目标类**: `JobGroupGate`、`JobGateResult`、`JobGateOutcome`
- **主要测试场景**:
  - **空闲获门（第 1 节）**：`int.MinValue` 到 `int.MaxValue` 与任意策略在空闲时均直接 `Acquired`。
  - **高优先级直通（第 2 节）**：严格更高优先级不抢占直接并行持门；中间优先级与同优先级（含 `int.MaxValue`）受阻；高优先级释放后中间优先级恢复直通。
  - **冲突策略（第 3 节）**：`Skip` 返回 `Skipped`；未知枚举值回退 `Skipped`；`Ignore` 返回 `NotHeld` 且不占用名额。
  - **Wait 排队与级联放行（第 4 节）**：按优先级降序、同优先级 FIFO 放行；多级并行持有者中最高级释放时放行高于剩余最高级的等待者，同时阻止同级重复放行。
  - **超时与取消（第 5 节）**：`FakeTimeProvider` 精确验证 `WaitTimeout` 超时并清理队列；`WaitTimeout == null` 无限等待直至释放；有无超时两分支下 `CancellationToken` 取消与预取消令牌处理。
  - **Lease 幂等释放（第 6 节）**：同一租约多次 `Dispose()` 不重复归还或误放行后续等待者。

### JobGroupGateConcurrencyTests.cs
- **目标类**: `JobGroupGate`（`[Collection("Stress")]`）
- **主要测试场景**:
  - `SamePriorityWaiters_HighConcurrency_NeverOverlapInCriticalSection`：40 并发工作线程 × 10 轮同优先级 `Wait`，验证临界区最大并发数恒等于 1 且总计 400 次全部完成。
  - `MixedPrioritiesAndPolicies_ChaosStress_NoDeadlockOrLeaseLeak`：48 线程混合优先级、全策略、随机短超时与随机取消混沌压测，结束后 `int.MinValue` 立即获门验证零计数泄漏。
  - `ReleaseRacingWithCancellation_NeverLeaksGateCount`：150 轮并发竞争 `Release` 与 `Cancel`，覆盖 `ResolveWaiter` 竞态防泄漏路径。
  - `GateLease_ConcurrentDoubleDispose_ReleasesExactlyOnce`：30 轮 × 8 线程并发释放同一租约，验证 `Interlocked.Exchange` 仅释放一次。

---

## Extensions/（便捷调度扩展方法）

### SchedulerExtensionsTests.cs
- **目标类**: `SchedulerExtensions`
- **主要测试场景**:
  - 全部 10 个同步/异步方法对 `null` 调度器抛 `ArgumentNullException("scheduler")`。
  - `ScheduleDaily`/`Async`、`ScheduleWeekly`/`Async`（遍历 `Sunday(0)`–`Saturday(6)`）、`ScheduleMonthly`/`Async`、`ScheduleInterval`/`Async`、`ScheduleHourly`/`Async` 的 Cron 生成、越界参数 `ArgumentOutOfRangeException` 防御与 Fluent 链式调用顺序验证。

---

## Core/（调度器核心逻辑）

### SchedulerRegistrationTests.cs
- **目标类**: `LunariumScheduler`（构造、注册、移除）
- **主要测试场景**:
  - `null` `IServiceProvider` 抛 `ArgumentNullException`；`null` `ILogger` 正常使用 `NullLogger.Instance`。
  - `options == null` 抛 `ArgumentNullException`；双接口任务抛 `ArgumentException`；选项配置与同步/异步注册日志验证。
  - 重复类型抛 `ArgumentException`；不同类型同名记录 Warning 并忽略；空白名称回退类型名可正常查询/移除；无组非 `Ignore` 策略记 Warning。
  - 运行中动态注册立即启动调度循环并执行。
  - `Remove<TJob>()` 与 `Remove(string)` 移除同步/异步任务、停止后续调度、允许重注册、空/空白/不存在名称处理。

### SchedulerLifecycleTests.cs
- **目标类**: `LunariumScheduler`（生命周期与异步释放）
- **主要测试场景**:
  - `Start()` / `Stop()` 幂等性与警告日志；`Stop()` → `Start()` 重启不产生双循环。
  - `Stop()` 不抢占正在执行的任务，任务正常完成并记入历史后循环退出。
  - `DisposeAsync()` 未启动释放、双次幂等释放、挂起等待在途任务完成、在途任务抛异常不外泄、在途任务挂起超过 30 秒记录超时警告并强制继续清理。

### SchedulerExecutionTests.cs
- **目标类**: `LunariumScheduler`（任务执行、DI、上下文、自重叠跳过）
- **主要测试场景**:
  - 同步任务成功更新 `LastRun`/`NextRun`/`History`；异步任务连续 12 次触发保留最近 10 条历史。
  - 每次执行创建并释放全新 `IServiceScope`；异步任务使用 `CreateAsyncScope` 正确释放仅实现 `IAsyncDisposable` 的 Scoped 依赖。
  - 同步异常、异步异常、构造函数异常、DI 未注册任务均异常隔离、记录错误历史并更新 `LastRun`，不影响同调度器其他任务与后续周期。
  - `JobExecutionContext.Current` 在构造函数、执行体、跨 `await` 与派生 `Task.Run` 内一致可读，`NextRun` 提前推进，执行结束后恢复 `null`。
  - 慢任务跨越下一调度周期时非阻塞循环触发 `TryBeginExecution() == false`，准确记录 `SkippedCount` 与 `上一次执行尚未结束`，且不污染 `History`。

### SchedulerMutexTests.cs
- **目标类**: `LunariumScheduler` + `JobGroupGate`
- **主要测试场景**:
  - 同组 `Skip` 跳过并记原因，不同组任务并行不受影响。
  - 同组 `Wait` 排队等待释放后执行，保留原计划 `ScheduledFor`，且跨多周期等待后不回退已推进的 `NextRun`。
  - `WaitTimeout` 超时记录跳过；等待期间 `Remove()` 取消等待记 Debug 且不记跳过/失败。
  - 高优先级任务与 `Ignore` 策略任务在低优先级持门期间并发直通。
  - 持门任务抛异常时 `finally` 必然归还门，后续等待者正常执行无死锁。

### SchedulerTimeZoneAndChunkingTests.cs
- **目标类**: `LunariumScheduler`（时区、DST、分片等待、空命中退出）
- **主要测试场景**:
  - 同一 Cron `"0 9 * * *"` 在 `UTC` / `Asia/Tokyo` / `America/New_York` 计算各自精确 UTC 触发点。
  - 美东春跳（跳过 02:30）与秋拨（歧义 01:30）均不抛异常、不死循环。
  - `WaitUntilAsync` 已过目标立即返回；55 天间隔（超过 49.7 天 `Task.Delay` 上限）按 1 天精确分片；3 天 Cron 分片到达后精准触发；长等待中途 `Stop()` 立即取消。
  - 永无下次命中的 Cron（`"0 0 31 2 *"`）记录警告并优雅退出调度循环。

### SchedulerQueryAndFormattingTests.cs
- **目标类**: `LunariumScheduler`（查询与格式化 API）
- **主要测试场景**:
  - `GetJobs()` 注册顺序快照；`GetJob<TJob>()` 同步/异步均支持；`GetJob(string)` 空/空白/缺失处理；`GetJobInfo` 与 `JobInfo.ToString()` 逐字符一致；`GetAllJobsInfo()` 空态与多任务运行态格式校验。

### SchedulerConcurrencyTests.cs
- **目标类**: `LunariumScheduler`（`[Collection("Stress")]`）
- **主要测试场景**:
  - 多线程并发混合调用 `Schedule`/`ScheduleAsync`/`Remove`/`GetJobs`/`GetJob`/`GetAllJobsInfo`/`Start`/`Stop` 零异常、无撕裂读。
  - 6 个并发异步任务连续多轮同时执行，验证 `JobExecutionContext.Current` 全程零串扰。

### SchedulerCoverageGapTests.cs
- **目标类**: `LunariumScheduler`、`ScheduledJob`
- **主要测试场景**:
  - `StartJobLoopLocked` 预取消令牌早退；`ExecuteJobWithTrackingAsync` 在 `Task.Run` 前被取消仍归还门与复位状态；`DisposeAsync` 循环卡死超 5 秒触发超时警告；无后续命中时 `CreateExecutionContext` 将 `NextRun` 置 `null`；`RunJobLoopAsync` 外层未处理异常防御；`CancelSafely` 处理已释放 CTS；内部构造函数 `timeProvider == null` 回退 `TimeProvider.System`。
