using Bunit;
using Cronlyn.Dashboard;
using Cronlyn.Dashboard.Components.Pages;
using Cronlyn.Storage;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Specs.Steps.Dashboard;

/// <summary>DASH work package: the dashboard's approval list and approval page (v2), through bUnit.</summary>
[Binding]
public sealed class ApprovalSteps(DashboardDriver dashboard)
{
    private ApprovalRequest? _request;
    private string? _comment;

    [Given(@"^an approval request for ""([^""]+)"" on ""([^""]+)"" is pending$")]
    public async Task GivenAnApprovalRequestIsPending(string action, string target)
    {
        var approvals = (await dashboard.BunitAsync()).Services.GetRequiredService<ApprovalService>();
        _request = await approvals.RequestAsync(new NewApprovalRequest { Source = "mcp", RequestedBy = "agent@example.com", Action = action, Target = target });
    }

    [When(@"^an approver opens it and clicks ""([^""]+)"" with the comment ""([^""]+)""$")]
    public async Task WhenAnApproverOpensItAndClicksWithTheComment(string button, string comment)
    {
        // The approval list links to the request's page.
        var list = await dashboard.RenderAsync<ApprovalsPage>();
        Assert.Equal(_request!.Link, list.Find($"tr[data-approval-id='{_request.Id}'] a").GetAttribute("href"));

        // Without the approver role the page offers no decision.
        var page = await dashboard.RenderAsync<ApprovalPage>((nameof(ApprovalPage.Id), _request.Id.ToString()));
        Assert.DoesNotContain(page.FindAll("button"), b => b.TextContent.Trim() == button);

        dashboard.Authorization!.SetRoles(ApprovalService.DefaultApproverRole);
        page = await dashboard.RenderAsync<ApprovalPage>((nameof(ApprovalPage.Id), _request.Id.ToString()));
        page.Find("textarea").Change(_comment = comment);
        await page.FindAll("button").Single(b => b.TextContent.Trim() == button).ClickAsync(new MouseEventArgs());
        Assert.Empty(page.FindAll(".alert"));
    }

    [Then(@"^the request is approved with the approver's identity and the comment$")]
    public async Task ThenTheRequestIsApprovedWithTheApproversIdentityAndTheComment()
    {
        var services = (await dashboard.BunitAsync()).Services;
        var request = await services.GetRequiredService<ApprovalService>().GetAsync(_request!.Id);
        Assert.Equal((ApprovalState.Approved, DashboardDriver.Operator, _comment), (request!.State, request.DecidedBy, request.Comment));

        var audit = await services.GetRequiredService<IJobStorage>().QueryAuditAsync(new AuditQuery());
        Assert.Contains(audit.Items, entry => entry.Action == "approve" && entry.Actor == DashboardDriver.Operator && entry.Source == DashboardActions.Source);
    }
}
