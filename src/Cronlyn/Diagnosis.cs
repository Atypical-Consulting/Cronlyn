using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Cronlyn;

/// <summary>The answer to "why didn't this job run?" (<see cref="IJobScheduler.DiagnoseAsync(string, CancellationToken)"/>).</summary>
/// <param name="JobName">The job diagnosed.</param>
/// <param name="JobId">The execution the findings are about: the one asked for, or the job's latest waiting (else latest) execution; null when it has none.</param>
/// <param name="Findings">Every reason found, the most blocking first; empty when nothing holds the job back.</param>
public sealed record JobDiagnosis(string JobName, JobId? JobId, IReadOnlyList<DiagnosisFinding> Findings);

/// <summary>One reason a job did not run, or does not run yet.</summary>
/// <param name="Check">Which check found it.</param>
/// <param name="Message">What was found, in a sentence, with the times and limits involved.</param>
public sealed record DiagnosisFinding(DiagnosisCheck Check, string Message);

/// <summary>The checks of a job diagnosis.</summary>
public enum DiagnosisCheck
{
    /// <summary>The recurring job is paused.</summary>
    Paused,

    /// <summary>The recurring job has ended: it reached its <see cref="RecurringSchedule.MaxOccurrences"/>, or its <see cref="RecurringSchedule.EndAt"/> has passed.</summary>
    Ended,
    /// <summary>The job's queue is paused.</summary>
    QueuePaused,
    /// <summary>The recurring job's last occurrence has no execution: it was missed while no node was up, and the misfire policy skipped it.</summary>
    Misfired,
    /// <summary>The last occurrence was skipped because the previous run was still running (overlap policy <c>Skip</c>).</summary>
    OverlapSkipped,
    /// <summary>The last occurrence fell on a time a skip calendar blocks (<c>SkipOn</c>); the message gives the reason.</summary>
    CalendarSkipped,

    /// <summary>The execution was moved out of a time a calendar blocks (<c>PostponeOn</c>); the message gives both due times and the reason.</summary>
    Postponed,
    /// <summary>No live node can run the job: none is alive, or none has the roles it requires or claims its queue.</summary>
    NoLiveNode,
    /// <summary>The job's <see cref="JobBuilder.MaxConcurrency"/> is reached.</summary>
    ConcurrencyLimit,
    /// <summary>The job's <see cref="JobBuilderExtensions.RateLimit{T}"/> is reached for the current window.</summary>
    RateLimit,
    /// <summary>An LLM limit held the job back: the model's tokens per minute, the provider's HTTP 429, or a batch window.</summary>
    LlmRateLimit,
    /// <summary>The queue's daily LLM cost limit held the job back.</summary>
    CostLimit,
    /// <summary>The execution used its whole LLM token budget and was dead-lettered.</summary>
    LlmBudget,
    /// <summary>The execution expired: it waited longer than its time-to-live.</summary>
    Expired,
    /// <summary>The execution, or the next occurrence, is not due yet.</summary>
    NotDueYet,
}

/// <summary>What needs attention in the scheduler (<see cref="IJobScheduler.GetHealthAsync"/>).</summary>
/// <param name="Status">
/// <see cref="HealthStatus.Unhealthy"/> when an item of kind <see cref="HealthItemKind.NoLiveNode"/> or a more serious one is found,
/// <see cref="HealthStatus.Degraded"/> for any other item, else <see cref="HealthStatus.Healthy"/>.
/// </param>
/// <param name="Items">Every item found, most serious first.</param>
public sealed record SchedulerHealth(HealthStatus Status, IReadOnlyList<HealthItem> Items);

/// <summary>One thing that needs attention.</summary>
/// <param name="Kind">What was found.</param>
/// <param name="Target">The job name, recurring job, queue or node it is about.</param>
/// <param name="Message">What was found, in a sentence.</param>
/// <param name="Count">How many: dead-lettered jobs, or waiting jobs no node can run; 1 otherwise.</param>
/// <param name="At">When it happened: the latest dead letter, the pause, the last heartbeat, the last success; null when unknown.</param>
public sealed record HealthItem(HealthItemKind Kind, string Target, string Message, int Count, DateTimeOffset? At);

/// <summary>The kinds of <see cref="HealthItem"/>, most serious first.</summary>
public enum HealthItemKind
{
    /// <summary>A job keeps failing (its alert rule is broken).</summary>
    Failing,
    /// <summary>A job runs longer than its alert rule allows.</summary>
    Slow,
    /// <summary>A job missed its deadline.</summary>
    MissedDeadline,
    /// <summary>A job has not succeeded within its <see cref="JobBuilderExtensions.RequireSuccessWithin{T}"/> window.</summary>
    NoRecentSuccess,
    /// <summary>Jobs wait that no live node can run: none is alive, or none has the roles or claims the queue they need.</summary>
    NoLiveNode,
    /// <summary>A job name has dead-lettered jobs.</summary>
    DeadLettered,
    /// <summary>A recurring job is paused.</summary>
    Paused,
    /// <summary>A queue is paused.</summary>
    QueuePaused,
    /// <summary>A node was marked dead in the last 24 hours.</summary>
    NodeDead,
}
