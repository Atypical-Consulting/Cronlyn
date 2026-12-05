using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Cronlyn.Tests;

/// <summary>Records the event name of every log line written at warning level or above.</summary>
internal sealed class LogRecorder : ILoggerProvider, ILogger
{
    public ConcurrentQueue<string> Events { get; } = new();

    /// <summary>Called after each recorded line (a test clock's pulse, so its waits look again).</summary>
    public Action? Logged { get; set; }

    public ILogger CreateLogger(string categoryName) => this;

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (IsEnabled(logLevel))
        {
            Events.Enqueue(eventId.Name ?? formatter(state, exception));
            Logged?.Invoke();
        }
    }

    public void Dispose()
    {
    }
}
