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
/// 单条捕获的日志记录
/// </summary>
public sealed record RecordedLog(LogLevel Level, string Message, Exception? Exception);

/// <summary>
/// 线程安全的内存日志记录器，用于验证调度器在各路径下输出的日志级别、内容与异常
/// </summary>
public sealed class RecordingLogger : ILogger
{
    private readonly object _lock = new();
    private readonly List<RecordedLog> _logs = new();
    private readonly List<(Func<RecordedLog, bool> Predicate, TaskCompletionSource<RecordedLog> Tcs)> _waiters = new();

    public IReadOnlyList<RecordedLog> Logs
    {
        get
        {
            lock (_lock)
            {
                return _logs.ToArray();
            }
        }
    }

    public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        var record = new RecordedLog(logLevel, formatter(state, exception), exception);

        lock (_lock)
        {
            _logs.Add(record);

            for (int i = _waiters.Count - 1; i >= 0; i--)
            {
                if (_waiters[i].Predicate(record))
                {
                    _waiters[i].Tcs.TrySetResult(record);
                    _waiters.RemoveAt(i);
                }
            }
        }
    }

    /// <summary>
    /// 等待满足条件的日志出现（先检查已有日志，未命中再异步等待）
    /// </summary>
    public Task<RecordedLog> WaitForLogAsync(
        Func<RecordedLog, bool> predicate,
        TimeSpan? timeout = null)
    {
        TaskCompletionSource<RecordedLog> tcs;
        lock (_lock)
        {
            var existing = _logs.FirstOrDefault(predicate);
            if (existing != null)
            {
                return Task.FromResult(existing);
            }

            tcs = new TaskCompletionSource<RecordedLog>(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add((predicate, tcs));
        }

        return tcs.Task.WaitAsync(timeout ?? TimeSpan.FromSeconds(5));
    }

    private sealed class NullScope : IDisposable
    {
        public static readonly NullScope Instance = new();
        public void Dispose() { }
    }
}
