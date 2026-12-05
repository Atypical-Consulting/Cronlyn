namespace Cronlyn.Mcp;

/// <summary>
/// Configures the MCP server inside <c>cronlyn.AddMcp(mcp => ...)</c>. Who may call which tool comes from <c>cronlyn.Security(...)</c>;
/// without it, any authenticated caller has <c>jobs:read</c> only.
/// </summary>
public sealed class CronlynMcpOptions
{
    private readonly HashSet<string> _exposedJobs = [with(StringComparer.Ordinal)];

    /// <summary>The job types <c>schedule_job</c> accepts. Agents can still read every job.</summary>
    internal IReadOnlyCollection<string> ExposedJobs => _exposedJobs;

    /// <summary>Adds job types (by name) that <c>schedule_job</c> accepts; any other is refused with <c>CRN-MCP-JOB-NOT-EXPOSED</c>.</summary>
    public CronlynMcpOptions ExposeJobs(params string[] jobNames)
    {
        _exposedJobs.UnionWith(jobNames);
        return this;
    }

    /// <summary>
    /// At most this many changes per caller per minute (fixed windows aligned on the UTC clock, counted across all nodes): every call to a tool
    /// that changes something, dry runs excepted. A call over the limit changes nothing and is refused with <c>CRN-MCP-RATE-LIMITED</c>.
    /// Null, the default: no limit.
    /// </summary>
    public int? MaxChangesPerMinute { get; set; }

    private readonly HashSet<string> _approvalRequiredTools = [with(StringComparer.Ordinal)];

    /// <summary>The tools whose calls need a human approval first.</summary>
    internal IReadOnlyCollection<string> ApprovalRequiredTools => _approvalRequiredTools;

    /// <summary>
    /// An agent's call to one of <paramref name="tools"/> changes nothing: it creates an approval request, shown in the dashboard, and returns
    /// its id. Once a user with <c>approvals:decide</c> approves it, the agent calls the tool again with <c>approvalRequestId</c>.
    /// Accepts every tool that changes something: <c>schedule_job</c>, <c>retry_job</c>, <c>retry_jobs</c>, <c>pause_job</c>,
    /// <c>pause_queue</c>, <c>backfill_job</c> and <c>delete_job</c>.
    /// </summary>
    public CronlynMcpOptions RequireApproval(params string[] tools)
    {
        foreach (var tool in tools)
        {
            if (tool is not (McpToolNames.ScheduleJob or McpToolNames.RetryJob or McpToolNames.RetryJobs or McpToolNames.PauseJob
                or McpToolNames.PauseQueue or McpToolNames.BackfillJob or McpToolNames.DeleteJob))
            {
                throw new ArgumentException($"Only a tool that changes something can require approval, not '{tool}'.", nameof(tools));
            }
        }

        _approvalRequiredTools.UnionWith(tools);
        return this;
    }
}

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
