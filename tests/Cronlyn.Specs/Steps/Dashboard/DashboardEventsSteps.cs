using System.Globalization;
using Bunit;
using Cronlyn.Dashboard.Internal;
using Cronlyn.Dashboard.Internal.Pages;
using Cronlyn.Engine;
using Cronlyn.Storage;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Cronlyn.Specs.Steps.Dashboard;

/// <summary>
/// EVENTS work package, dashboard part (Dashboard.feature): tags and run reports on the execution page, the health and Alerts panels of
/// the home page. Also the run-report setup shared with MCPServer.feature.
/// </summary>
[Binding]
public sealed class DashboardEventsSteps(CronlynTestContext context, DashboardDriver dashboard)
{
    private readonly Dictionary<string, Uri> _channels = [];
    private FakeAlertEndpoints? _endpoints;

    // ---------------------------------------------------------------- tags and run report (shared with MCPServer.feature)

    /// <summary>A real run: the job sets its summary and metrics through <see cref="JobContext"/>, and succeeds.</summary>
    [Given(@"^an execution of ""([^""]+)"" tagged ""([^""]+)"" = ""([^""]+)"" whose attempt 1 reported the summary ""([^""]+)"" and the metrics ""([^""]+)"" = (\d+) and ""([^""]+)"" = (\d+)$")]
    public async Task GivenAnExecutionWithARunReport(
        string name, string key, string value, string summary, string metric, int metricValue, string otherMetric, int otherValue)
    {
        context.Runs.SetBehaviour(name, run =>
        {
            run.Context.Summary = summary;
            run.Context.SetMetric(metric, metricValue);
            run.Context.SetMetric(otherMetric, otherValue);
            return Task.CompletedTask;
        });
        var id = await context.EnqueueAsync(name, options: new EnqueueOptions { Tags = new Dictionary<string, string>(StringComparer.Ordinal) { [key] = value } });
        await context.WaitUntilIdleAsync();
        ((await context.JobStorage.GetJobAsync(id))?.State).ShouldBe(JobState.Succeeded);
    }

    [When(@"^an operator opens the execution$")]
    public Task WhenAnOperatorOpensTheExecution()
        => dashboard.RenderAsync<ExecutionSheet>((nameof(ExecutionSheet.Id), context.LastJobId!.Value.ToString()));

    [Then(@"^its page shows the tag ""([^""]+)""$")]
    public void ThenItsPageShowsTheTag(string tag)
        => dashboard.Page!.FindAll("a.tag[data-tag]").Select(a => a.TextContent.Trim()).ShouldBe([tag]);

    [Then(@"^attempt (\d+) shows the summary ""([^""]+)"" and the metrics ""([^""]+)"" and ""([^""]+)""$")]
    public void ThenAttemptShowsTheRunReport(int attempt, string summary, string metric, string otherMetric)
    {
        var row = dashboard.Page!.Find($"[data-run-report][data-attempt='{attempt}']");
        row.QuerySelector("[data-run-summary]").ShouldNotBeNull().TextContent.Trim().ShouldBe(summary);
        row.QuerySelectorAll("[data-metric]").Select(m => string.Join(' ', m.TextContent.Split(' ', StringSplitOptions.RemoveEmptyEntries)))
            .ShouldBe([metric, otherMetric], ignoreOrder: true);
    }

    // ---------------------------------------------------------------- health and Alerts panels

    /// <summary>
    /// The channels post to <see cref="FakeAlertEndpoints"/>. The dashboard users of this scenario get their permissions as roles named after
    /// them (<c>jobs:read</c>...), set here since the security must be configured before the nodes start.
    /// </summary>
    [Given(@"^a Slack channel ""([^""]+)"" and a webhook channel ""([^""]+)"" with fake webhooks$")]
    public void GivenASlackAndAWebhookChannel(string slack, string webhook)
    {
        _channels[slack] = new Uri($"https://hooks.slack.com/services/T000/B000/{slack}-secret");
        _channels[webhook] = new Uri($"https://alerts.example.com/hooks/{webhook}-secret");
        var endpoints = _endpoints = new FakeAlertEndpoints(context.Clock);
        context.ServiceConfiguration.Add(services => services.Replace(ServiceDescriptor.Singleton<AlertTransport>(endpoints)));
        context.CronlynConfiguration.Add(cronlyn => cronlyn.AddAlerts(alerts => alerts
            .AddSlack(slack, _channels[slack].ToString())
            .AddWebhook(webhook, _channels[webhook].ToString())));
        context.ConfigureSecurity(security =>
        {
            foreach (var permission in (CronlynPermissions[])[CronlynPermissions.JobsRead, CronlynPermissions.JobsWrite])
            {
                security.MapRole(CronlynAuthorization.Name(permission), permission);
            }
        });
    }

