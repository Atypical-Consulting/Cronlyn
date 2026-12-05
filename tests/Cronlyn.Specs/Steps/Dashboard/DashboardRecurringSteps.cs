using System.Text.Json;
using System.Text.Json.Nodes;
using AngleSharp.Dom;
using Bunit;
using Cronlyn.Dashboard;
using Cronlyn.Dashboard.Internal.Pages;
using Cronlyn.Storage;

namespace Cronlyn.Specs.Steps.Dashboard;

/// <summary>
/// Dashboard.feature: a job's page lists each of its recurring jobs, changes the schedule of one, and removes one added at runtime.
/// Scoped to the feature: RecurringJobs.feature has recurring-job steps of its own.
/// </summary>
[Binding]
[Scope(Feature = "Dashboard")]
public sealed class DashboardRecurringSteps(CronlynTestContext context, DashboardDriver dashboard)
{
    [Given(@"^the recurring job ""([^""]+)"" runs ""([^""]+)"" every (\d+) minutes, added at runtime$")]
    public Task GivenARuntimeRecurringJob(string name, string jobName, int minutes)
        => AddAsync(name, jobName, new RecurringSchedule { Interval = TimeSpan.FromMinutes(minutes) }, null);

    [Given(@"^the recurring job ""([^""]+)"" runs ""([^""]+)"" every (\d+) minutes with the payload (\{.*\}), skipping ""([^""]+)"", added at runtime$")]
    public Task GivenARuntimeRecurringJobWithPayload(string name, string jobName, int minutes, string payload, string calendar)
        => AddAsync(name, jobName, new RecurringSchedule { Interval = TimeSpan.FromMinutes(minutes), SkipOn = calendar }, payload);

    [Then(@"^the page lists the recurring jobs ""([^""]+)"" and ""([^""]+)""$")]
    public void ThenThePageListsTheRecurringJobs(string first, string second)
        => dashboard.Page!.FindAll("[data-recurring-job]").Select(s => s.GetAttribute("data-recurring-job")).Order(StringComparer.Ordinal).ShouldBe([first, second]);

    [Then(@"^""([^""]+)"" shows ""([^""]+)"", ""([^""]+)"" and the next run at (\S+)$")]
    public void ThenTheRecurringJobShows(string name, string description, string source, string next)
    {
        var panel = Panel(name);
        panel.QuerySelector(".schedule + .hint")!.TextContent.Trim().ShouldBe(description);
        panel.QuerySelectorAll(".tags .tag").Select(t => t.TextContent.Trim()).ShouldBe([source]);
        var nextRun = panel.QuerySelectorAll(".facts > div").Single(d => d.QuerySelector("dt")!.TextContent == "Next run");
        nextRun.QuerySelector("time")!.GetAttribute("datetime").ShouldBe(CronlynTestContext.ParseTime(next).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture));
    }

    [Then(@"^""([^""]+)"" says ""([^""]+)""$")]
    public void ThenTheRecurringJobSays(string name, string note)
        => Panel(name).QuerySelector("[data-declared]")!.TextContent.Trim().ShouldBe(note);

    [When(@"^an operator changes the schedule of ""([^""]+)"" to the cron ""([^""]+)"" in time zone ""([^""]+)"" on the page of ""([^""]+)""$")]
    public async Task WhenAnOperatorChangesTheSchedule(string name, string cron, string timeZone, string page)
    {
        await dashboard.RenderAsync<JobPage>((nameof(JobPage.Name), page));
        // Found again after each change: every render gives the form's handlers new ids.
        IElement Form() => Panel(name).QuerySelector("form[aria-label='Change the schedule']")!;
        Form().QuerySelector("input[name='cron']")!.Change(cron);
        Form().QuerySelector("input[name='timeZone']")!.Change(timeZone);
        await Form().SubmitAsync();
    }

    [Then(@"^the recurring job ""([^""]+)"" runs with cron ""([^""]+)"" in time zone ""([^""]+)"", the payload (\{.*\}) and skips on ""([^""]+)""$")]
    public async Task ThenTheRecurringJobRunsWith(string name, string cron, string timeZone, string payload, string calendar)
    {
        dashboard.Page!.FindAll(".alert").Select(a => a.TextContent).ShouldBeEmpty();
        var job = (await context.JobStorage.GetRecurringJobAsync(name)).ShouldNotBeNull();
        job.Schedule.ShouldBe(new RecurringSchedule { Cron = cron, TimeZone = timeZone, SkipOn = calendar });
        JsonNode.DeepEquals(JsonNode.Parse(job.Payload!), JsonNode.Parse(payload)).ShouldBeTrue(job.Payload);
    }

    [Then(@"^only ""([^""]+)"" offers ""([^""]+)""$")]
    public void ThenOnlyOffers(string name, string button)
    {
        var offering = dashboard.Page!.FindAll("[data-recurring-job]")
            .Where(panel => panel.QuerySelectorAll("button").Any(b => b.TextContent.Trim() == button))
            .Select(panel => panel.GetAttribute("data-recurring-job"));
        offering.ShouldBe([name]);
    }

    [When(@"^they click ""([^""]+)"" for ""([^""]+)"", then ""([^""]+)""$")]
    public async Task WhenTheyClickThen(string first, string name, string second)
    {
        await Button(name, first).ClickAsync();
        (await context.JobStorage.GetRecurringJobAsync(name)).ShouldNotBeNull(); // the first click only asks
        await Button(name, second).ClickAsync();
    }

    [Then(@"^the recurring job ""([^""]+)"" no longer exists$")]
    public async Task ThenTheRecurringJobNoLongerExists(string name)
    {
        dashboard.Page!.FindAll(".alert").Select(a => a.TextContent).ShouldBeEmpty();
        (await context.JobStorage.GetRecurringJobAsync(name)).ShouldBeNull();
    }

    [Then(@"^the audit log records ""([^""]+)"" of ""([^""]+)"" by the operator$")]
    public async Task ThenTheAuditLogRecords(string action, string target)
    {
        var entry = (await context.JobStorage.QueryAuditAsync(new AuditQuery { Target = target, Action = action })).Items.ShouldHaveSingleItem();
        (entry.Actor, entry.Source, entry.Succeeded).ShouldBe((DashboardDriver.Operator, DashboardActions.Source, true));
    }

    private async Task AddAsync(string name, string jobName, RecurringSchedule schedule, string? payload)
    {
        context.EnsureJobRegistered(jobName);
        await context.EnsureStartedAsync();
        await context.Scheduler.AddOrUpdateRecurringAsync(name, jobName, schedule, payload is null ? null : JsonSerializer.Deserialize<JsonElement>(payload));
    }

    private IElement Panel(string name)
        => dashboard.Page!.Find($"[data-recurring-job='{name}']");

    private IElement Button(string name, string text)
        => Panel(name).QuerySelectorAll("button").Single(b => b.TextContent.Trim() == text);
}
