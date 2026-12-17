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

using System.Collections.Concurrent;

namespace Lunarium.Scheduler.IntegrationTests.Helpers;

public sealed class IntegrationLogRecord(string Category, LogLevel Level, string Message, Exception? Exception)
{
    public string Category { get; } = Category;
    public LogLevel Level { get; } = Level;
    public string Message { get; } = Message;
    public Exception? Exception { get; } = Exception;
}

/// <summary>
/// 真实 ILoggerProvider 内存收集器，用于验证 Generic Host + ILoggerFactory 端到端日志管道
/// </summary>
public sealed class InMemoryLoggerProvider : ILoggerProvider
{
    public ConcurrentQueue<IntegrationLogRecord> Records { get; } = new();

    public ILogger CreateLogger(string categoryName) => new CategoryLogger(categoryName, Records);

    public void Dispose() { }

    private sealed class CategoryLogger(string category, ConcurrentQueue<IntegrationLogRecord> records) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            records.Enqueue(new IntegrationLogRecord(category, logLevel, formatter(state, exception), exception));
        }
    }
}

public interface IModuleDataService
{
    string ModuleName { get; }
    void RecordCall(string source);
    IReadOnlyList<string> Calls { get; }
}

public sealed class ModuleDataService(string moduleName) : IModuleDataService
{
    private readonly ConcurrentQueue<string> _calls = new();
    public string ModuleName { get; } = moduleName;
    public void RecordCall(string source) => _calls.Enqueue($"{ModuleName}:{source}");
    public IReadOnlyList<string> Calls => _calls.ToArray();
}

public sealed class ModuleSyncJob(IModuleDataService dataService) : IJob
{
    public void Execute() => dataService.RecordCall(JobExecutionContext.Current?.Name ?? nameof(ModuleSyncJob));
}

public sealed class ModuleAsyncJob(IModuleDataService dataService) : IAsyncJob
{
    public async Task ExecuteAsync()
    {
        await Task.Yield();
        dataService.RecordCall(JobExecutionContext.Current?.Name ?? nameof(ModuleAsyncJob));
    }
}
