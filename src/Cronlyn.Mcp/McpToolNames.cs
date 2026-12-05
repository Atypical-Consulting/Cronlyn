using Cronlyn.Remote;

namespace Cronlyn.Mcp;

/// <summary>The names of the MCP server's tools, which are also the HTTP API's operation ids and the audit log's actions.</summary>
public static class McpToolNames
{
    /// <summary>Lists jobs, newest first, a page at a time, with filters (<c>jobs:read</c>).</summary>
    public const string ListJobs = OperationIds.ListJobs;
    /// <summary>One job in full: state, attempts, schedule, result; can wait for it to finish (<c>jobs:read</c>).</summary>
    public const string GetJob = OperationIds.GetJob;
    /// <summary>The log lines of a job, oldest first, a page at a time, secrets redacted (<c>jobs:read</c>).</summary>
    public const string GetExecutionLogs = OperationIds.GetExecutionLogs;
    /// <summary>A short explanation of why a job failed (<c>jobs:read</c>).</summary>
    public const string ExplainFailure = OperationIds.ExplainFailure;
    /// <summary>Why a job, or one execution, has not run or does not run yet (<c>jobs:read</c>).</summary>
    public const string DiagnoseJob = OperationIds.DiagnoseJob;
    /// <summary>The registered job types, their payload's JSON schema and their recurring schedules (<c>jobs:read</c>).</summary>
    public const string ListJobTypes = OperationIds.ListJobTypes;
    /// <summary>The queues, how many jobs wait in each and their pauses (<c>jobs:read</c>).</summary>
    public const string ListQueues = OperationIds.ListQueues;
    /// <summary>The nodes, their roles, queues and running jobs (<c>jobs:read</c>).</summary>
    public const string ListNodes = OperationIds.ListNodes;
    /// <summary>What needs attention, most serious first, and an overall status (<c>jobs:read</c>).</summary>
    public const string GetHealth = OperationIds.GetHealth;
    /// <summary>Enqueues, delays or schedules an exposed job type (<c>jobs:write</c>).</summary>
    public const string ScheduleJob = OperationIds.ScheduleJob;
    /// <summary>Moves a job that has not started and/or replaces its payload (<c>jobs:write</c>).</summary>
    public const string UpdateJob = OperationIds.UpdateJob;
    /// <summary>Runs a recurring job now (<c>jobs:write</c>).</summary>
    public const string TriggerJob = OperationIds.TriggerJob;
    /// <summary>Replays a dead-lettered job (<c>jobs:write</c>).</summary>
    public const string RetryJob = OperationIds.RetryJob;
    /// <summary>Replays the dead-lettered jobs that match a filter, a page at a time (<c>jobs:write</c>).</summary>
    public const string RetryJobs = OperationIds.RetryJobs;
    /// <summary>Cancels a job (<c>jobs:write</c>).</summary>
    public const string CancelJob = OperationIds.CancelJob;
    /// <summary>Cancels the waiting and running jobs that match a filter, a page at a time (<c>jobs:write</c>).</summary>
    public const string CancelJobs = OperationIds.CancelJobs;
    /// <summary>Pauses, with a reason, or resumes a recurring job (<c>jobs:write</c>).</summary>
    public const string PauseJob = OperationIds.PauseJob;
    /// <summary>Creates one execution per missed occurrence of a recurring job over a past range, with a dry run (<c>jobs:write</c>).</summary>
    public const string BackfillJob = OperationIds.BackfillJob;
    /// <summary>Pauses, with a reason, or resumes a whole queue (<c>jobs:write</c>).</summary>
    public const string PauseQueue = OperationIds.PauseQueue;
    /// <summary>Deletes a job (<c>jobs:delete</c>).</summary>
    public const string DeleteJob = OperationIds.DeleteJob;
    /// <summary>Approval requests waiting for a human (<c>jobs:read</c>).</summary>
    public const string ListApprovals = OperationIds.ListApprovals;
    /// <summary>The recurring jobs, of one job type or all, with their schedule, source, next due time and pause (<c>jobs:read</c>).</summary>
    public const string ListRecurringJobs = OperationIds.ListRecurringJobs;
    /// <summary>Removes a recurring job added at runtime, with a dry run (<c>jobs:write</c>, the action <c>Unschedule</c>).</summary>
    public const string RemoveRecurringJob = OperationIds.RemoveRecurringJob;
}
