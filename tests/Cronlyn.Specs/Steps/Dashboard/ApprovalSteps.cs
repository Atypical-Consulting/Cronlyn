using System.Globalization;
using Bunit;
using Cronlyn.Dashboard;
using Cronlyn.Dashboard.Internal.Pages;
using Cronlyn.Storage;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Specs.Steps.Dashboard;

/// <summary>DASH work package: the dashboard's approval list and approval page (v2), through bUnit.</summary>
[Binding]
public sealed class ApprovalSteps(CronlynTestContext context, DashboardDriver dashboard)
{
    private ApprovalRequest? _request;
    private string? _comment;

    [Given(@"^an approval request for ""([^""]+)"" on ""([^""]+)"" is pending$")]
    public async Task GivenAnApprovalRequestIsPending(string action, string target)
    {
        var approvals = (await dashboard.BunitAsync()).Services.GetRequiredService<ApprovalService>();
        _request = await approvals.RequestAsync(new NewApprovalRequest { Source = "mcp", RequestedBy = "agent@example.com", Action = action, Target = target });
    }

    /// <summary>Opens the request of the Given step, or else the only pending one (a workflow's).</summary>
    [When(@"^an approver opens it and clicks ""([^""]+)"" with the comment ""([^""]+)""$")]
    public async Task WhenAnApproverOpensItAndClicksWithTheComment(string button, string comment)
    {
        _request ??= (await (await dashboard.BunitAsync()).Services.GetRequiredService<ApprovalService>().QueryAsync(ApprovalState.Pending)).Items.ShouldHaveSingleItem();

        // The approval list links to the request's page.
        var list = await dashboard.RenderAsync<ApprovalsPage>();
        list.Find($"tr[data-approval-id='{_request.Id}'] a").GetAttribute("href").ShouldBe($"approvals/{_request.Id}");

        // Without the approver role the page offers no decision.
        var page = await dashboard.RenderAsync<ApprovalPage>((nameof(ApprovalPage.Id), _request.Id.ToString(CultureInfo.InvariantCulture)));
        page.FindAll("button").ShouldNotContain(b => b.TextContent.Trim() == button);

        dashboard.Authorization!.SetRoles(ApprovalService.DefaultApproverRole);
        page = await dashboard.RenderAsync<ApprovalPage>((nameof(ApprovalPage.Id), _request.Id.ToString(CultureInfo.InvariantCulture)));
        page.Find("textarea").Change(_comment = comment);
        await page.FindAll("button").Single(b => b.TextContent.Trim() == button).ClickAsync(new MouseEventArgs());
        page.FindAll(".alert").ShouldBeEmpty();
    }

    [Then(@"^the request is (approved|rejected) with the approver's identity and the comment$")]
    public async Task ThenTheRequestIsDecidedWithTheApproversIdentityAndTheComment(string decision)
    {
        var services = (await dashboard.BunitAsync()).Services;
        var request = await services.GetRequiredService<ApprovalService>().GetAsync(_request!.Id);
        var state = decision == "approved" ? ApprovalState.Approved : ApprovalState.Rejected;
        (request!.State, request.DecidedBy, request.Comment).ShouldBe((state, DashboardDriver.Operator, _comment));

        var audit = await services.GetRequiredService<IJobStorage>().QueryAuditAsync(new AuditQuery());
        var action = decision == "approved" ? "approve" : "reject";
        audit.Items.ShouldContain(entry => entry.Action == action && entry.Actor == DashboardDriver.Operator && entry.Source == DashboardActions.Source);

        // A workflow waiting on the request resumes with the decision.
        await context.WaitUntilIdleAsync();
    }
}
