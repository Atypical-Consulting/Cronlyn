using System.Globalization;
using System.Runtime.InteropServices;
using Cronlyn.Engine;

namespace Cronlyn.Storage;

/// <summary>
/// The position of a job change in the order of <see cref="IJobStorage.ReadChangesAsync"/>: its time in Unix milliseconds, then the job id,
/// the attempt and the kind. Formatted <c>&lt;unix ms&gt;.&lt;job id&gt;.&lt;attempt&gt;.&lt;kind&gt;</c>, it is the event stream's resume id.
/// </summary>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct JobChangeCursor(long UnixMilliseconds, JobId JobId, int Attempt, JobEventKind Kind) : IComparable<JobChangeCursor>
{
    /// <summary>The cursor of <paramref name="change"/>.</summary>
    public static JobChangeCursor Of(JobEvent change) => new(change.At.ToUnixTimeMilliseconds(), change.JobId, change.Attempt, change.Kind);

    /// <summary>The cursor's time.</summary>
    public DateTimeOffset At => DateTimeOffset.FromUnixTimeMilliseconds(UnixMilliseconds);

    /// <summary>The cursor as text: <c>1764925205000.0193a4c27e1b7d3a9a514c2f0e6b8d11.1.Started</c>.</summary>
    public string Format() => string.Create(CultureInfo.InvariantCulture, $"{UnixMilliseconds}.{JobId}.{Attempt}.{Kind}");

    /// <summary>Parses the text of <see cref="Format"/>, and nothing else.</summary>
    public static bool TryParse(string? text, out JobChangeCursor cursor)
    {
        cursor = default;
        var parts = text?.Split('.');
        if (parts is not [var ms, var id, var attempt, var kind]
            || !long.TryParse(ms, NumberStyles.None, CultureInfo.InvariantCulture, out var unixMilliseconds)
            || !Guid.TryParseExact(id, "N", out var guid)
            || !int.TryParse(attempt, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            || kind.Length == 0 || !char.IsAsciiLetterUpper(kind[0])
            || !Enum.TryParse<JobEventKind>(kind, ignoreCase: false, out var eventKind) || !Enum.IsDefined(eventKind))
        {
            return false;
        }

        cursor = new JobChangeCursor(unixMilliseconds, new JobId(guid), number, eventKind);
        return true;
    }

    /// <inheritdoc />
    public int CompareTo(JobChangeCursor other)
    {
        var order = UnixMilliseconds.CompareTo(other.UnixMilliseconds);
        order = order != 0 ? order : JobId.Value.CompareTo(other.JobId.Value);
        order = order != 0 ? order : Attempt.CompareTo(other.Attempt);
        return order != 0 ? order : Kind.CompareTo(other.Kind);
    }

    public static bool operator <(JobChangeCursor left, JobChangeCursor right) => left.CompareTo(right) < 0;

    public static bool operator >(JobChangeCursor left, JobChangeCursor right) => left.CompareTo(right) > 0;

    public static bool operator <=(JobChangeCursor left, JobChangeCursor right) => left.CompareTo(right) <= 0;

    public static bool operator >=(JobChangeCursor left, JobChangeCursor right) => left.CompareTo(right) >= 0;
}

/// <summary>Builds the changes of <see cref="IJobStorage.ReadChangesAsync"/> from what every provider already stores: no event table.</summary>
internal static class JobChanges
{
    /// <summary>The attempt metadata key that keeps the event a failed attempt's end made: <c>DeadLettered</c> or <c>RetryScheduled</c>.</summary>
    internal const string EndKey = "cronlyn.event";

    /// <summary>The attempt metadata key that keeps the next attempt's due time a <c>RetryScheduled</c> end announced, round-trip format.</summary>
    internal const string NextAttemptKey = "cronlyn.next_attempt_at";

    /// <summary>
    /// The changes of <paramref name="job"/> at or after <paramref name="since"/>: <c>Started</c> at each attempt's start; at its end
    /// <c>Succeeded</c>, <c>Cancelled</c>, <c>Skipped</c>, or for a failure <c>DeadLettered</c> (the last attempt of a dead-lettered job) or
    /// <c>RetryScheduled</c>, as stored with the attempt when it ended (<see cref="MetadataOf"/>); nothing for a released or throttled attempt; and <c>Cancelled</c>, <c>Skipped</c> or <c>Expired</c> when the job
    /// finished without an attempt ending. Exception messages are as stored: the reader redacts them.
    /// </summary>
    public static IEnumerable<JobEvent> Of(JobExecution job, IReadOnlyCollection<JobAttempt> attempts, DateTimeOffset since)
    {
        foreach (var attempt in attempts)
        {
            if (attempt.StartedAt >= since)
            {
                yield return JobEvents.From(job, JobEventKind.Started, attempt.StartedAt, attempt.Number);
            }

            if (attempt.FinishedAt is { } end && end >= since && EndOf(job, attempt) is { } kind)
            {
                yield return JobEvents.From(job, kind, end, attempt.Number) with
                {
                    Outcome = attempt.Outcome,
                    NextAttemptAt = kind == JobEventKind.RetryScheduled ? NextAttemptOf(job, attempt) : null,
                    ExceptionType = attempt.ExceptionType,
                    ExceptionMessage = attempt.ExceptionMessage,
                    ErrorCode = attempt.ErrorCode,
                };
            }
        }

        if (job.FinishedAt is { } finished && finished >= since
            && job.State switch { JobState.Cancelled => JobEventKind.Cancelled, JobState.Skipped => JobEventKind.Skipped, JobState.Expired => JobEventKind.Expired, _ => (JobEventKind?)null } is { } final
            && !attempts.Any(a => a.Number == job.Attempt && a.FinishedAt == finished && a.Outcome is AttemptOutcome.Cancelled or AttemptOutcome.Skipped))
        {
            yield return JobEvents.From(job, final, finished, job.Attempt);
        }
    }

    /// <summary>
    /// The attempt metadata to store with <paramref name="completion"/>: its <see cref="AttemptCompletion.AttemptMetadata"/> and, for a failure,
    /// the event its end makes and the next attempt's due time. Decided when the attempt ends, from the state the job moves to: the job's
    /// state later says nothing about this attempt once a replay sets it back to <see cref="JobState.Enqueued"/>.
    /// </summary>
    public static IReadOnlyDictionary<string, string>? MetadataOf(AttemptCompletion completion)
    {
        if (completion.Outcome is not (AttemptOutcome.Failed or AttemptOutcome.TimedOut))
        {
            return completion.AttemptMetadata;
        }

        var metadata = new Dictionary<string, string>(completion.AttemptMetadata ?? new Dictionary<string, string>(StringComparer.Ordinal), StringComparer.Ordinal)
        {
            [EndKey] = completion.NewState == JobState.DeadLettered ? nameof(JobEventKind.DeadLettered) : nameof(JobEventKind.RetryScheduled),
        };
        if (completion.NewState is JobState.Scheduled or JobState.Enqueued && completion.NextDueAt is { } next)
        {
            metadata[NextAttemptKey] = next.ToString("O", CultureInfo.InvariantCulture);
        }

        return metadata;
    }

    /// <summary>Sorts <paramref name="changes"/> in cursor order and keeps the first <paramref name="limit"/>.</summary>
    public static IReadOnlyList<JobEvent> Page(IEnumerable<JobEvent> changes, int limit) => [.. changes.OrderBy(JobChangeCursor.Of).Take(limit)];

    private static JobEventKind? EndOf(JobExecution job, JobAttempt attempt) => attempt.Outcome switch
    {
        AttemptOutcome.Succeeded => JobEventKind.Succeeded,
        AttemptOutcome.Cancelled => JobEventKind.Cancelled,
        AttemptOutcome.Skipped => JobEventKind.Skipped,
        AttemptOutcome.Failed or AttemptOutcome.TimedOut => attempt.Metadata.GetValueOrDefault(EndKey) is { } end
            ? (end == nameof(JobEventKind.DeadLettered) ? JobEventKind.DeadLettered : JobEventKind.RetryScheduled)
            : attempt.Number == job.Attempt && job.State == JobState.DeadLettered ? JobEventKind.DeadLettered : JobEventKind.RetryScheduled, // stored before 0.3
        _ => null, // released or throttled: it gives the job back, nothing ended for the caller
    };

    private static DateTimeOffset? NextAttemptOf(JobExecution job, JobAttempt attempt)
        => attempt.Metadata.GetValueOrDefault(NextAttemptKey) is { } next ? DateTimeOffset.Parse(next, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)
            // stored before 0.3: the job's due time, only while this attempt is the last
            : attempt.Number == job.Attempt && job.State is JobState.Scheduled or JobState.Enqueued ? job.DueAt : null;
}
