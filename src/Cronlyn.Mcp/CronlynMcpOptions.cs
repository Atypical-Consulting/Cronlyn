namespace Cronlyn.Mcp;

/// <summary>Configures the MCP server inside <c>cronlyn.AddMcp(mcp => ...)</c>. Any authenticated caller has <c>jobs:read</c>.</summary>
public sealed class CronlynMcpOptions
{
    private readonly HashSet<string> _exposedJobs = [];

    /// <summary>The job types <c>schedule_job</c> accepts. Agents can still read every job.</summary>
    internal IReadOnlyCollection<string> ExposedJobs => _exposedJobs;

    internal string? WritePolicy { get; private set; }

    internal string? DeletePolicy { get; private set; }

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

public static class McpPermissions
{
    public const string Read = "jobs:read";
    public const string Write = "jobs:write";
    public const string Delete = "jobs:delete";
}

public static class McpToolNames
{
    public const string ListJobs = "list_jobs";
    public const string GetJob = "get_job";
    public const string GetExecutionLogs = "get_execution_logs";
    public const string ExplainFailure = "explain_failure";
    public const string ScheduleJob = "schedule_job";
    public const string RetryJob = "retry_job";
    public const string RetryJobs = "retry_jobs";
    public const string PauseJob = "pause_job";
    public const string DeleteJob = "delete_job";
    public const string ListApprovals = "list_approvals";
}
