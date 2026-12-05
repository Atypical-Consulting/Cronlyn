using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;

namespace Cronlyn.Specs.Steps.V2;

/// <summary>V2 work package: the @v2 scenario of MCPServer.feature (human approval for destructive actions).</summary>
[Binding]
public sealed class McpApprovalSteps(CronlynTestContext context, V2Scenario scenario, Dashboard.DashboardDriver dashboard)
{
    private const string Job = "nightly-report";

    [Given(@"^the security requires approval for the action ""([^""]+)""$")]
    public async Task GivenTheSecurityRequiresApprovalFor(CronlynAction action)
    {
        context.McpConfiguration.Add(s => s.RequireApproval(action));
        if (action == CronlynAction.Delete)
        {
            await context.EnqueueAsync(Job); // the job the agent will try to delete
            await context.WaitUntilIdleAsync();
        }
    }

    [Then(@"^no job is replayed$")]
    public async Task ThenNoJobIsReplayed()
    {
        var jobs = (await context.JobStorage.QueryJobsAsync(new Cronlyn.Storage.JobQuery { JobName = "sync-invoices", Limit = 500 })).Items;
        jobs.ShouldNotBeEmpty();
        jobs.ShouldAllBe(j => j.State == JobState.DeadLettered);
        (await context.JobStorage.QueryAuditAsync(new Cronlyn.Storage.AuditQuery { Action = "retry", Limit = 500 })).Items.ShouldBeEmpty();
    }

    [Then(@"^the job is not deleted$")]
    public async Task ThenTheJobIsNotDeleted()
        => (await context.JobStorage.GetJobAsync(context.LastJobId!.Value)).ShouldNotBeNull();

    [Then(@"^an approval request is created and shown in the dashboard$")]
    public async Task ThenAnApprovalRequestIsCreatedAndShownInTheDashboard()
    {
        var approval = (await scenario.Approvals.QueryAsync(ApprovalState.Pending)).Items.ShouldHaveSingleItem();
        (approval.Source, approval.RequestedBy, approval.Action, approval.Target).ShouldBe(("mcp", CronlynTestContext.McpAgentName, "delete_job", context.LastJobId!.Value.ToString()));
        approval.State.ShouldBe(ApprovalState.Pending);

        // Shown in the dashboard: its approval list page renders it.
        await dashboard.AssertApprovalListedAsync(approval.Id, $"approvals/{approval.Id}");
    }

    [Then(@"^the tool returns (?:the|an) approval request id$")]
    public async Task ThenTheToolReturnsTheApprovalRequestId()
    {
        var result = context.ResultAs<CallToolResult>();
        result.IsError.ShouldNotBe(true, string.Join("\n", result.Content.OfType<TextContentBlock>().Select(t => t.Text)));
        var id = JsonNode.Parse(result.StructuredContent!.Value.GetRawText())!["approvalRequestId"]!.GetValue<long>();
        await context.EnsureStartedAsync(); // the approvals are read through a node, over the storage the MCP host wrote them to
        id.ShouldBe((await scenario.Approvals.QueryAsync(ApprovalState.Pending)).Items.ShouldHaveSingleItem().Id);
    }
}
