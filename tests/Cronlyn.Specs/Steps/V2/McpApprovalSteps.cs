using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;

namespace Cronlyn.Specs.Steps.V2;

/// <summary>V2 work package: the @v2 scenario of MCPServer.feature (human approval for destructive actions).</summary>
[Binding]
public sealed class McpApprovalSteps(CronlynTestContext context, V2Scenario scenario, Dashboard.DashboardDriver dashboard)
{
    private const string Job = "nightly-report";

    [Given(@"^the policy requires approval for ""([^""]+)""$")]
    public async Task GivenThePolicyRequiresApprovalFor(string tool)
    {
        context.McpConfiguration.Add(mcp => mcp.RequireApproval(tool));
        await context.EnqueueAsync(Job); // the job the agent will try to delete
        await context.WaitUntilIdleAsync();
    }

    [Then(@"^the job is not deleted$")]
    public async Task ThenTheJobIsNotDeleted()
        => Assert.NotNull(await context.JobStorage.GetJobAsync(context.LastJobId!.Value));

    [Then(@"^an approval request is created and shown in the dashboard$")]
    public async Task ThenAnApprovalRequestIsCreatedAndShownInTheDashboard()
    {
        var approval = Assert.Single(await scenario.Approvals.ListAsync());
        Assert.Equal(("mcp", CronlynTestContext.McpAgentName, "delete_job", context.LastJobId!.Value.ToString()),
            (approval.Source, approval.RequestedBy, approval.Action, approval.Target));
        Assert.Equal(ApprovalState.Pending, approval.State);

        // Shown in the dashboard: its approval list page renders it.
        await dashboard.AssertApprovalListedAsync(approval.Id, approval.Link);
    }

    [Then(@"^the tool returns the approval request id$")]
    public async Task ThenTheToolReturnsTheApprovalRequestId()
    {
        var result = context.ResultAs<CallToolResult>();
        Assert.True(result.IsError is not true, string.Join("\n", result.Content.OfType<TextContentBlock>().Select(t => t.Text)));
        var id = JsonNode.Parse(result.StructuredContent!.Value.GetRawText())!["approvalRequestId"]!.GetValue<long>();
        Assert.Equal(Assert.Single(await scenario.Approvals.ListAsync()).Id, id);
    }
}
