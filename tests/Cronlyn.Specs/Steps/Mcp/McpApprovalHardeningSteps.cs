using System.Net;
using System.Security.Claims;
using Cronlyn.Mcp;
using Cronlyn.Storage;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;

namespace Cronlyn.Specs.Steps.Mcp;

/// <summary>
/// MCPServer.feature: an approval is good for one call, by the agent that asked for it, with the arguments it was asked for; the agent never
/// approves its own request; GET on the endpoint answers 405.
/// </summary>
[Binding]
public sealed class McpApprovalHardeningSteps(CronlynTestContext context)
{
    private string? _job;
    private long _approvalId;

    private ApprovalService Approvals => ActivatorUtilities.CreateInstance<ApprovalService>(context.FirstNode.Services);

    [Given(@"^a user approved the agent's call to ""([^""]+)"" for the recurring job ""([^""]+)""$")]
    public async Task GivenAUserApprovedTheAgentsCall(string tool, string name)
    {
        await WhenTheAgentCallsForTheRecurringJob(tool, name);
        var approver = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "lead"), new Claim(ClaimTypes.Role, ApprovalService.DefaultApproverRole)], "test"));
        (await Approvals.ApproveAsync(_approvalId, approver)).State.ShouldBe(ApprovalState.Approved);
    }

    [When(@"^the agent calls ""([^""]+)"" for the recurring job ""([^""]+)""$")]
    public async Task WhenTheAgentCallsForTheRecurringJob(string tool, string name)
    {
        _job = name;
        await context.EnsureStartedAsync();
        await context.JobStorage.SeedRecurringJobAsync(new RecurringJobSeed { Name = name, Cron = "0 3 * * *", Now = context.Clock.GetUtcNow() });
        var requested = await context.CallMcpToolAsync(tool, new Dictionary<string, object?> { ["name"] = name });
        requested.IsError.ShouldNotBe(true);
        _approvalId = requested.StructuredContent!.Value.GetProperty("approvalRequestId").GetInt64();
    }

    [When(@"^the agent repeats the call with the approval request id$")]
    public async Task WhenTheAgentRepeatsTheCall()
        => context.LastResult = await context.CallMcpToolAsync(McpToolNames.PauseJob, Redeem());

    [When(@"^another agent with the permission ""jobs:write"" repeats the call with the approval request id$")]
    public async Task WhenAnotherAgentRepeatsTheCall()
    {
        context.AgentPermissions.ShouldContain("jobs:write"); // the other agent has the test agent's permissions
        await using var other = await context.CreateMcpClientAsync(CronlynTestContext.OtherAgentToken);
        context.LastResult = await other.CallToolAsync(McpToolNames.PauseJob, Redeem());
    }

    [When(@"^the agent calls ""pause_job"" for ""([^""]+)"" with resume=true and the approval request id$")]
    public async Task WhenTheAgentRedeemsForAResume(string name)
        => context.LastResult = await context.CallMcpToolAsync(McpToolNames.PauseJob, new Dictionary<string, object?>(Redeem()) { ["resume"] = true });

    [Then(@"^""([^""]+)"" is paused$")]
    public async Task ThenIsPaused(string name)
    {
        context.ResultAs<CallToolResult>().IsError.ShouldNotBe(true);
        (await context.JobStorage.GetRecurringJobAsync(name))!.IsPaused.ShouldBeTrue();
    }

    [Then(@"^""([^""]+)"" is not paused$")]
    public async Task ThenIsNotPaused(string name) => (await context.JobStorage.GetRecurringJobAsync(name))!.IsPaused.ShouldBeFalse();

    // ---------------------------------------------------------------- four-eyes

    [Given(@"^the agent's identity may also decide approvals$")]
    public void GivenTheAgentsIdentityMayDecideApprovals()
        => context.ConfigureSecurity(s => s.MapClaim(ClaimTypes.Name, CronlynTestContext.McpAgentName, CronlynPermissions.ApprovalsDecide));

    [When(@"^the agent's identity approves the request with ApprovalService$")]
    public async Task WhenTheAgentsIdentityApproves()
    {
        var agent = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, CronlynTestContext.McpAgentName)], "test"));
        context.LastException = await Should.ThrowAsync<CronlynException>(() => Approvals.ApproveAsync(_approvalId, agent));
    }

    [Then(@"^the approval request is still pending$")]
    public async Task ThenTheApprovalRequestIsStillPending()
    {
        (await Approvals.GetAsync(_approvalId))!.State.ShouldBe(ApprovalState.Pending);
        (await context.JobStorage.GetRecurringJobAsync(_job!))!.IsPaused.ShouldBeFalse();
    }

    // ---------------------------------------------------------------- GET

    [When(@"^an authenticated client sends GET ""([^""]+)""$")]
    public async Task WhenAnAuthenticatedClientSendsGet(string path)
    {
        using var http = await context.CreateMcpHttpClientAsync();
        context.LastResult = await http.GetAsync(path);
    }

    [Then(@"^the response allows only POST$")]
    public void ThenTheResponseAllowsOnlyPost()
        => context.ResultAs<HttpResponseMessage>().Content.Headers.Allow.ShouldBe(["POST"]);

    private Dictionary<string, object?> Redeem() => new() { ["name"] = _job, ["approvalRequestId"] = _approvalId };
}
