using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Cronlyn.Specs.Steps.Core;

/// <summary>
/// Scenario state of LifecycleHooks.feature and TagsAndRunReports.feature, registered as a singleton on every node: what the test enqueue
/// filter does, the ambient request values it reads, and what the test event handlers and middleware saw.
/// </summary>
public sealed class LifecycleProbe
{
    private int _filterCalls;
    private int _handled;

    /// <summary>What <see cref="TestEnqueueFilter"/> does to each job about to be stored; null: nothing.</summary>
    public Action<EnqueueContext>? OnEnqueue { get; set; }

    public int FilterCalls => Volatile.Read(ref _filterCalls);

    /// <summary>The current request's correlation id, as a web app would hold it.</summary>
    public AsyncLocal<string?> CorrelationId { get; } = new();

    /// <summary>The current request's tenant.</summary>
    public AsyncLocal<string?> Tenant { get; } = new();

    /// <summary>The tag <see cref="TagReadingMiddleware"/> reads, and what it read on each run.</summary>
    public string MiddlewareTag { get; set; } = "";

    public ConcurrentQueue<string?> MiddlewareReads { get; } = new();

    /// <summary>What <see cref="RecordingEventHandler"/> does before recording an event; null: nothing.</summary>
    public Func<JobEvent, int, Task>? BeforeRecording { get; set; }

    public ConcurrentQueue<JobEvent> Events { get; } = new();

    public ConcurrentQueue<JobEvent> SecondHandlerEvents { get; } = new();

    public ConcurrentQueue<ScopedProbe> ScopedInstances { get; } = new();

    public LogCapture Logs { get; } = new();

    internal void CountFilterCall() => Interlocked.Increment(ref _filterCalls);

    /// <summary>Numbers the events the recording handler receives, from 1.</summary>
    internal int NextHandled() => Interlocked.Increment(ref _handled);
}

public sealed class TestEnqueueFilter(LifecycleProbe probe) : IEnqueueFilter
{
    public Task OnEnqueueAsync(EnqueueContext context, CancellationToken cancellationToken)
    {
        probe.CountFilterCall();
        probe.OnEnqueue?.Invoke(context);
        return Task.CompletedTask;
    }
}

public sealed class RecordingEventHandler(LifecycleProbe probe) : IJobEventHandler
{
    public async Task HandleAsync(JobEvent jobEvent, CancellationToken cancellationToken)
    {
        if (probe.BeforeRecording is { } before)
        {
            await before(jobEvent, probe.NextHandled());
        }

        probe.Events.Enqueue(jobEvent);
    }
}

public sealed class ThrowingEventHandler : IJobEventHandler
{
    public Task HandleAsync(JobEvent jobEvent, CancellationToken cancellationToken)
        => throw new InvalidOperationException($"Simulated failure on the {jobEvent.Kind} event.");
}

public sealed class SecondEventHandler(LifecycleProbe probe) : IJobEventHandler
{
    public Task HandleAsync(JobEvent jobEvent, CancellationToken cancellationToken)
    {
        probe.SecondHandlerEvents.Enqueue(jobEvent);
        return Task.CompletedTask;
    }
}

/// <summary>A scoped service: one instance per DI scope.</summary>
public sealed class ScopedProbe;

public sealed class ScopeRecordingHandler(LifecycleProbe probe, ScopedProbe scoped) : IJobEventHandler
{
    public Task HandleAsync(JobEvent jobEvent, CancellationToken cancellationToken)
    {
        probe.ScopedInstances.Enqueue(scoped);
        return Task.CompletedTask;
    }
}

public sealed class TagReadingMiddleware(LifecycleProbe probe) : IJobMiddleware
{
    public Task InvokeAsync(JobContext context, JobDelegate next)
    {
        probe.MiddlewareReads.Enqueue(context.Tags.GetValueOrDefault(probe.MiddlewareTag));
        return next(context);
    }
}

/// <summary>One log line with its event name and structured values.</summary>
public sealed record LoggedEvent(string Category, string EventName, LogLevel Level, string Message, IReadOnlyDictionary<string, object?> Values);

/// <summary>Captures log lines with their <see cref="EventId"/> name and structured values.</summary>
public sealed class LogCapture : ILoggerProvider
{
    public ConcurrentQueue<LoggedEvent> Entries { get; } = new();

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

    public void Dispose()
    {
    }

    private sealed class Logger(LogCapture owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var values = state is IEnumerable<KeyValuePair<string, object?>> pairs
                ? pairs.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal)
                : [];
            owner.Entries.Enqueue(new LoggedEvent(category, eventId.Name ?? "", logLevel, formatter(state, exception), values));
        }
    }
}
