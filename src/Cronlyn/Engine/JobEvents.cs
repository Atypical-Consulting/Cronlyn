using System.Diagnostics.CodeAnalysis;
using Cronlyn.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Cronlyn.Engine;

/// <summary>
/// Hands <see cref="JobEvent"/>s to the registered <see cref="IJobEventHandler"/>s: in process, at most once, on one background loop in the
/// order they were raised, each handler call in a new DI scope. At most 10,000 events wait; past that, new ones are dropped and counted.
/// </summary>
[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "A singleton that lives as long as the host; its SemaphoreSlim never allocates a wait handle.")]
internal sealed partial class JobEvents(IServiceScopeFactory scopes, TimeProvider timeProvider, SecretRedactor redactor, ILogger<JobEvents> logger)
{
    internal const int Capacity = 10_000;
    private static readonly TimeSpan DropLogInterval = TimeSpan.FromMinutes(1);
    private readonly Queue<JobEvent> _queue = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly Lock _lock = new();
    private int? _handlerCount;
    private Task? _loop;
    private long _dropped;
    private DateTimeOffset _lastDropLog = DateTimeOffset.MinValue;
    private TaskCompletionSource _idle = Completed();

    /// <summary>How many events wait for the handlers now.</summary>
    internal int Waiting
    {
        get
        {
            lock (_lock)
            {
                return _queue.Count;
            }
        }
    }

    /// <summary>How many events were dropped since the last <c>JobEventsDropped</c> log.</summary>
    internal long Dropped => Interlocked.Read(ref _dropped);

    /// <summary>True when at least one handler is registered: without one, no event is built at all.</summary>
    internal bool HasHandlers
    {
        get
        {
            if (_handlerCount is null)
            {
                using var scope = scopes.CreateScope();
                _handlerCount = scope.ServiceProvider.GetServices<IJobEventHandler>().Count();
            }

            return _handlerCount > 0;
        }
    }

    /// <summary>Queues an event raised by this process after the storage recorded the change.</summary>
    internal void Raise(JobEvent jobEvent)
    {
        if (!HasHandlers)
        {
            return;
        }

        lock (_lock)
        {
            if (_queue.Count >= Capacity)
            {
                Interlocked.Increment(ref _dropped);
                return;
            }

            _queue.Enqueue(jobEvent);
            if (_idle.Task.IsCompleted)
            {
                _idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            if (_loop is null)
            {
                using (ExecutionContext.SuppressFlow())
                {
                    _loop = Task.Run(LoopAsync);
                }
            }
        }

        _signal.Release();
    }

    /// <summary>Raises the event of an attempt whose outcome the storage recorded; nothing for a released or throttled attempt.</summary>
    internal void RaiseOutcome(JobExecution job, int attempt, AttemptCompletion completion)
    {
        var kind = completion.NewState switch
        {
            JobState.Succeeded => JobEventKind.Succeeded,
            JobState.DeadLettered => JobEventKind.DeadLettered,
            JobState.Cancelled => JobEventKind.Cancelled,
            JobState.Skipped => JobEventKind.Skipped,
            JobState.Scheduled or JobState.Enqueued when completion.Outcome is AttemptOutcome.Failed or AttemptOutcome.TimedOut => JobEventKind.RetryScheduled,
            _ => (JobEventKind?)null,
        };
        if (kind is { } k)
        {
            Raise(From(job, k, completion.FinishedAt, attempt) with
            {
                Outcome = completion.Outcome,
                NextAttemptAt = k == JobEventKind.RetryScheduled ? completion.NextDueAt : null,
                ExceptionType = completion.ExceptionType,
                ExceptionMessage = completion.ExceptionMessage is { } message ? redactor.Redact(message) : null,
                ErrorCode = completion.ErrorCode,
            });
        }
    }

    internal static JobEvent From(JobExecution job, JobEventKind kind, DateTimeOffset at, int attempt) => new()
    {
        Kind = kind,
        JobId = job.Id,
        JobName = job.JobName,
        At = at,
        Queue = job.Queue,
        Tenant = job.Tenant,
        RecurringJobName = job.RecurringJobName,
        Attempt = attempt,
        Tags = job.Tags,
    };

    /// <summary>Completes once every event raised so far was handled.</summary>
    internal Task WaitUntilIdleAsync(CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            return _idle.Task.WaitAsync(cancellationToken);
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "A handler's failure is logged and changes nothing for the job or the next handler.")]
    private async Task LoopAsync()
    {
        while (true)
        {
            await _signal.WaitAsync();
            JobEvent jobEvent;
            lock (_lock)
            {
                jobEvent = _queue.Dequeue();
            }

            for (var index = 0; index < _handlerCount; index++)
            {
                IJobEventHandler? handler = null;
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    handler = scope.ServiceProvider.GetServices<IJobEventHandler>().ElementAt(index);
                    await handler.HandleAsync(jobEvent, CancellationToken.None);
                }
                catch (Exception exception)
                {
                    LogHandlerFailed(logger, redactor.ForLogs(exception), handler?.GetType().FullName ?? "?", jobEvent.Kind, jobEvent.JobId);
                }
            }

            LogDrops();
            lock (_lock)
            {
                if (_queue.Count == 0)
                {
                    _idle.TrySetResult();
                }
            }
        }
    }

    private void LogDrops()
    {
        var now = timeProvider.GetUtcNow();
        if (Interlocked.Read(ref _dropped) > 0 && now - _lastDropLog >= DropLogInterval)
        {
            _lastDropLog = now;
            LogDropped(logger, Interlocked.Exchange(ref _dropped, 0), Capacity);
        }
    }

    private static TaskCompletionSource Completed()
    {
        var source = new TaskCompletionSource();
        source.SetResult();
        return source;
    }

    [LoggerMessage(EventName = "JobEventHandlerFailed", Level = LogLevel.Warning, Message = "The job event handler {Handler} failed on the {Kind} event of job {JobId}.")]
    private static partial void LogHandlerFailed(ILogger logger, Exception exception, string handler, JobEventKind kind, JobId jobId);

    [LoggerMessage(EventName = "JobEventsDropped", Level = LogLevel.Warning, Message = "{Count} job events were dropped: {Capacity} events already waited for the handlers.")]
    private static partial void LogDropped(ILogger logger, long count, int capacity);
}
