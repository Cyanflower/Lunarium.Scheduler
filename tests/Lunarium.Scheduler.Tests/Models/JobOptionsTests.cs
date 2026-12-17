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
/// JobOptions 与 JobExecutionHistory 模型契约测试
/// </summary>
[Trait("Category", "Unit")]
public class JobOptionsTests
{
    // ─────────────────────────────────────────────────────────────────────────
    // 1. JobOptions 默认值与赋值
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void JobOptions_DefaultValues_AreExpected()
    {
        var options = new JobOptions();

        options.Name.Should().BeNull();
        options.TimeZone.Should().BeNull();
        options.Group.Should().BeNull();
        options.Priority.Should().Be(0);
        options.BusyPolicy.Should().Be(JobBusyPolicy.Ignore);
        options.WaitTimeout.Should().BeNull();
    }

    [Fact]
    public void JobOptions_SetAllProperties_RetainsValues()
    {
        var tz = TimeZoneTestHelper.Tokyo;
        var timeout = TimeSpan.FromSeconds(15);

        var options = new JobOptions
        {
            Name = "同步任务",
            TimeZone = tz,
            Group = "sync-group",
            Priority = 42,
            BusyPolicy = JobBusyPolicy.Wait,
            WaitTimeout = timeout
        };

        options.Name.Should().Be("同步任务");
        options.TimeZone.Should().BeSameAs(tz);
        options.Group.Should().Be("sync-group");
        options.Priority.Should().Be(42);
        options.BusyPolicy.Should().Be(JobBusyPolicy.Wait);
        options.WaitTimeout.Should().Be(timeout);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 2. JobExecutionHistory 默认值与赋值
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void JobExecutionHistory_Properties_RoundTripCorrectly()
    {
        var executedAt = SchedulerTestHelper.DefaultStartUtc;
        var history = new JobExecutionHistory
        {
            ExecutedAt = executedAt,
            Duration = TimeSpan.FromMilliseconds(123.45),
            Success = false,
            ErrorMessage = "boom",
            StackTrace = "at Foo.Bar()"
        };

        history.ExecutedAt.Should().Be(executedAt);
        history.Duration.Should().Be(TimeSpan.FromMilliseconds(123.45));
        history.Success.Should().BeFalse();
        history.ErrorMessage.Should().Be("boom");
        history.StackTrace.Should().Be("at Foo.Bar()");
    }
}
