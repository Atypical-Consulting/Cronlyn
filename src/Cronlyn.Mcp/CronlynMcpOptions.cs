namespace Cronlyn.Mcp;

/// <summary>Configures the MCP server inside <c>cronlyn.AddMcp(mcp => ...)</c>. Any authenticated caller has <c>jobs:read</c>.</summary>
public sealed class CronlynMcpOptions
{
    private readonly HashSet<string> _exposedJobs = [];

    /// <summary>The job types <c>schedule_job</c> accepts. Agents can still read every job.</summary>
    internal IReadOnlyCollection<string> ExposedJobs => _exposedJobs;

    internal string? WritePolicy { get; private set; }

    internal string? DeletePolicy { get; private set; }

    /// <summary>Adds job types (by name) that <c>schedule_job</c> accepts; any other is refused with <c>CRN-MCP-JOB-NOT-EXPOSED</c>.</summary>
    public CronlynMcpOptions ExposeJobs(params string[] jobNames)
    {
        _exposedJobs.UnionWith(jobNames);
        return this;
    }

    /// <summary>Callers who meet <paramref name="policy"/> get <c>jobs:write</c>.</summary>
    public CronlynMcpOptions GrantWrite(string policy)
    {
        WritePolicy = policy;
        return this;
    }

    /// <summary>Callers who meet <paramref name="policy"/> get <c>jobs:delete</c>.</summary>
    public CronlynMcpOptions GrantDelete(string policy)
    {
        DeletePolicy = policy;
        return this;
    }

    private readonly HashSet<string> _approvalRequiredTools = [];

    /// <summary>The tools whose calls need a human approval first (v2).</summary>
    internal IReadOnlyCollection<string> ApprovalRequiredTools => _approvalRequiredTools;

    /// <summary>The role a user needs to decide the approval requests of agents. <c>CronlynApprover</c> by default.</summary>
    public string ApproverRole { get; set; } = ApprovalService.DefaultApproverRole;

    /// <summary>
    /// An agent's call to one of <paramref name="tools"/> changes nothing: it creates an approval request, shown in the dashboard, and returns
    /// its id. Once a user in <see cref="ApproverRole"/> approves it, the agent calls the tool again with <c>approvalRequestId</c>.
    /// Accepts <c>retry_job</c>, <c>pause_job</c> and <c>delete_job</c>.
    /// </summary>
    public CronlynMcpOptions RequireApproval(params string[] tools)
    {
        foreach (var tool in tools)
        {
            if (tool is not (McpToolNames.RetryJob or McpToolNames.PauseJob or McpToolNames.DeleteJob))
            {
                throw new ArgumentException($"Only retry_job, pause_job and delete_job can require approval, not '{tool}'.", nameof(tools));
            }
        }

        _approvalRequiredTools.UnionWith(tools);
        return this;
    }
}

/// <summary>The permissions of MCP callers, each required by some tools.</summary>
public static class McpPermissions
{
    /// <summary>Read jobs, logs, failure explanations and approval requests. Any authenticated caller has it.</summary>
    public const string Read = "jobs:read";

    /// <summary>Schedule, retry, pause and resume jobs. Granted with <see cref="CronlynMcpOptions.GrantWrite"/>.</summary>
    public const string Write = "jobs:write";

    /// <summary>Delete jobs. Granted with <see cref="CronlynMcpOptions.GrantDelete"/>.</summary>
    public const string Delete = "jobs:delete";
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
    /// <summary>Enqueues, delays or schedules an exposed job type (<c>jobs:write</c>).</summary>
    public const string ScheduleJob = "schedule_job";
    /// <summary>Replays a dead-lettered job (<c>jobs:write</c>).</summary>
    public const string RetryJob = "retry_job";
    /// <summary>Replays the dead-lettered jobs that match a filter, a page at a time (<c>jobs:write</c>).</summary>
    public const string RetryJobs = "retry_jobs";
    /// <summary>Pauses or resumes a recurring job (<c>jobs:write</c>).</summary>
    public const string PauseJob = "pause_job";
    /// <summary>Deletes a job (<c>jobs:delete</c>).</summary>
    public const string DeleteJob = "delete_job";
    /// <summary>Approval requests waiting for a human (<c>jobs:read</c>, v2).</summary>
    public const string ListApprovals = "list_approvals";
}
