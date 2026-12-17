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

namespace Lunarium.Scheduler.Tests.Helpers;

/// <summary>
/// 跨 Linux / macOS / Windows 平台安全获取测试用时区
/// </summary>
public static class TimeZoneTestHelper
{
    public static TimeZoneInfo Tokyo => Find("Asia/Tokyo", "Tokyo Standard Time");

    public static TimeZoneInfo NewYork => Find("America/New_York", "Eastern Standard Time");

    public static TimeZoneInfo Shanghai => Find("Asia/Shanghai", "China Standard Time");

    private static TimeZoneInfo Find(string ianaId, string windowsId)
    {
        if (TimeZoneInfo.TryFindSystemTimeZoneById(ianaId, out var tz))
        {
            return tz;
        }

        if (TimeZoneInfo.TryFindSystemTimeZoneById(windowsId, out tz))
        {
            return tz;
        }

        throw new TimeZoneNotFoundException($"无法找到时区: {ianaId} / {windowsId}");
    }
}
