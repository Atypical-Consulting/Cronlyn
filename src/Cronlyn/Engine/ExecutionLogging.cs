using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using Cronlyn.Storage;
using Microsoft.Extensions.Logging;

namespace Cronlyn.Engine;

/// <summary>The scope properties every log line written during an execution carries: <c>JobId</c>, <c>JobName</c>, <c>Attempt</c>.</summary>
internal sealed class JobLogScope(JobId jobId, string jobName, int attempt) : IReadOnlyList<KeyValuePair<string, object?>>
{
    private readonly KeyValuePair<string, object?>[] _properties =
    [
        new("JobId", jobId.ToString()),
        new("JobName", jobName),
        new("Attempt", attempt),
    ];

    public int Count => _properties.Length;
    public KeyValuePair<string, object?> this[int index] => _properties[index];
    public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() => ((IEnumerable<KeyValuePair<string, object?>>)_properties).GetEnumerator();
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    public override string ToString() => $"JobId:{_properties[0].Value} JobName:{_properties[1].Value} Attempt:{_properties[2].Value}";
}

/// <summary>Collects the <c>ILogger</c> lines of one execution; the engine flushes them to storage every cycle and at the end, so the dashboard shows them live.</summary>
[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "A SemaphoreSlim that is only awaited never allocates a wait handle; nothing to release.")]
internal sealed class ExecutionLogSink(JobId jobId, int attempt, TimeProvider timeProvider)
{
    private static readonly AsyncLocal<ExecutionLogSink?> CurrentSink = new();
    private readonly ConcurrentQueue<ExecutionLogEntry> _entries = new();
    private readonly SemaphoreSlim _flush = new(1, 1);
    private List<ExecutionLogEntry>? _unsent; // a batch the storage refused: sent first by the next flush

    /// <summary>The sink of the execution running on the current async flow, if any.</summary>
    public static ExecutionLogSink? Current
    {
        get => CurrentSink.Value;
        set => CurrentSink.Value = value;
    }

    public void Add(LogLevel level, string category, string message, Exception? exception) => _entries.Enqueue(new ExecutionLogEntry
    {
        JobId = jobId,
        Attempt = attempt,
        Timestamp = timeProvider.GetUtcNow(),
        Level = level,
        Category = category,
        Message = message,
        Exception = exception?.ToString(),
    });

    public async Task FlushAsync(IJobStorage storage, CancellationToken cancellationToken)
    {
        await _flush.WaitAsync(cancellationToken);
        try
        {
            var batch = _unsent ?? [];
            _unsent = null;
            while (_entries.TryDequeue(out var entry))
            {
                batch.Add(entry);
            }

            if (batch.Count > 0)
            {
                try
                {
                    await storage.AppendLogsAsync(batch, cancellationToken);
                }
                catch
                {
                    // Often the error lines of a failed run: kept, in order, ahead of the lines written since.
                    _unsent = batch;
                    throw;
                }
            }
        }
        finally
        {
            _flush.Release();
        }
    }
}

/// <summary>Sends the log lines written during an execution (any category) to its <see cref="ExecutionLogSink"/>.</summary>
internal sealed class ExecutionLoggerProvider : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new ExecutionLogger(categoryName);

    public void Dispose()
    {
    }

    private sealed class ExecutionLogger(string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None && ExecutionLogSink.Current is not null;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                ExecutionLogSink.Current!.Add(logLevel, category, formatter(state, exception), exception);
            }
        }
    }
}
