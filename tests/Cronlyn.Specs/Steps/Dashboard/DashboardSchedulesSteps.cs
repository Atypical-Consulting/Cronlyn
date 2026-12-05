using AngleSharp.Dom;
using Bunit;
using Cronlyn.Dashboard;
using Cronlyn.Dashboard.Internal.Pages;
using Cronlyn.Engine;
using Cronlyn.Specs.Steps.Shared;
using Cronlyn.Storage;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Specs.Steps.Dashboard;

/// <summary>
/// DashboardSchedulesAndAlerts.feature: the Schedules page (its rows, Run now and the name filter), and the Alerts page's texts, errors and
/// server-side refusals. The alert channels on fake webhooks are in <see cref="DashboardEventsSteps"/>.
/// </summary>
[Binding]
[Scope(Feature = "Dashboard schedules and alerts pages")]
public sealed class DashboardSchedulesSteps(CronlynTestContext context, DashboardDriver dashboard)
{
    private JobId? _triggered;

    // ---------------------------------------------------------------- recurring jobs

    /// <summary>Written through the storage SPI after the nodes start, as the configuration's seeding would have stored it.</summary>
    [Given(@"^the recurring job ""([^""]+)"" runs ""([^""]+)"" with cron ""([^""]+)"", from configuration$")]
    public Task GivenARecurringJobFromConfiguration(string name, string jobName, string cron)
    {
        var schedule = new RecurringSchedule { Cron = cron };
        return StoreAsync(new RecurringJob
        {
            Name = name, JobName = jobName, Schedule = schedule, Source = RecurringJobSource.Configuration,
            NextDueAt = ScheduleMath.Next(name, schedule, context.Clock.GetUtcNow()),
        });
    }

    [Given(@"^the recurring job ""([^""]+)"" runs ""([^""]+)"" with cron ""([^""]+)"", at most 1 occurrence, which has run$")]
    public Task GivenAnEndedRecurringJob(string name, string jobName, string cron)
        => StoreAsync(new RecurringJob
        {
            Name = name, JobName = jobName, Schedule = new RecurringSchedule { Cron = cron, MaxOccurrences = 1 }, Source = RecurringJobSource.Runtime,
            OccurrenceCount = 1, LastOccurrence = context.Clock.GetUtcNow().AddHours(-1), NextDueAt = null,
        });

    [Given(@"^""([^""]+)"" paused the recurring job ""([^""]+)"" from the dashboard with the reason ""([^""]+)""$")]
    public async Task GivenAUserPausedTheRecurringJob(string user, string name, string reason)
    {
        await (await ActionsAsAsync(user)).PauseAsync(name, reason);
        dashboard.Authorization!.SetAuthorized(DashboardDriver.Operator);
    }

    [Given(@"^""([^""]+)"" on the queue ""([^""]+)"" runs with cron ""([^""]+)""$")]
    public void GivenAJobOnTheQueueRunsWithCron(string name, string queue, string cron)
        => context.RegisterJob(name, job =>
        {
            job.Queue = queue;
            job.RunOn(cron);
        });

    // ---------------------------------------------------------------- opening the Schedules page

    [When(@"^an operator opens the Schedules page$")]
    public Task WhenAnOperatorOpensTheSchedulesPage() => OpenAsync(DashboardDriver.Operator, null);

    [When(@"^an operator opens ""(/cronlyn/schedules\?name=[^""]+)""$")]
    public async Task WhenAnOperatorOpensTheAddress(string address)
    {
        (await dashboard.BunitAsync()).Services.GetRequiredService<NavigationManager>().NavigateTo(address);
        await OpenAsync(DashboardDriver.Operator, null);
    }

    [When(@"^""([^""]+)"" with ""([^""]+)"" opens the Schedules page$")]
    public Task WhenAUserWithPermissionOpensTheSchedulesPage(string user, string permission)
    {
        context.ConfigureSecurity(s => s.MapRole(permission, CronlynAuthorization.Parse(permission)!.Value));
        return OpenAsync(user, permission);
    }

    [When(@"^a user in the role ""([^""]+)"" opens the Schedules page$")]
    public Task WhenAUserInTheRoleOpensTheSchedulesPage(string role) => OpenAsync(DashboardDriver.Operator, role);

    // ---------------------------------------------------------------- rows

