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
    /// <summary>The job's queue is paused.</summary>
    QueuePaused,
    /// <summary>The recurring job's last occurrence has no execution: it was missed while no node was up, and the misfire policy skipped it.</summary>
    Misfired,
    /// <summary>The last occurrence was skipped because the previous run was still running (overlap policy <c>Skip</c>).</summary>
    OverlapSkipped,
    /// <summary>The last occurrence fell on a date the job skips (<see cref="JobBuilderExtensions.SkipOn{T}(T, DateOnly[])"/>).</summary>
    Holiday,
    /// <summary>No live node can run the job: none is alive, or none has the roles it requires.</summary>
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