    [Given(@"^""([^""]+)"" has an open ""Failing"" incident sent to ""([^""]+)""$")]
    public async Task GivenAnOpenFailingIncident(string name, string channel)
    {
        context.RegisterJob(name, job =>
        {
            job.Retry = RetryPolicy.Exponential(1, TimeSpan.FromSeconds(1));
            job.AlertChannels = [channel];
        });
        context.Runs.Throw(name, () => new InvalidOperationException("The invoice service did not answer."));
        await context.EnqueueAsync(name);
        await context.RunPendingAsync();
        ((await context.FindLatestJobAsync(name))?.State).ShouldBe(JobState.DeadLettered);
        _endpoints!.To(_channels[channel]).Count.ShouldBe(1);
    }

    [When(@"^a user with ""([^""]+)"" opens the dashboard home page$")]
    public async Task WhenAUserOpensTheHomePage(string permissions)
    {
        await dashboard.BunitAsync();
        dashboard.Authorization!.SetRoles(permissions.Split(',', StringSplitOptions.TrimEntries));
        await dashboard.RenderAsync<Home>();
    }

    [Then(@"^the ""Needs attention"" panel lists the ""([^""]+)"" item ""([^""]+)"" with the time it started$")]
    public async Task ThenTheHealthPanelListsTheItem(string kind, string message)
    {
        var first = (await context.FindLatestJobAsync("sync-invoices")).ShouldNotBeNull();
        var item = dashboard.Page!.FindAll($"[data-health='{kind}']").ShouldHaveSingleItem();
        item.GetAttribute("data-target").ShouldBe("sync-invoices");
        item.GetAttribute("title").ShouldNotBeNull().ShouldStartWith(message, Case.Sensitive); // the health item's message, verbatim
        item.QuerySelector("time[datetime]").ShouldNotBeNull().GetAttribute("datetime")
            .ShouldBe(first.FinishedAt.ShouldNotBeNull().UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));
    }

    [Then(@"^the Alerts page lists the channels ""([^""]+)"" \((\w+)\) and ""([^""]+)"" \((\w+)\) without their URLs$")]
    public async Task ThenTheAlertsPageListsTheChannels(string first, string firstType, string second, string secondType)
    {
        var page = await dashboard.RenderAsync<AlertsPage>(); // as the user of the When step
        page.FindAll("[data-channel]").Select(c => (c.GetAttribute("data-channel"), c.QuerySelector("[data-channel-type]")?.TextContent.Trim()))
            .ShouldBe([(first, firstType), (second, secondType)]);
        foreach (var url in _channels.Values)
        {
            page.Markup.ShouldNotContain(url.Host, Case.Insensitive);
            page.Markup.ShouldNotContain(url.AbsolutePath, Case.Insensitive);
        }
    }

    [Then(@"^it shows no ""([^""]+)"" button$")]
    public void ThenItShowsNoButton(string label)
        => dashboard.Page!.FindAll("button").ShouldNotContain(b => b.TextContent.Trim().StartsWith(label, StringComparison.Ordinal));

    [When(@"^a user with ""([^""]+)"" clicks ""([^""]+)"" for ""([^""]+)""$")]
    public async Task WhenAUserClicksFor(string permissions, string label, string channel)
    {
        var page = await WhenAUserOpensTheAlertsPage(permissions);
        var button = page.Find($"[data-channel='{channel}'] button");
        button.TextContent.ShouldStartWith(label, Case.Sensitive);
        await button.ClickAsync(new MouseEventArgs());
        page.FindAll(".alert").ShouldBeEmpty();
        page.Find($"[data-channel='{channel}'] [role=status]").TextContent.Trim().ShouldBe("Sent");
    }

    [Then(@"^the ""([^""]+)"" webhook has received (\d+) test messages?$")]
    public void ThenTheWebhookHasReceivedTestMessages(string channel, int count)
    {
        var posts = _endpoints!.To(_channels[channel]);
        posts.Count.ShouldBe(count);
        posts.ShouldAllBe(p => p.Body.Contains("\"event\":\"test\"", StringComparison.Ordinal));
    }

    [Then(@"^the action is recorded in the audit log as ""([^""]+)"" with the target ""([^""]+)"" and the user's identity$")]
    public async Task ThenTheActionIsAuditedWithTheUsersIdentity(string action, string target)
    {
        var entry = (await context.JobStorage.QueryAuditAsync(new AuditQuery { Action = action, Limit = 10 })).Items.ShouldHaveSingleItem();
        (entry.Actor, entry.Source, entry.Target, entry.Succeeded).ShouldBe((DashboardDriver.Operator, "dashboard", target, true));
    }

    private async Task<IRenderedComponent<Bunit.Rendering.ContainerFragment>> WhenAUserOpensTheAlertsPage(string permissions)
    {
        await dashboard.BunitAsync();
        dashboard.Authorization!.SetRoles(permissions.Split(',', StringSplitOptions.TrimEntries));
        return await dashboard.RenderAsync<AlertsPage>();
    }
}