    [Then(@"^the schedules table lists (.+?)(?:, in that order| only)?$")]
    public void ThenTheSchedulesTableLists(string list)
        => dashboard.Page!.WaitForAssertion(() => dashboard.Page!.FindAll("tr[data-recurring-job]").Select(r => r.GetAttribute("data-recurring-job")).ShouldBe(Quoted(list)));

    [Then(@"^""([^""]+)"" runs ""([^""]+)"", written ""([^""]+)"", in the time zone ""([^""]+)""$")]
    public void ThenTheRecurringJobRuns(string name, string words, string written, string zone)
    {
        var row = Row(name);
        (Text(row, "[data-schedule-words]"), Text(row, "[data-schedule-expression]"), Text(row, "[data-schedule-zone]")).ShouldBe((words, written, zone));
    }

    [Then(@"^the words of ""([^""]+)"" carry the tooltip ""([^""]+)""$")]
    public void ThenTheWordsCarryTheTooltip(string name, string tooltip)
        => Row(name).QuerySelector("[data-schedule-words]")!.GetAttribute("title").ShouldBe(tooltip);

    [Then(@"^""([^""]+)"" shows the next run ""([^""]+)"" with the title ""([^""]+)"" and (no local time|the local time ""[^""]+"")$")]
    public void ThenTheRecurringJobShowsTheNextRunWithTheTitle(string name, string relative, string title, string local)
    {
        var next = Row(name).QuerySelector("[data-next-run]")!;
        var time = next.QuerySelector("time")!;
        (time.TextContent.Trim(), time.GetAttribute("title")).ShouldBe((relative, title));
        (next.QuerySelector("[data-next-run-local]")?.TextContent.Trim()).ShouldBe(local == "no local time" ? null : local.Split('"')[1]);
    }

    [Then(@"^""([^""]+)"" (?:still )?shows the next run ""([^""]+)""$")]
    public void ThenTheRecurringJobShowsTheNextRun(string name, string relative)
        => dashboard.Page!.WaitForAssertion(() => Text(Row(name), "[data-next-run] time").ShouldBe(relative));

    [Then(@"^""([^""]+)"" shows ""([^""]+)"" and no job type$")]
    public void ThenTheRecurringJobShowsTheSourceAndNoJobType(string name, string source)
    {
        var row = Row(name);
        row.QuerySelector("[data-job-type]").ShouldBeNull();
        Text(row, "[data-source]").ShouldBe(source);
    }

    [Then(@"^""([^""]+)"" shows the job type ""([^""]+)"" and ""([^""]+)""$")]
    public void ThenTheRecurringJobShowsTheJobTypeAndTheSource(string name, string jobType, string source)
    {
        var row = Row(name);
        (Text(row, "[data-job-type]"), Text(row, "[data-source]")).ShouldBe((jobType, source));
    }

    [Then(@"^""([^""]+)"" links to ""([^""]+)""$")]
    public void ThenTheRecurringJobLinksTo(string name, string href)
        => Row(name).QuerySelector("td:first-child a")!.GetAttribute("href").ShouldBe(href);

    [Then(@"^""([^""]+)"" shows ""Paused"" with the title ""([^""]+)""$")]
    public void ThenTheRecurringJobShowsPaused(string name, string title)
    {
        var chip = Row(name).QuerySelector("[data-next-run] .chip")!;
        (chip.TextContent.Trim(), chip.GetAttribute("title")).ShouldBe(("Paused", title));
    }

    [Then(@"^""([^""]+)"" shows ""Ended"" and no next run$")]
    public void ThenTheRecurringJobShowsEnded(string name)
    {
        var next = Row(name).QuerySelector("[data-next-run]")!;
        next.TextContent.Trim().ShouldBe("Ended");
        next.QuerySelector("time").ShouldBeNull();
    }

    // ---------------------------------------------------------------- the name filter

    [Then(@"^the filter chip says ""([^""]+)""$")]
    public void ThenTheFilterChipSays(string text) => dashboard.Page!.Find("[data-filter-chip]").TextContent.Trim().ShouldBe(text);

    [When(@"^they clear the filter chip$")]
    public async Task WhenTheyClearTheFilterChip() => await dashboard.Page!.Find("[data-filter-chip] button").ClickAsync(new MouseEventArgs());

