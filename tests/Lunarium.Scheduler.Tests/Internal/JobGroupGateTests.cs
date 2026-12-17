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

namespace Lunarium.Scheduler.Tests.Internal;

/// <summary>
/// JobGroupGate 优先级互斥门状态机、排队顺序、级联放行、超时与取消测试
/// </summary>
[Trait("Category", "Unit")]
public class JobGroupGateTests
{
    private static readonly TimeSpan AssertTimeout = TimeSpan.FromSeconds(5);

    // ─────────────────────────────────────────────────────────────────────────
    // 1. 门空闲时任意优先级与策略均立即获门
    // ─────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(int.MinValue, JobBusyPolicy.Ignore)]
    [InlineData(-100, JobBusyPolicy.Skip)]
    [InlineData(0, JobBusyPolicy.Wait)]
    [InlineData(int.MaxValue, JobBusyPolicy.Skip)]
    public async Task EnterAsync_WhenIdle_AcquiresLeaseForAnyPriorityAndPolicy(int priority, JobBusyPolicy policy)
    {
        var gate = new JobGroupGate();

        var result = await gate.EnterAsync(priority, policy, null, CancellationToken.None);

        result.Outcome.Should().Be(JobGateOutcome.Acquired);
        result.Lease.Should().NotBeNull();
        result.Lease!.Dispose();
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 2. 高优先级直通（不抢占，并行）与同/低优先级拦截
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task EnterAsync_HigherPriority_EntersInParallelWithoutPreempting()
    {
        var gate = new JobGroupGate();

        var low = await gate.EnterAsync(10, JobBusyPolicy.Skip, null, CancellationToken.None);
        low.Outcome.Should().Be(JobGateOutcome.Acquired);

        // 严格大于 10 → 直接并行持门
        var high = await gate.EnterAsync(20, JobBusyPolicy.Skip, null, CancellationToken.None);
        high.Outcome.Should().Be(JobGateOutcome.Acquired);

        // 15 介于 10 和 20 之间，不高于当前最高优先级 20 → 必须被挡住
        var mid = await gate.EnterAsync(15, JobBusyPolicy.Skip, null, CancellationToken.None);
        mid.Outcome.Should().Be(JobGateOutcome.Skipped);
        mid.Lease.Should().BeNull();

        // 同为 20 也不能进入（严格大于）
        var sameHigh = await gate.EnterAsync(20, JobBusyPolicy.Skip, null, CancellationToken.None);
        sameHigh.Outcome.Should().Be(JobGateOutcome.Skipped);

        // 释放 20 后最高活跃降至 10，此时 15 可直接进入
        high.Lease!.Dispose();
        var midAfter = await gate.EnterAsync(15, JobBusyPolicy.Skip, null, CancellationToken.None);
        midAfter.Outcome.Should().Be(JobGateOutcome.Acquired);

        midAfter.Lease!.Dispose();
        low.Lease!.Dispose();
    }

    [Fact]
    public async Task EnterAsync_IntMaxValueActive_BlocksAnotherIntMaxValue()
    {
        var gate = new JobGroupGate();

        var first = await gate.EnterAsync(int.MaxValue, JobBusyPolicy.Skip, null, CancellationToken.None);
        var second = await gate.EnterAsync(int.MaxValue, JobBusyPolicy.Skip, null, CancellationToken.None);

        first.Outcome.Should().Be(JobGateOutcome.Acquired);
        second.Outcome.Should().Be(JobGateOutcome.Skipped);

        first.Lease!.Dispose();
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 3. 冲突策略：Skip / 未知枚举回退 / Ignore（不持门）
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task EnterAsync_UnknownBusyPolicy_FallsBackToSkipped()
    {
        var gate = new JobGroupGate();
        using var holder = (await gate.EnterAsync(10, JobBusyPolicy.Skip, null, CancellationToken.None)).Lease!;

        var result = await gate.EnterAsync(5, (JobBusyPolicy)999, null, CancellationToken.None);

        result.Outcome.Should().Be(JobGateOutcome.Skipped);
        result.Lease.Should().BeNull();
    }

    [Fact]
    public async Task EnterAsync_IgnorePolicy_ReturnsNotHeldAndDoesNotHoldGate()
    {
        var gate = new JobGroupGate();
        var holder = await gate.EnterAsync(10, JobBusyPolicy.Skip, null, CancellationToken.None);

        // Ignore 冲突时返回 NotHeld（无租约）
        var ignored = await gate.EnterAsync(5, JobBusyPolicy.Ignore, null, CancellationToken.None);
        ignored.Outcome.Should().Be(JobGateOutcome.NotHeld);
        ignored.Lease.Should().BeNull();

        // 原持有者释放后，门彻底空闲（Ignore 任务未占门，不挡住更低优先级）
        holder.Lease!.Dispose();
        var low = await gate.EnterAsync(0, JobBusyPolicy.Skip, null, CancellationToken.None);
        low.Outcome.Should().Be(JobGateOutcome.Acquired);
        low.Lease!.Dispose();
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 4. Wait 队列：优先级降序 + 同优先级 FIFO + 多级级联放行
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task EnterAsync_WaitPolicy_AdmitsByPriorityDescendingThenFifo()
    {
        var gate = new JobGroupGate();
        var holder = await gate.EnterAsync(10, JobBusyPolicy.Skip, null, CancellationToken.None);

        var order = new List<string>();

        // 依次加入 P=1、P=5(first)、P=5(second)、P=8
        var w1 = gate.EnterAsync(1, JobBusyPolicy.Wait, null, CancellationToken.None);
        var w2 = gate.EnterAsync(5, JobBusyPolicy.Wait, null, CancellationToken.None);
        var w3 = gate.EnterAsync(5, JobBusyPolicy.Wait, null, CancellationToken.None);
        var w4 = gate.EnterAsync(8, JobBusyPolicy.Wait, null, CancellationToken.None);

        // 均应处于等待中
        w1.IsCompleted.Should().BeFalse();
        w2.IsCompleted.Should().BeFalse();
        w3.IsCompleted.Should().BeFalse();
        w4.IsCompleted.Should().BeFalse();

        // 释放原持有者 → 仅最高优先级 w4(P=8) 获门
        holder.Lease!.Dispose();
        var r4 = await w4.WaitAsync(AssertTimeout);
        r4.Outcome.Should().Be(JobGateOutcome.Acquired);
        order.Add("w4");
        w2.IsCompleted.Should().BeFalse();
        w3.IsCompleted.Should().BeFalse();
        w1.IsCompleted.Should().BeFalse();

        // 释放 w4 → 同优先级的先到者 w2(P=5) 获门，w3(P=5) 继续等
        r4.Lease!.Dispose();
        var r2 = await w2.WaitAsync(AssertTimeout);
        r2.Outcome.Should().Be(JobGateOutcome.Acquired);
        order.Add("w2");
        w3.IsCompleted.Should().BeFalse();
        w1.IsCompleted.Should().BeFalse();

        // 释放 w2 → w3(P=5) 获门
        r2.Lease!.Dispose();
        var r3 = await w3.WaitAsync(AssertTimeout);
        r3.Outcome.Should().Be(JobGateOutcome.Acquired);
        order.Add("w3");
        w1.IsCompleted.Should().BeFalse();

        // 释放 w3 → w1(P=1) 获门
        r3.Lease!.Dispose();
        var r1 = await w1.WaitAsync(AssertTimeout);
        r1.Outcome.Should().Be(JobGateOutcome.Acquired);
        order.Add("w1");
        r1.Lease!.Dispose();

        order.Should().Equal("w4", "w2", "w3", "w1");
    }

    [Fact]
    public async Task Release_MultiLevelHolders_AdmitsWaiterAboveRemainingHighestPriority()
    {
        var gate = new JobGroupGate();

        // P=10 与 P=20 并行持门
        var h10 = await gate.EnterAsync(10, JobBusyPolicy.Skip, null, CancellationToken.None);
        var h20 = await gate.EnterAsync(20, JobBusyPolicy.Skip, null, CancellationToken.None);

        // 排队：W1(P=15)、W2(P=15)、W3(P=5)
        var w15First = gate.EnterAsync(15, JobBusyPolicy.Wait, null, CancellationToken.None);
        var w15Second = gate.EnterAsync(15, JobBusyPolicy.Wait, null, CancellationToken.None);
        var w5 = gate.EnterAsync(5, JobBusyPolicy.Wait, null, CancellationToken.None);

        // P=20 释放 → 剩余最高活跃为 10，W1(P=15) > 10 立即放行并与 P=10 并行；W2(P=15) <= 15 必须继续等
        h20.Lease!.Dispose();
        var r15First = await w15First.WaitAsync(AssertTimeout);
        r15First.Outcome.Should().Be(JobGateOutcome.Acquired);
        w15Second.IsCompleted.Should().BeFalse();
        w5.IsCompleted.Should().BeFalse();

        // W1(P=15) 释放 → 剩余最高活跃仍为 10，W2(P=15) 立即放行
        r15First.Lease!.Dispose();
        var r15Second = await w15Second.WaitAsync(AssertTimeout);
        r15Second.Outcome.Should().Be(JobGateOutcome.Acquired);
        w5.IsCompleted.Should().BeFalse();

        // W2 释放但 P=10 仍在 → W3(P=5) 仍等待
        r15Second.Lease!.Dispose();
        w5.IsCompleted.Should().BeFalse();

        // P=10 释放 → 门空闲，W3(P=5) 获门
        h10.Lease!.Dispose();
        var r5 = await w5.WaitAsync(AssertTimeout);
        r5.Outcome.Should().Be(JobGateOutcome.Acquired);
        r5.Lease!.Dispose();
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 5. 超时与取消（FakeTimeProvider 确定性验证）
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task EnterAsync_WaitWithTimeout_TimesOutAndRemovesWaiterFromQueue()
    {
        var time = SchedulerTestHelper.CreateFakeTime();
        var gate = new JobGroupGate(time);
        var holder = await gate.EnterAsync(10, JobBusyPolicy.Skip, null, CancellationToken.None);

        var waiterTask = gate.EnterAsync(5, JobBusyPolicy.Wait, TimeSpan.FromSeconds(5), CancellationToken.None);
        await time.WaitForTimersAsync(1);

        // 4 秒尚未超时
        time.Advance(TimeSpan.FromSeconds(4));
        waiterTask.IsCompleted.Should().BeFalse();

        // 再推进 1 秒命中超时
        time.Advance(TimeSpan.FromSeconds(1));
        var result = await waiterTask.WaitAsync(AssertTimeout);
        result.Outcome.Should().Be(JobGateOutcome.TimedOut);
        result.Lease.Should().BeNull();

        // 释放 holder 后，已超时等待者不会占用名额，后续任务应立即获门
        holder.Lease!.Dispose();
        var after = await gate.EnterAsync(0, JobBusyPolicy.Skip, null, CancellationToken.None);
        after.Outcome.Should().Be(JobGateOutcome.Acquired);
        after.Lease!.Dispose();
    }

    [Fact]
    public async Task EnterAsync_WaitWithoutTimeout_WaitsIndefinitelyUntilReleased()
    {
        var time = SchedulerTestHelper.CreateFakeTime();
        var gate = new JobGroupGate(time);
        var holder = await gate.EnterAsync(10, JobBusyPolicy.Skip, null, CancellationToken.None);

        var waiterTask = gate.EnterAsync(5, JobBusyPolicy.Wait, waitTimeout: null, CancellationToken.None);

        // 推进 2 小时仍继续等待
        time.Advance(TimeSpan.FromHours(2));
        waiterTask.IsCompleted.Should().BeFalse();

        holder.Lease!.Dispose();
        var result = await waiterTask.WaitAsync(AssertTimeout);
        result.Outcome.Should().Be(JobGateOutcome.Acquired);
        result.Lease!.Dispose();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EnterAsync_WaitCanceled_ReturnsCanceledAndCleansWaiter(bool withTimeout)
    {
        var time = SchedulerTestHelper.CreateFakeTime();
        var gate = new JobGroupGate(time);
        var holder = await gate.EnterAsync(10, JobBusyPolicy.Skip, null, CancellationToken.None);
        using var cts = new CancellationTokenSource();

        TimeSpan? timeout = withTimeout ? TimeSpan.FromMinutes(10) : null;
        var waiterTask = gate.EnterAsync(5, JobBusyPolicy.Wait, timeout, cts.Token);
        if (withTimeout)
        {
            await time.WaitForTimersAsync(1);
        }

        cts.Cancel();

        var result = await waiterTask.WaitAsync(AssertTimeout);
        result.Outcome.Should().Be(JobGateOutcome.Canceled);
        result.Lease.Should().BeNull();

        // 确认队列已清理，释放 holder 后门恢复完全空闲
        holder.Lease!.Dispose();
        var next = await gate.EnterAsync(0, JobBusyPolicy.Skip, null, CancellationToken.None);
        next.Outcome.Should().Be(JobGateOutcome.Acquired);
        next.Lease!.Dispose();
    }

    [Fact]
    public async Task EnterAsync_PreCanceledToken_WhenBusyWaitReturnsCanceled()
    {
        var gate = new JobGroupGate();
        using var holder = (await gate.EnterAsync(10, JobBusyPolicy.Skip, null, CancellationToken.None)).Lease!;
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var result = await gate.EnterAsync(5, JobBusyPolicy.Wait, null, cts.Token);

        result.Outcome.Should().Be(JobGateOutcome.Canceled);
        result.Lease.Should().BeNull();
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 6. GateLease 幂等释放与重复 Dispose 保护
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task GateLease_DoubleDispose_IsIdempotentAndDoesNotOverRelease()
    {
        var gate = new JobGroupGate();
        var h10 = await gate.EnterAsync(10, JobBusyPolicy.Skip, null, CancellationToken.None);
        var w1 = gate.EnterAsync(10, JobBusyPolicy.Wait, null, CancellationToken.None);
        var w2 = gate.EnterAsync(10, JobBusyPolicy.Wait, null, CancellationToken.None);

        // 第一次释放放行 w1
        h10.Lease!.Dispose();
        var r1 = await w1.WaitAsync(AssertTimeout);
        r1.Outcome.Should().Be(JobGateOutcome.Acquired);

        // 重复释放旧 lease 不得误减活跃计数或放行 w2
        h10.Lease!.Dispose();
        h10.Lease!.Dispose();
        w2.IsCompleted.Should().BeFalse();

        // 正常释放 r1 后 w2 才获门
        r1.Lease!.Dispose();
        var r2 = await w2.WaitAsync(AssertTimeout);
        r2.Outcome.Should().Be(JobGateOutcome.Acquired);
        r2.Lease!.Dispose();
    }
}
