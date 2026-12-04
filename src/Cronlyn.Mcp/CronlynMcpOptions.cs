namespace Cronlyn.Mcp;

/// <summary>Configures the MCP server inside <c>cronlyn.AddMcp(mcp => ...)</c>. Any authenticated caller has <c>jobs:read</c>.</summary>
public sealed class CronlynMcpOptions
{
    private readonly HashSet<string> _exposedJobs = [];

    /// <summary>The job types <c>schedule_job</c> accepts. Agents can still read every job.</summary>
    public IReadOnlyCollection<string> ExposedJobs => _exposedJobs;

    public string? WritePolicy { get; private set; }

    public string? DeletePolicy { get; private set; }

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
    public const string PauseJob = "pause_job";
    public const string DeleteJob = "delete_job";
}