    [Then(@"^the address is ""([^""]+)""$")]
    public async Task ThenTheAddressIs(string address)
        => new Uri((await dashboard.BunitAsync()).Services.GetRequiredService<NavigationManager>().Uri).PathAndQuery.ShouldBe(address);

    [Then(@"^no filter chip is shown$")]
    public void ThenNoFilterChipIsShown() => dashboard.Page!.WaitForAssertion(() => dashboard.Page!.FindAll("[data-filter-chip]").ShouldBeEmpty());

    // ---------------------------------------------------------------- Run now

    [When(@"^""([^""]+)"" clicks ""Run now"" for ""([^""]+)"" on the Schedules page$")]
    public async Task WhenAUserClicksRunNow(string user, string name)
    {
        await OpenAsync(user, null);

        // The node would run the triggered execution at once: its queue is paused so the execution waits, and Cancel it has something to cancel.
        await context.Scheduler.PauseQueueAsync("default");
        await Row(name).QuerySelector($"button[aria-label='Run now: {name}']")!.ClickAsync(new MouseEventArgs());
        dashboard.Page!.FindAll(".alert").ShouldBeEmpty();
    }

    [Then(@"^1 ""([^""]+)"" execution is enqueued$")]
    public async Task ThenOneExecutionIsEnqueued(string name)
    {
        var job = (await context.JobStorage.QueryJobsAsync(new JobQuery { JobName = name })).Items.ShouldHaveSingleItem();
        (job.State, job.RecurringJobName).ShouldBe((JobState.Enqueued, name));
        _triggered = job.Id;
    }

    [Then(@"^that ""([^""]+)"" execution is cancelled$")]
    public async Task ThenThatExecutionIsCancelled(string name)
    {
        var job = (await context.JobStorage.GetJobAsync(_triggered!.Value)).ShouldNotBeNull();
        (job.JobName, job.State).ShouldBe((name, JobState.Cancelled));
    }

    [Then(@"^the audit log records ""([^""]+)"" of that execution by ""([^""]+)""$")]
    public Task ThenTheAuditLogRecordsOfThatExecution(string action, string actor) => AuditShouldHoldAsync(action, _triggered!.Value.ToString(), actor, succeeded: true);

    [Then(@"^triggering ""([^""]+)"" on the server as ""([^""]+)"" is refused with ""(.+)""$")]
    public async Task ThenTriggeringOnTheServerIsRefused(string name, string user, string message)
    {
        // The button is not rendered, so the action is called as a crafted circuit message would: on the server, as that user.
        var actions = (await dashboard.BunitAsync()).Services.GetRequiredService<DashboardActions>();
        dashboard.Authorization!.SetAuthorized(user);
        (await Should.ThrowAsync<UnauthorizedAccessException>(() => actions.TriggerAsync(name))).Message.ShouldBe(message);
    }

    [Then(@"^the audit log records the refused ""([^""]+)"" of ""([^""]+)"" by ""([^""]+)""$")]
    public Task ThenTheAuditLogRecordsTheRefused(string action, string target, string actor) => AuditShouldHoldAsync(action, target, actor, succeeded: false);

    [Then(@"^no ""([^""]+)"" execution is enqueued$")]
    public async Task ThenNoExecutionIsEnqueued(string name)
        => (await context.JobStorage.QueryJobsAsync(new JobQuery { JobName = name })).Items.ShouldBeEmpty();

    // ---------------------------------------------------------------- the Alerts page

    [When(@"^they open the Alerts page$")]
    public Task WhenTheyOpenTheAlertsPage() => dashboard.RenderAsync<AlertsPage>();

    [Then(@"^""([^""]+)"" alerts for ""([^""]+)""$")]
    public void ThenTheChannelAlertsFor(string channel, string jobs)
        => Text(dashboard.Page!.Find($"tr[data-channel='{channel}']"), "[data-channel-for]").ShouldBe(jobs);

    [Then(@"^it says ""(.+)""$")]
    public void ThenItSays(string text) => Normalized(dashboard.Page!.Find(".panel").TextContent).ShouldContain(text);

    [Then(@"^it links ""Needs attention"" to the overview$")]
    public void ThenItLinksNeedsAttentionToTheOverview()
        => dashboard.Page!.FindAll("[data-header-actions] a").Single(a => a.TextContent.Trim() == "Needs attention").GetAttribute("href").ShouldBe("./");

