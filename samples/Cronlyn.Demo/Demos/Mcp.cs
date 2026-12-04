using Cronlyn.Mcp;

namespace Cronlyn.Demo.Demos;

// Shows: the MCP server (Cronlyn.Mcp) at /cronlyn/mcp. Agents authenticate with the demo's dev-only bearer token (printed at startup,
// Demo:Mcp:Token), which carries the roles operator (jobs:write) and admin (jobs:delete). They can read every job, schedule the exposed
// job types, retry, pause, and delete, where delete_job needs a human approval first: the agent's call creates an approval request,
// shown in the dashboard. See README.md to connect MCP Inspector or Claude Code.
// Visible: the tools in your MCP client; agent approval requests in /cronlyn/approvals.

public sealed class McpDemo : IDemo
{
    public DemoInfo Info { get; } = new(
        "MCP server for agents",
        "/cronlyn/mcp with list_jobs, get_job, get_execution_logs, explain_failure, schedule_job, retry_job, pause_job, delete_job and list_approvals. Exposed job types: send-reminder, generate-report, sync-invoices, heartbeat. delete_job requires a human approval.",
        "Your MCP client (MCP Inspector, Claude Code): token printed in the console. Agent approval requests appear in Approvals.");

    public void Register(CronlynBuilder cronlyn) => cronlyn.AddMcp(mcp =>
    {
        mcp.ExposeJobs("send-reminder", "generate-report", "sync-invoices", "heartbeat");
        mcp.GrantWrite(policy: "CronlynOperator");
        mcp.GrantDelete(policy: "CronlynAdmin");
        mcp.RequireApproval(McpToolNames.DeleteJob);
    });

    public void Map(WebApplication app) => app.MapCronlynMcp(); // /cronlyn/mcp
}
