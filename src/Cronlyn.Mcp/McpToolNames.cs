namespace Cronlyn.Mcp;

/// <summary>The names of the MCP server's tools.</summary>
public static class McpToolNames
{
    /// <summary>Lists jobs, newest first, a page at a time (<c>jobs:read</c>).</summary>
    public const string ListJobs = "list_jobs";
    /// <summary>One job in full: state, attempts, schedule, result (<c>jobs:read</c>).</summary>
    public const string GetJob = "get_job";
    /// <summary>The log lines of a job, oldest first, a page at a time, secrets redacted (<c>jobs:read</c>).</summary>
    public const string GetExecutionLogs = "get_execution_logs";
    /// <summary>A short explanation of why a job failed (<c>jobs:read</c>).</summary>
    public const string ExplainFailure = "explain_failure";
    /// <summary>Why a job, or one execution, has not run or does not run yet (<c>jobs:read</c>).</summary>
    public const string DiagnoseJob = "diagnose_job";
    /// <summary>Enqueues, delays or schedules an exposed job type (<c>jobs:write</c>).</summary>
    public const string ScheduleJob = "schedule_job";
    /// <summary>Replays a dead-lettered job (<c>jobs:write</c>).</summary>
    public const string RetryJob = "retry_job";
    /// <summary>Replays the dead-lettered jobs that match a filter, a page at a time (<c>jobs:write</c>).</summary>
    public const string RetryJobs = "retry_jobs";
    /// <summary>Pauses or resumes a recurring job (<c>jobs:write</c>).</summary>
    public const string PauseJob = "pause_job";
    /// <summary>Creates one execution per missed occurrence of a recurring job over a past range, with a dry run (<c>jobs:write</c>).</summary>
    public const string BackfillJob = "backfill_job";
    /// <summary>Pauses or resumes a whole queue (<c>jobs:write</c>).</summary>
    public const string PauseQueue = "pause_queue";
    /// <summary>Deletes a job (<c>jobs:delete</c>).</summary>
    public const string DeleteJob = "delete_job";
    /// <summary>Approval requests waiting for a human (<c>jobs:read</c>).</summary>
    public const string ListApprovals = "list_approvals";
}
