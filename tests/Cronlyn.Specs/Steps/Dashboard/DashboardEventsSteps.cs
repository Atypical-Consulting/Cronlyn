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
/// EVENTS work package, dashboard part (Dashboard.feature): tags and run reports on the execution page, the Needs attention panel of
/// the home page and the Alerts page. Also the run-report setup shared with MCPServer.feature.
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
    public void GivenASlackAndAWebhookChannel(string slack, string webhook) => AddChannels((AlertChannelType.Slack, slack), (AlertChannelType.Webhook, webhook));

    [Given(@"^the alert channels Slack ""([^""]+)"", Teams ""([^""]+)"" and webhook ""([^""]+)"", with fake webhooks$")]
    public void GivenTheAlertChannels(string slack, string teams, string webhook)
        => AddChannels((AlertChannelType.Slack, slack), (AlertChannelType.Teams, teams), (AlertChannelType.Webhook, webhook));

    [Given(@"^the default alert channel is ""([^""]+)""$")]
    public void GivenTheDefaultAlertChannelIs(string channel) => context.CronlynConfiguration.Add(cronlyn => cronlyn.AddAlerts(alerts => alerts.DefaultChannels = [channel]));

    [Given(@"^""([^""]+)"" and ""([^""]+)"" send their alerts to ""([^""]+)""$")]
    public void GivenTheJobsSendTheirAlertsTo(string first, string second, string channel)
    {
        context.RegisterJob(first, job => job.AlertChannels = [channel]);
        context.RegisterJob(second, job => job.AlertChannels = [channel]);
    }

    [Given(@"^the ""([^""]+)"" fake webhook answers HTTP (\d+)$")]
    public void GivenTheFakeWebhookAnswers(string channel, int status)
        => _endpoints!.Answer[_channels[channel]] = _ => new HttpResponseMessage((System.Net.HttpStatusCode)status);

    /// <summary>Each channel posts to <see cref="FakeAlertEndpoints"/> at a URL whose host and path the pages must never show.</summary>
    private void AddChannels(params (AlertChannelType Type, string Name)[] channels)
    {
        foreach (var (type, name) in channels)
        {
            _channels[name] = type switch
            {
                AlertChannelType.Slack => new Uri($"https://hooks.slack.com/services/T000/B000/{name}-secret"),
                AlertChannelType.Teams => new Uri($"https://contoso.webhook.office.com/webhookb2/{name}-secret"),
                _ => new Uri($"https://alerts.example.com/hooks/{name}-secret"),
            };
        }

        var endpoints = _endpoints = new FakeAlertEndpoints(context.Clock);
        context.ServiceConfiguration.Add(services => services.Replace(ServiceDescriptor.Singleton<AlertTransport>(endpoints)));
        context.CronlynConfiguration.Add(cronlyn => cronlyn.AddAlerts(alerts =>
        {
            foreach (var (type, name) in channels)
            {
                _ = type switch
                {
                    AlertChannelType.Slack => alerts.AddSlack(name, _channels[name].ToString()),
                    AlertChannelType.Teams => alerts.AddTeams(name, _channels[name].ToString()),
                    _ => alerts.AddWebhook(name, _channels[name].ToString()),
                };
            }
        }));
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

    [Then(@"^it shows no ""([^""]+)"" button$")]
    public void ThenItShowsNoButton(string label)
        => dashboard.Page!.FindAll("button").ShouldNotContain(b => b.TextContent.Trim().StartsWith(label, StringComparison.Ordinal));

    [When(@"^a user with ""([^""]+)"" opens the Alerts page$")]
    public Task WhenAUserOpensTheAlertsPageStep(string permissions) => WhenAUserOpensTheAlertsPage(permissions);

    [When(@"^a user with ""([^""]+)"" clicks ""Send test alert"" for ""([^""]+)"" on the Alerts page$")]
    public async Task WhenAUserSendsATestAlert(string permissions, string channel)
    {
        var page = await WhenAUserOpensTheAlertsPage(permissions);
        await page.Find($"tr[data-channel='{channel}'] button[aria-label='Send a test alert to {channel}']").ClickAsync(new MouseEventArgs());
    }

    [Then(@"^the channels table lists, in that order:$")]
    public void ThenTheChannelsTableLists(DataTable table)
        => dashboard.Page!.FindAll("tr[data-channel]")
            .Select(r => (r.GetAttribute("data-channel"), r.QuerySelector("[data-channel-type]")!.TextContent.Trim(), r.QuerySelector("[data-channel-for]")!.TextContent.Trim()))
            .ShouldBe(table.Rows.Select(r => ((string?)r["Channel"], r["Type"], r["Alerts for"])));

    [Then(@"^the page shows none of the channels' URLs, hosts or paths$")]
    public void ThenThePageShowsNoneOfTheChannelsUrls()
    {
        var markup = dashboard.Page!.Markup;
        foreach (var url in _channels.Values)
        {
            markup.ShouldNotContain(url.Host, Case.Insensitive);
            markup.ShouldNotContain(url.AbsolutePath, Case.Insensitive);
        }
    }

    [Then(@"^the ""([^""]+)"" webhook has received no message$")]
    public void ThenTheWebhookHasReceivedNoMessage(string channel) => _endpoints!.To(_channels[channel]).ShouldBeEmpty();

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
