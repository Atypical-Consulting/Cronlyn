namespace Cronlyn;

/// <summary>Runs before Cronlyn stores a new job: it can add tags, set the tenant, or refuse the job by throwing.</summary>
public interface IEnqueueFilter
{
    /// <summary>Called once for each job about to be stored; an exception refuses the job and reaches the caller.</summary>
    /// <param name="context">The job about to be stored, whose tags and tenant the filter can change.</param>
    /// <param name="cancellationToken">The token of the call that creates the job.</param>
    /// <returns>A task that completes when the filter is done.</returns>
    Task OnEnqueueAsync(EnqueueContext context, CancellationToken cancellationToken);
}

/// <summary>A job about to be stored, as an <see cref="IEnqueueFilter"/> sees it.</summary>
public sealed class EnqueueContext
{
    private readonly Dictionary<string, string> _tags;

    internal EnqueueContext(string jobName, string? payload, string queue, DateTimeOffset dueAt, string? recurringJobName, string? tenant, IReadOnlyDictionary<string, string>? tags)
    {
        JobName = jobName;
        Payload = payload;
        Queue = queue;
        DueAt = dueAt;
        RecurringJobName = recurringJobName;
        Tenant = tenant;
        _tags = tags is null ? new(StringComparer.Ordinal) : new(tags, StringComparer.Ordinal);
    }

    /// <summary>The registered name of the job.</summary>
    public string JobName { get; }

    /// <summary>The payload as JSON; null for a job with no payload.</summary>
    public string? Payload { get; }

    /// <summary>The queue the job will wait in.</summary>
    public string Queue { get; }

    /// <summary>When the job is due to run.</summary>
    public DateTimeOffset DueAt { get; }

    /// <summary>The recurring job's name when the job is one of its occurrences; null otherwise.</summary>
    public string? RecurringJobName { get; }

    /// <summary>The tenant the job belongs to; a filter can set it, for example from the current request.</summary>
    public string? Tenant { get; set; }

    /// <summary>The tags set so far, by the caller and by the filters before this one.</summary>
    public IReadOnlyDictionary<string, string> Tags => _tags;

    /// <summary>Adds a tag or replaces its value, after checking it against the tag rules.</summary>
    /// <param name="key">1 to 64 letters, digits, '.', '_' or '-'; keys starting with "cronlyn." are reserved.</param>
    /// <param name="value">1 to 200 characters, no control characters.</param>
    /// <exception cref="CronlynException"><c>CRN-INVALID-REQUEST</c> when the tag breaks a rule or looks like a secret.</exception>
    public void SetTag(string key, string value)
    {
        Engine.JobTags.ValidateOne(JobName, key, value);
        if (!_tags.ContainsKey(key) && _tags.Count >= Engine.JobTags.MaxTags)
        {
            throw Engine.JobTags.TooMany(JobName);
        }

        _tags[key] = value;
    }
}

/// <summary>Told about each change of a job's state, once the storage has recorded it.</summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix", Justification = "It handles JobEvent values; it is not a .NET event delegate, and the name matches AddEventHandler.")]
public interface IJobEventHandler
{
    /// <summary>Handles one event; an exception is logged and changes nothing for the job.</summary>
    /// <param name="jobEvent">What changed.</param>
    /// <param name="cancellationToken">Cancelled when the application stops.</param>
    /// <returns>A task that completes when the event is handled.</returns>
    Task HandleAsync(JobEvent jobEvent, CancellationToken cancellationToken);
}

/// <summary>The kinds of change a <see cref="JobEvent"/> describes.</summary>
public enum JobEventKind
{
    /// <summary>A node claimed the job and starts an attempt.</summary>
    Started,

    /// <summary>The attempt succeeded.</summary>
    Succeeded,

    /// <summary>A failed or timed-out attempt is recorded and another attempt is due at <see cref="JobEvent.NextAttemptAt"/>.</summary>
    RetryScheduled,

    /// <summary>The job failed for good.</summary>
    DeadLettered,

    /// <summary>The job was cancelled, before it started or while it ran.</summary>
    Cancelled,

    /// <summary>A middleware skipped the execution.</summary>
    Skipped,

    /// <summary>The job's time-to-live ran out before it started.</summary>
    Expired,
}

/// <summary>A change of a job's state, recorded by the storage.</summary>
public sealed record JobEvent
{
    /// <summary>What changed.</summary>
    public required JobEventKind Kind { get; init; }

    /// <summary>The job's id.</summary>
    public required JobId JobId { get; init; }

    /// <summary>The job's registered name.</summary>
    public required string JobName { get; init; }

    /// <summary>When the change was recorded.</summary>
    public required DateTimeOffset At { get; init; }

    /// <summary>The job's queue.</summary>
    public string Queue { get; init; } = "default";

    /// <summary>The job's tenant, or null.</summary>
    public string? Tenant { get; init; }

    /// <summary>The recurring job the execution belongs to, or null.</summary>
    public string? RecurringJobName { get; init; }

    /// <summary>The attempt the event is about; 0 when the job never started.</summary>
    public int Attempt { get; init; }

    /// <summary>The outcome of the attempt that ended, for the events that end one.</summary>
    public AttemptOutcome? Outcome { get; init; }

    /// <summary>When the next attempt is due, for <see cref="JobEventKind.RetryScheduled"/>.</summary>
    public DateTimeOffset? NextAttemptAt { get; init; }

    /// <summary>The full name of the exception type of a failed attempt.</summary>
    public string? ExceptionType { get; init; }

    /// <summary>The exception message of a failed attempt, secrets redacted.</summary>
    public string? ExceptionMessage { get; init; }

    /// <summary>The Cronlyn error code of the failure, if any.</summary>
    public string? ErrorCode { get; init; }

    /// <summary>The job's tags.</summary>
    public IReadOnlyDictionary<string, string> Tags { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);
}
