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

namespace Lunarium.Scheduler.Tests.Models;

/// <summary>
/// JobExecutionContext 的 AsyncLocal 传播、嵌套恢复、幂等释放与并发隔离测试
/// </summary>
[Trait("Category", "Unit")]
public class JobExecutionContextTests
{
    private static JobExecutionContext MakeContext(string name, DateTimeOffset? scheduledFor = null)
    {
        var job = new ScheduledJob(typeof(SimpleSyncJob), "* * * * *", name: name);
        return new JobExecutionContext(new JobInfo(job), scheduledFor ?? SchedulerTestHelper.DefaultStartUtc);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 1. 默认状态与基础 Enter / Dispose
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Current_OutsideExecution_IsNull()
    {
        JobExecutionContext.Current.Should().BeNull();
    }

    [Fact]
    public void Enter_SetsCurrentAndExposesProperties_RestoresNullOnDispose()
    {
        var scheduledFor = SchedulerTestHelper.DefaultStartUtc.AddMinutes(5);
        var ctx = MakeContext("CtxJob", scheduledFor);

        using (JobExecutionContext.Enter(ctx))
        {
            JobExecutionContext.Current.Should().BeSameAs(ctx);
            JobExecutionContext.Current!.Name.Should().Be("CtxJob");
            JobExecutionContext.Current.Job.Name.Should().Be("CtxJob");
            JobExecutionContext.Current.ScheduledFor.Should().Be(scheduledFor);
        }

        JobExecutionContext.Current.Should().BeNull();
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 2. 嵌套作用域与重复 Dispose 幂等性
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Enter_NestedScopes_RestoresPreviousContextInLifoOrder()
    {
        var outer = MakeContext("Outer");
        var inner = MakeContext("Inner");

        using (JobExecutionContext.Enter(outer))
        {
            JobExecutionContext.Current.Should().BeSameAs(outer);

            using (JobExecutionContext.Enter(inner))
            {
                JobExecutionContext.Current.Should().BeSameAs(inner);
            }

            JobExecutionContext.Current.Should().BeSameAs(outer);
        }

        JobExecutionContext.Current.Should().BeNull();
    }

    [Fact]
    public void Scope_DoubleDispose_IsIdempotentAndDoesNotClobberLaterContext()
    {
        var ctx1 = MakeContext("First");
        var ctx2 = MakeContext("Second");

        var scope1 = JobExecutionContext.Enter(ctx1);
        scope1.Dispose();
        JobExecutionContext.Current.Should().BeNull();

        using (JobExecutionContext.Enter(ctx2))
        {
            // 第二次释放旧 scope1 不得覆盖当前 ctx2
            scope1.Dispose();
            JobExecutionContext.Current.Should().BeSameAs(ctx2);
        }

        JobExecutionContext.Current.Should().BeNull();
    }

    [Fact]
    public void Enter_WhenExceptionThrownInsideUsing_StillRestoresPreviousContext()
    {
        var ctx = MakeContext("ThrowCtx");

        var act = () =>
        {
            using var _ = JobExecutionContext.Enter(ctx);
            JobExecutionContext.Current.Should().BeSameAs(ctx);
            throw new InvalidOperationException("boom");
        };

        act.Should().Throw<InvalidOperationException>();
        JobExecutionContext.Current.Should().BeNull();
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 3. AsyncLocal 跨 await / Task.Run 流动与兄弟任务隔离
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Enter_FlowsAcrossAwaitAndChildTaskRun()
    {
        var ctx = MakeContext("AsyncFlow");

        using (JobExecutionContext.Enter(ctx))
        {
            await Task.Yield();
            JobExecutionContext.Current.Should().BeSameAs(ctx);

            var childCaptured = await Task.Run(async () =>
            {
                await Task.Yield();
                return JobExecutionContext.Current;
            });

            childCaptured.Should().BeSameAs(ctx);
        }

        JobExecutionContext.Current.Should().BeNull();
    }

    [Fact]
    [Trait("Category", "Concurrency")]
    public async Task Enter_ConcurrentSiblingTasks_AreCompletelyIsolated()
    {
        var tasks = Enumerable.Range(0, 24).Select(i => Task.Run(async () =>
        {
            var expectedName = $"Worker-{i}";
            var ctx = MakeContext(expectedName);

            using (JobExecutionContext.Enter(ctx))
            {
                JobExecutionContext.Current!.Name.Should().Be(expectedName);
                await Task.Delay(Random.Shared.Next(1, 10));
                JobExecutionContext.Current!.Name.Should().Be(expectedName);
                await Task.Yield();
                JobExecutionContext.Current!.Name.Should().Be(expectedName);
            }

            JobExecutionContext.Current.Should().BeNull();
        }));

        await Task.WhenAll(tasks);
    }
}
