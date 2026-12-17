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

namespace Lunarium.Scheduler.Tests.Internal;

/// <summary>
/// 高负载并发压测集合（串行运行，避免不同压测争抢线程池导致假阳性超时）
/// </summary>
[CollectionDefinition("Stress")]
public class StressCollection { }

/// <summary>
/// JobGroupGate 多线程互斥不变量、混合策略混沌压测、租约并发释放与放行-取消竞态测试
/// </summary>
[Collection("Stress")]
[Trait("Category", "Concurrency")]
public class JobGroupGateConcurrencyTests
{
    private static readonly TimeSpan AssertTimeout = TimeSpan.FromSeconds(10);

    // ─────────────────────────────────────────────────────────────────────────
    // 1. 同优先级严格互斥不变量压测（临界区并发数峰值恒等于 1）
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task SamePriorityWaiters_HighConcurrency_NeverOverlapInCriticalSection()
    {
        var gate = new JobGroupGate();
        int activeInCriticalSection = 0;
        int maxObservedConcurrency = 0;
        int totalExecutions = 0;

        const int workers = 40;
        const int roundsPerWorker = 10;

        var tasks = Enumerable.Range(0, workers).Select(_ => Task.Run(async () =>
        {
            for (int r = 0; r < roundsPerWorker; r++)
            {
                var result = await gate.EnterAsync(0, JobBusyPolicy.Wait, null, CancellationToken.None);
                result.Outcome.Should().Be(JobGateOutcome.Acquired);

                using (result.Lease!)
                {
                    int current = Interlocked.Increment(ref activeInCriticalSection);
                    UpdateMax(ref maxObservedConcurrency, current);

                    // 故意让出调度片，放大任何并发互斥缺陷
                    await Task.Yield();
                    Interlocked.Increment(ref totalExecutions);

                    Interlocked.Decrement(ref activeInCriticalSection);
                }
            }
        }));

        await Task.WhenAll(tasks).WaitAsync(AssertTimeout);

        maxObservedConcurrency.Should().Be(1, "same-priority tasks in a mutex group must never run concurrently");
        totalExecutions.Should().Be(workers * roundsPerWorker);

        // 确认门完全干净无泄漏
        var finalCheck = await gate.EnterAsync(int.MinValue, JobBusyPolicy.Skip, null, CancellationToken.None);
        finalCheck.Outcome.Should().Be(JobGateOutcome.Acquired);
        finalCheck.Lease!.Dispose();
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 2. 混合优先级 + 全策略 + 随机取消混沌压测（验证零异常、零死锁、零计数泄漏）
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task MixedPrioritiesAndPolicies_ChaosStress_NoDeadlockOrLeaseLeak()
    {
        var gate = new JobGroupGate();
        int[] priorities = [-10, 0, 10, 20];
        JobBusyPolicy[] policies = [JobBusyPolicy.Wait, JobBusyPolicy.Skip, JobBusyPolicy.Ignore];

        var tasks = Enumerable.Range(0, 48).Select(workerId => Task.Run(async () =>
        {
            var rng = new Random(workerId * 997 + 13);

            for (int i = 0; i < 15; i++)
            {
                var priority = priorities[rng.Next(priorities.Length)];
                var policy = policies[rng.Next(policies.Length)];
                TimeSpan? timeout = policy == JobBusyPolicy.Wait && rng.Next(2) == 0
                    ? TimeSpan.FromMilliseconds(rng.Next(1, 8))
                    : null;

                using var cts = new CancellationTokenSource();
                if (policy == JobBusyPolicy.Wait && rng.Next(4) == 0)
                {
                    cts.CancelAfter(rng.Next(1, 6));
                }

                var res = await gate.EnterAsync(priority, policy, timeout, cts.Token);
                if (res.Outcome == JobGateOutcome.Acquired)
                {
                    res.Lease.Should().NotBeNull();
                    using (res.Lease!)
                    {
                        await Task.Yield();
                    }
                }
                else
                {
                    res.Lease.Should().BeNull();
                }
            }
        }));

        await Task.WhenAll(tasks).WaitAsync(AssertTimeout);

        // 压测结束后门必须彻底空闲：最低优先级 int.MinValue 也能立即获得租约
        var check = await gate.EnterAsync(int.MinValue, JobBusyPolicy.Skip, null, CancellationToken.None);
        check.Outcome.Should().Be(JobGateOutcome.Acquired);
        check.Lease!.Dispose();
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 3. 放行与取消/超时竞态（覆盖 ResolveWaiter 的 waiter.Lease != null 分支防泄漏）
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task ReleaseRacingWithCancellation_NeverLeaksGateCount()
    {
        var gate = new JobGroupGate();

        for (int i = 0; i < 150; i++)
        {
            var holder = await gate.EnterAsync(10, JobBusyPolicy.Skip, null, CancellationToken.None);
            using var cts = new CancellationTokenSource();

            var waiterTask = gate.EnterAsync(5, JobBusyPolicy.Wait, null, cts.Token);

            // 在不同线程上紧邻同时触发 Release 与 Cancel，刻意制造 ResolveWaiter 竞态
            var releaseTask = Task.Run(() => holder.Lease!.Dispose());
            var cancelTask = Task.Run(() => cts.Cancel());

            await Task.WhenAll(releaseTask, cancelTask);
            var waiterResult = await waiterTask.WaitAsync(AssertTimeout);

            if (waiterResult.Outcome == JobGateOutcome.Acquired)
            {
                waiterResult.Lease.Should().NotBeNull();
                waiterResult.Lease!.Dispose();
            }
            else
            {
                waiterResult.Outcome.Should().Be(JobGateOutcome.Canceled);
                waiterResult.Lease.Should().BeNull();
            }

            // 每一轮结束后门都必须立即可用，绝不能因竞态泄漏任何活跃计数
            var probe = await gate.EnterAsync(int.MinValue, JobBusyPolicy.Skip, null, CancellationToken.None);
            probe.Outcome.Should().Be(JobGateOutcome.Acquired, $"iteration {i} must not leak gate count");
            probe.Lease!.Dispose();
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 4. 同一租约多线程并发 Dispose 幂等性
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task GateLease_ConcurrentDoubleDispose_ReleasesExactlyOnce()
    {
        var gate = new JobGroupGate();

        for (int round = 0; round < 30; round++)
        {
            var holder = await gate.EnterAsync(10, JobBusyPolicy.Skip, null, CancellationToken.None);
            var w1 = gate.EnterAsync(10, JobBusyPolicy.Wait, null, CancellationToken.None);
            var w2 = gate.EnterAsync(10, JobBusyPolicy.Wait, null, CancellationToken.None);

            // 8 个线程同时 Dispose 同一个租约
            using var go = new ManualResetEventSlim(false);
            var disposers = Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
            {
                go.Wait();
                holder.Lease!.Dispose();
            })).ToArray();

            go.Set();
            await Task.WhenAll(disposers);

            var r1 = await w1.WaitAsync(AssertTimeout);
            r1.Outcome.Should().Be(JobGateOutcome.Acquired);
            w2.IsCompleted.Should().BeFalse("concurrent double-dispose must not admit second waiter");

            r1.Lease!.Dispose();
            var r2 = await w2.WaitAsync(AssertTimeout);
            r2.Outcome.Should().Be(JobGateOutcome.Acquired);
            r2.Lease!.Dispose();
        }
    }

    private static void UpdateMax(ref int target, int value)
    {
        int current;
        while ((current = Volatile.Read(ref target)) < value)
        {
            if (Interlocked.CompareExchange(ref target, value, current) == current)
            {
                return;
            }
        }
    }
}