    [Then(@"^it shows the code ""(.+)""$")]
    public void ThenItShowsTheCode(string code) => dashboard.Page!.Find("pre").TextContent.ShouldContain(code.Replace("\\\"", "\"", StringComparison.Ordinal));

    [Then(@"^it shows no channels table$")]
    public void ThenItShowsNoChannelsTable() => dashboard.Page!.FindAll("table, tr[data-channel]").ShouldBeEmpty();

    [Then(@"^the toast says ""([^""]+)""$")]
    public async Task ThenTheToastSays(string message)
    {
        dashboard.Page!.FindAll(".alert").ShouldBeEmpty();
        var toast = (await dashboard.BunitAsync()).Services.GetRequiredService<DaisyBlazor.ISnackbar>().Shown.ShouldHaveSingleItem();
        (toast.Message, toast.Options.Action).ShouldBe((message, null));
    }

    [Then(@"^the page shows the error ""(.+)""$")]
    public void ThenThePageShowsTheError(string message) => dashboard.Page!.Find(".alert").TextContent.Trim().ShouldBe(message);

    [Then(@"^the audit log records the failed ""([^""]+)"" of ""([^""]+)"" with the result ""(.+)""$")]
    public async Task ThenTheAuditLogRecordsTheFailed(string action, string target, string result)
    {
        var entry = (await context.JobStorage.QueryAuditAsync(new AuditQuery { Target = target, Action = action })).Items.ShouldHaveSingleItem();
        (entry.Actor, entry.Source, entry.Succeeded, entry.Result).ShouldBe((DashboardDriver.Operator, DashboardActions.Source, false, result));
    }

    [Then(@"^sending a test alert to ""([^""]+)"" on the server as that user is refused with ""(.+)""$")]
    public async Task ThenSendingATestAlertOnTheServerIsRefused(string channel, string message)
    {
        var actions = (await dashboard.BunitAsync()).Services.GetRequiredService<DashboardActions>();
        (await Should.ThrowAsync<UnauthorizedAccessException>(() => actions.SendTestAlertAsync(channel))).Message.ShouldBe(message);
    }

    [Then(@"^the audit log records the refused ""([^""]+)"" of ""([^""]+)"" by that user$")]
    public Task ThenTheAuditLogRecordsTheRefusedByThatUser(string action, string target) => AuditShouldHoldAsync(action, target, DashboardDriver.Operator, succeeded: false);

    // ---------------------------------------------------------------- helpers

    private async Task StoreAsync(RecurringJob job)
    {
        await context.EnsureStartedAsync();
        var now = context.Clock.GetUtcNow();
        (await ReplaySteps.StorageOf(context).SaveRecurringJobAsync(new RecurringJobWrite { Job = job with { CreatedAt = now, UpdatedAt = now }, ExpectedRevision = 0 })).ShouldBeTrue();
    }

    private async Task<DashboardActions> ActionsAsAsync(string user)
    {
        var bunit = await dashboard.BunitAsync();
        dashboard.Authorization!.SetAuthorized(user);
        return bunit.Services.GetRequiredService<DashboardActions>();
    }

    private async Task OpenAsync(string user, string? role)
    {
        await dashboard.BunitAsync();
        var authorization = dashboard.Authorization!.SetAuthorized(user);
        if (role is not null)
        {
            authorization.SetRoles(role);
        }

        await dashboard.RenderAsync<SchedulesPage>();
    }

    private async Task AuditShouldHoldAsync(string action, string target, string actor, bool succeeded)
    {
        var entry = (await context.JobStorage.QueryAuditAsync(new AuditQuery { Target = target, Action = action })).Items.ShouldHaveSingleItem();
        (entry.Actor, entry.Source, entry.Succeeded).ShouldBe((actor, DashboardActions.Source, succeeded));
    }

    private IElement Row(string name) => dashboard.Page!.Find($"tr[data-recurring-job='{name}']");

    private static string Text(IElement row, string selector) => row.QuerySelector(selector).ShouldNotBeNull($"{selector} in {row.OuterHtml}").TextContent.Trim();

    private static string[] Quoted(string list) => [.. list.Split('"').Where((_, i) => i % 2 == 1)];

    private static string Normalized(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
