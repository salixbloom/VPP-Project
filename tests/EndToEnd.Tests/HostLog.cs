using System.Reflection;
using Microsoft.Extensions.Logging;
using Xunit;
using Xunit.v3;

namespace EndToEnd.Tests;

/// <summary>
/// Holds what the AppHost logs instead of printing it. Every start and stop logs dozens of failed
/// health checks and database startup lines that are not faults, and they bury the test results.
/// The log is shown when it can explain something: a failed test or a stack that did not start.
/// </summary>
internal sealed class HostLog : ILoggerProvider
{
    /// <summary>The oldest entries are dropped past this many, so a stuck stack cannot flood the output.</summary>
    public const int Capacity = 500;

    private readonly Queue<string> _entries = new();
    private int _dropped;

    /// <summary>The log of the stack started last. Stacks never run side by side within an assembly.</summary>
    public static HostLog? Current { get; set; }

    /// <summary>Returns everything held so far and forgets it, so two failures do not repeat it.</summary>
    public string Take()
    {
        lock (_entries)
        {
            string text = string.Join(Environment.NewLine, _entries);
            text = _dropped > 0 ? $"({_dropped} older entries dropped){Environment.NewLine}{text}" : text;
            _entries.Clear();
            _dropped = 0;
            return text;
        }
    }

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

    public void Dispose()
    {
    }

    private void Add(string entry)
    {
        lock (_entries)
        {
            _entries.Enqueue(entry);
            if (_entries.Count > Capacity)
            {
                _entries.Dequeue();
                _dropped++;
            }
        }
    }

    private sealed class Logger(HostLog log, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            string entry = $"{DateTime.UtcNow:HH:mm:ss} {logLevel} {category}: {formatter(state, exception)}";
            log.Add(exception is null ? entry : $"{entry}{Environment.NewLine}{exception}");
        }
    }
}

/// <summary>Adds the held AppHost log to the output of a test that failed.</summary>
[AttributeUsage(AttributeTargets.Assembly)]
internal sealed class ShowHostLogOnFailureAttribute : BeforeAfterTestAttribute
{
    public override void After(MethodInfo methodUnderTest, IXunitTest test)
    {
        if (TestContext.Current.TestState?.Result == TestResult.Failed
            && HostLog.Current?.Take() is { Length: > 0 } log)
        {
            TestContext.Current.TestOutputHelper?.WriteLine($"AppHost log:{Environment.NewLine}{log}");
        }
    }
}
