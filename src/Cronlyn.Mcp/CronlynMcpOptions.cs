namespace Cronlyn.Mcp;

/// <summary>
/// Configures the MCP server inside <c>cronlyn.AddMcp(mcp => ...)</c>. Who may call which tool comes from <c>cronlyn.Security(...)</c>;
/// without it, any authenticated caller has <c>jobs:read</c> only.
/// </summary>
public sealed class CronlynMcpOptions
{
    private readonly HashSet<string> _exposedJobs = [];

    /// <summary>The job types <c>schedule_job</c> accepts. Agents can still read every job.</summary>
    internal IReadOnlyCollection<string> ExposedJobs => _exposedJobs;

    public CronlynMcpOptions ExposeJobs(params string[] jobNames)
    {
        _exposedJobs.UnionWith(jobNames);
        return this;
    }

    private readonly HashSet<string> _approvalRequiredTools = [];

    /// <summary>The tools whose calls need a human approval first (v2).</summary>
    internal IReadOnlyCollection<string> ApprovalRequiredTools => _approvalRequiredTools;

    /// <summary>
    /// An agent's call to one of <paramref name="tools"/> changes nothing: it creates an approval request, shown in the dashboard, and returns
    /// its id. Once a user with <c>approvals:decide</c> approves it, the agent calls the tool again with <c>approvalRequestId</c>.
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
