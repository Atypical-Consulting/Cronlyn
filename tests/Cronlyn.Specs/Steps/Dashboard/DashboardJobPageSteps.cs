using System.Globalization;
using AngleSharp.Dom;
using Bunit;
using Cronlyn.Dashboard;
using Cronlyn.Dashboard.Internal.Pages;
using Cronlyn.Engine;
using Cronlyn.Specs.Steps.Shared;
using Cronlyn.Storage;
using DaisyBlazor.Charts;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Cronlyn.Specs.Steps.Dashboard;

/// <summary>
/// DashboardJobPage.feature: the job page rendered with bUnit. The Given steps write the executions straight into the shared in-memory storage,
/// with exact times and durations, before the node starts; the page then reads them back as it would in production.
/// </summary>
[Binding]
[Scope(Feature = "Dashboard job page")]
public sealed class DashboardJobPageSteps(CronlynTestContext context, DashboardDriver dashboard, BulkRetryState bulk)
{
    private const string Viewer = "viewer@example.com;viewer";
    private readonly Dictionary<string, string> _queues = [];
    private FakeAlertEndpoints? _endpoints;

    // ---------------------------------------------------------------- jobs

    [Given(@"^""([^""]+)"" takes (a|no) payload(?:,| and) runs on demand on the queue ""([^""]+)""((?: and alerts a fake Slack channel ""[^""]+"")?)$")]
    public void GivenAJobOnAQueue(string name, string payload, string queue, string alertPart)
    {
        _queues[name] = queue;
        var channel = alertPart.Length == 0 ? null : alertPart.Split('"')[1];
        void Configure(JobBuilder job)
        {
            job.Queue = queue;
            if (channel is not null)
            {
                job.AlertChannels = [channel];
            }
        }

        if (payload == "a")
        {
            context.RegisterJob(name, Configure);
        }
        else
        {
            context.CronlynConfiguration.Add(cronlyn => cronlyn.AddJob(name, (_, _) => Task.CompletedTask, Configure));
        }

        if (channel is not null)
        {
            AddSlackChannel(channel);
        }
    }

    [Given(@"^""([^""]+)"" was dead-lettered (\d+) times? since (\S+) with the error ""(.+)""$")]
    public async Task GivenWasDeadLetteredSince(string name, int count, string since, string error)
    {
        var first = CronlynTestContext.ParseTime(since);
        for (var i = 0; i < count; i++)
        {
            // Each run lasts 2 s and the first one finishes at the time given: the failing streak starts then.
            var finished = first.AddMinutes(i);
            await SeedAsync(name, JobState.DeadLettered, finished.AddSeconds(-2), TimeSpan.FromSeconds(2), error: error);
        }
    }

    [Given(@"^""([^""]+)"" succeeded at (\S+)$")]
    public Task GivenSucceededAt(string name, string at)
        => SeedAsync(name, JobState.Succeeded, CronlynTestContext.ParseTime(at).AddSeconds(-1), TimeSpan.FromSeconds(1));

    [Given(@"^""([^""]+)"" has these executions:$")]
    public async Task GivenHasTheseExecutions(string name, DataTable table)
    {
        foreach (var row in table.Rows)
        {
            var duration = row["duration"] is { Length: > 0 } text ? TimeSpan.FromSeconds(int.Parse(text.Split(' ')[0], CultureInfo.InvariantCulture)) : TimeSpan.Zero;
            await SeedAsync(name, Enum.Parse<JobState>(row["state"]), CronlynTestContext.ParseTime(row["created at"]), duration);
        }
    }

    [Given(@"^""([^""]+)"" has (\d+) dead-lettered executions?$")]
    public Task GivenHasDeadLetteredExecutions(string name, int count) => DeadLetterAsync(name, count, null);

    [Given(@"^""([^""]+)"" has (\d+) dead-lettered executions on the queue ""([^""]+)"" and (\d+) on the queue ""([^""]+)""$")]
    public async Task GivenHasDeadLetteredExecutionsOnQueues(string name, int count, string queue, int otherCount, string otherQueue)
    {
        await DeadLetterAsync(name, count, queue);
        await DeadLetterAsync(name, otherCount, otherQueue);
    }

    [Given(@"^""([^""]+)"" has 1 enqueued execution$")]
    public Task GivenHasAnEnqueuedExecution(string name) => SeedAsync(name, JobState.Enqueued, context.Clock.GetUtcNow().AddMinutes(-1), TimeSpan.Zero);

    // The newest's duration is captured with its words, because Reqnroll drops unmatched groups.
    [Given(@"^""([^""]+)"" has (\d+) succeeded executions, one per hour until (\S+), (the newest lasting \d+ s and the others|each lasting) (\d+) s$")]
    public async Task GivenHasHourlyExecutions(string name, int count, string until, string newestPart, int seconds)
    {
        var last = CronlynTestContext.ParseTime(until);
        var newest = newestPart.StartsWith("the newest", StringComparison.Ordinal) ? int.Parse(newestPart.Split(' ')[3], CultureInfo.InvariantCulture) : seconds;
        for (var i = count - 1; i >= 0; i--)
        {
            var duration = i == 0 ? newest : seconds;
            await SeedAsync(name, JobState.Succeeded, last.AddHours(-i), TimeSpan.FromSeconds(duration));
        }
    }

    [Given(@"^1 live node claims every queue$")]
    public void GivenOneLiveNodeClaimsEveryQueue() => context.NodeCount.ShouldBe(1); // a node claims every queue unless Node.Queues says otherwise

    [Given(@"^""([^""]+)"" paused the queue ""([^""]+)"" at (\S+) with the reason ""([^""]+)""$")]
    public Task GivenPausedTheQueue(string by, string queue, string at, string reason)
        => QueuePauses.PauseAsync(context.SharedInMemoryStorage, queue, reason, by, CronlynTestContext.ParseTime(at));

    // ---------------------------------------------------------------- opening the page

    [When(@"^a user with ""([^""]+)"" opens the page of ""([^""]+)""$")]
    public async Task WhenAUserWithOpensThePage(string permissions, string name)
    {
        var granted = permissions.Split(',', StringSplitOptions.TrimEntries).Aggregate(CronlynPermissions.None, (p, n) => p | CronlynAuthorization.Parse(n)!.Value);
        context.ConfigureSecurity(s => s.MapRole("reader", granted));
        await OpenAsAsync("reader", name);
    }

    [When(@"^a user in the role ""([^""]+)"" opens the page of ""([^""]+)""$")]
    public Task WhenAUserInTheRoleOpensThePage(string role, string name) => OpenAsAsync(role, name);

    [When(@"^they open the page of ""([^""]+)""$")]
    public Task WhenTheyOpenThePage(string name) => OpenAsAsync("viewer", name);

    [When(@"^an operator clicks ""([^""]+)"" on the page of ""([^""]+)""$")]
    public async Task WhenAnOperatorClicksOnThePage(string label, string name)
    {
        var page = await dashboard.RenderAsync<JobPage>((nameof(JobPage.Name), name));
        if (label.StartsWith("Retry ", StringComparison.Ordinal))
        {
            bulk.Filter = (name, DateTimeOffset.MinValue, DateTimeOffset.MaxValue);
        }

        await ClickAsync(page, () => HeaderButtons(page).Single(b => Text(b) == label));
    }

    [When(@"^an operator clicks ""Pause…"" on the page of ""([^""]+)"", types the reason ""([^""]+)"" and clicks ""Pause job""$")]
    public async Task WhenAnOperatorPausesWithAReason(string name, string reason)
    {
        var page = await dashboard.RenderAsync<JobPage>((nameof(JobPage.Name), name));
        await ClickAsync(page, () => PanelButton(page, name, "Pause…"));
        page.Find($"[data-recurring-job='{name}'] input[name='pauseReason']").Change(reason);
        await ClickAsync(page, () => PanelButton(page, name, "Pause job"));
    }

    [When(@"^an operator clicks ""Backfill…"" on the page of ""([^""]+)"" and enters the range (\S+) to (\S+)$")]
    public async Task WhenAnOperatorEntersABackfillRange(string name, string first, string last)
    {
        var page = await dashboard.RenderAsync<JobPage>((nameof(JobPage.Name), name));
        await ClickAsync(page, () => PanelButton(page, name, "Backfill…"));
        page.Find("input[name='backfillFrom']").Change(DashboardSteps.Local(first));
        page.Find("input[name='backfillTo']").Change(DashboardSteps.Local(last));
    }

    [When(@"^an operator clicks the newest run bar on the page of ""([^""]+)""$")]
    public async Task WhenAnOperatorClicksTheNewestRunBar(string name)
    {
        var page = await dashboard.RenderAsync<JobPage>((nameof(JobPage.Name), name));
        await ClickAsync(page, () => page.FindAll("[data-run-bars] button")[^1]);
    }

    // ---------------------------------------------------------------- header

    [Then(@"^the page title is ""([^""]+)"" with the chip ""([^""]+)""$")]
    public void ThenThePageTitleIs(string title, string chip) => Assert(page =>
    {
        Text(page.Find("h1")).ShouldBe(title);
        Text(page.Find("[data-health-chip]")).ShouldBe(chip);
    });

    [Then(@"^the header says ""([^""]+)""$")]
    public void ThenTheHeaderSays(string subtitle) => Assert(page => Text(page.Find(".page-sub")).ShouldBe(subtitle));

    [Then(@"^the header offers ""([^""]+)"" as its main action, then ""([^""]+)"" and ""([^""]+)""$")]
    public void ThenTheHeaderOffers(string main, string second, string third) => Assert(page =>
    {
        var buttons = HeaderButtons(page);
        buttons.Select(Text).ShouldBe([main, second, third]);
        buttons[0].ClassList.ShouldContain("btn-primary");
    });

    // The optional part is captured as a whole (possibly empty), because Reqnroll drops unmatched groups.
    [Then(@"^the header offers no ""([^""]+)""((?: and no ""[^""]+"")?)$")]
    public void ThenTheHeaderOffersNo(string label, string otherPart) => Assert(page =>
    {
        var buttons = HeaderButtons(page).Select(Text).ToList();
        buttons.ShouldNotContain(label);
        if (otherPart.Length > 0)
        {
            buttons.ShouldNotContain(otherPart.Split('"')[1]);
        }
    });

    [Then(@"^the header offers ""([^""]+)"" with the tooltip ""([^""]+)""$")]
    public void ThenTheHeaderOffersWithTheTooltip(string label, string tooltip)
        => Assert(page => HeaderButtons(page).Single(b => Text(b) == label).GetAttribute("title").ShouldBe(tooltip));

    [Then(@"^the header offers ""([^""]+)""$")]
    public void ThenTheHeaderOffersOne(string label) => Assert(page => HeaderButtons(page).Select(Text).ShouldContain(label));

    [Then(@"^the last error reads ""(.+)""$")]
    public void ThenTheLastErrorReads(string message) => Assert(page => Text(page.Find("[data-last-error] [data-message]")).ShouldBe(message));

    [Then(@"^the last error contains ""([^""]+)"" and not ""([^""]+)""$")]
    public void ThenTheLastErrorContains(string expected, string secret) => Assert(page =>
    {
        var error = Text(page.Find("[data-last-error]"));
        error.ShouldContain(expected, Case.Sensitive);
        page.Markup.ShouldNotContain(secret, Case.Sensitive);
    });

    [Then(@"^the page shows no last error$")]
    public void ThenThePageShowsNoLastError() => Assert(page => page.FindAll("[data-last-error]").ShouldBeEmpty());

    [Then(@"^""([^""]+)"" is disabled with the reason ""([^""]+)""$")]
    public void ThenIsDisabledWithTheReason(string label, string reason) => Assert(page =>
    {
        var button = page.FindAll("button").Single(b => Text(b) == label);
        button.HasAttribute("disabled").ShouldBeTrue();
        button.GetAttribute("title").ShouldBe(reason);
    });

    [Then(@"^""([^""]+)"" is enabled$")]
    public void ThenIsEnabled(string label) => Assert(page => page.FindAll("button").Single(b => Text(b) == label).HasAttribute("disabled").ShouldBeFalse());

    // ---------------------------------------------------------------- actions

    [Then(@"^the (\d+) executions of ""([^""]+)"" are enqueued with a fresh retry budget$")]
    public async Task ThenTheExecutionsAreReplayed(int count, string name)
    {
        var ids = bulk.Jobs.Where(j => j.Name == name).Select(j => j.Id).ToList();
        ids.Count.ShouldBe(count);
        foreach (var id in ids)
        {
            await BulkRetrySteps.AssertReplayedAsync(context, id);
        }
    }

    [Then(@"^the dead-lettered execution of ""([^""]+)"" is left as it is$")]
    public async Task ThenTheDeadLetteredExecutionIsLeft(string name)
    {
        var id = bulk.Jobs.Single(j => j.Name == name).Id;
        var job = (await context.JobStorage.GetJobAsync(id)).ShouldNotBeNull();
        (job.State, job.Attempt, job.RetryBudgetStart).ShouldBe((JobState.DeadLettered, 1, 0));
    }

    [Then(@"^a new ""([^""]+)"" execution is enqueued on the queue ""([^""]+)"" without a payload$")]
    public async Task ThenANewExecutionIsEnqueued(string name, string queue)
    {
        var job = (await context.JobStorage.QueryJobsAsync(new JobQuery { JobName = name })).Items.ShouldHaveSingleItem();
        (job.Queue, job.Payload).ShouldBe((queue, null));
    }

    [Then(@"^the audit log records ""([^""]+)"" of ""([^""]+)"" by the operator$")]
    public async Task ThenTheAuditLogRecords(string action, string target)
    {
        var entry = (await context.JobStorage.QueryAuditAsync(new AuditQuery { Target = target, Action = action })).Items.ShouldHaveSingleItem();
        (entry.Actor, entry.Source, entry.Succeeded).ShouldBe((DashboardDriver.Operator, DashboardActions.Source, true));
    }

    [Then(@"^running ""([^""]+)"" now on the server is refused with ""(.+)""$")]
    public async Task ThenRunningNowOnTheServerIsRefused(string name, string message)
        => (await RefusedAsync(actions => actions.RunNowAsync(name))).Message.ShouldBe(message);

    [Then(@"^retrying the dead-lettered executions of ""([^""]+)"" on the server is refused with ""(.+)""$")]
    public async Task ThenRetryingOnTheServerIsRefused(string name, string message)
        => (await RefusedAsync(actions => actions.RetryManyAsync(new JobFilter { JobName = name, State = JobState.DeadLettered }))).Message.ShouldBe(message);

    [Then(@"^the audit log records both refusals$")]
    public async Task ThenTheAuditLogRecordsBothRefusals()
    {
        var audit = (await context.JobStorage.QueryAuditAsync(new AuditQuery { Source = DashboardActions.Source })).Items;
        audit.Select(e => e.Action).Order(StringComparer.Ordinal).ShouldBe(["retry", "run-now"]);
        audit.ShouldAllBe(e => !e.Succeeded && e.Actor == "viewer@example.com");
    }

    [Then(@"^the page shows a summary, the probable cause and suggested fixes for the latest dead-lettered execution of ""([^""]+)""$")]
    public async Task ThenThePageShowsAnExplanation(string name)
    {
        var latest = (await context.JobStorage.QueryJobsAsync(new JobQuery { JobName = name, States = [JobState.DeadLettered], Limit = 1 })).Items[0];
        Assert(page =>
        {
            page.Find("[data-explanation]").GetAttribute("data-explanation").ShouldBe(latest.Id.ToString());
            Text(page.Find("[data-explanation-summary]")).ShouldNotBeNullOrWhiteSpace();
            Text(page.Find("[data-explanation-cause]")).ShouldNotBeNullOrWhiteSpace();
            page.FindAll("[data-explanation-fixes] li").ShouldNotBeEmpty();
        });
    }

    [Then(@"^every execution of ""([^""]+)"" is still dead-lettered$")]
    public async Task ThenEveryExecutionIsStillDeadLettered(string name)
    {
        var jobs = (await context.JobStorage.QueryJobsAsync(new JobQuery { JobName = name })).Items;
        jobs.Count.ShouldBe(3);
        jobs.ShouldAllBe(j => j.State == JobState.DeadLettered);
    }

    // ---------------------------------------------------------------- KPIs

    [Then(@"^the KPI ""([^""]+)"" reads ""([^""]+)"" with ""([^""]+)""$")]
    public void ThenTheKpiReads(string label, string value, string caption) => Assert(page =>
    {
        var kpi = page.Find($"[data-kpi='{label}']");
        (Text(kpi.QuerySelector(".v")!), Text(kpi.QuerySelector(".c")!)).ShouldBe((value, caption));
    });

    [Then(@"^the KPI ""([^""]+)"" reads ""([^""]+)"" with the tooltip ""([^""]+)""$")]
    public void ThenTheKpiReadsWithTheTooltip(string label, string value, string tooltip) => Assert(page =>
    {
        var v = page.Find($"[data-kpi='{label}'] .v");
        (Text(v), v.GetAttribute("title")).ShouldBe((value, tooltip));
    });

    // ---------------------------------------------------------------- why it does not run

    [Then(@"^""Why it does not run"" says ""(.+)""$")]
    public void ThenWhyItDoesNotRunSays(string verdict) => Assert(page => Text(page.Find("[data-diagnosis] [data-verdict]")).ShouldBe(verdict));

    [Then(@"^it lists these checks:$")]
    public void ThenItListsTheseChecks(DataTable table) => Assert(page =>
        page.FindAll("[data-diagnosis] li[data-check]").Select(Check)
            .ShouldBe(table.Rows.Select(r => (r["check"], r["status"], r["value"]))));

    [Then(@"^the check ""([^""]+)"" (?:is )?(ok|held|waits) with ""(.+)""$")]
    public void ThenTheCheckIs(string label, string status, string value)
        => Assert(page => page.FindAll("[data-diagnosis] li[data-check]").Select(Check).ShouldContain((label, status, value)));

    // ---------------------------------------------------------------- schedule panel

    [Then(@"^the schedule panel reads:$")]
    public void ThenTheSchedulePanelReads(DataTable table) => Assert(page =>
    {
        var facts = page.Find("[data-recurring-job] dl");
        var rows = facts.QuerySelectorAll("dt").Zip(facts.QuerySelectorAll("dd"), (dt, dd) => (Text(dt), Text(dd)));
        // The table has no header row: Reqnroll reads its first row as the header. Facts that are set (who changed it last) may follow.
        List<(string, string)> expected = [(table.Header.First(), table.Header.Last()), .. table.Rows.Select(r => (r[0], r[1]))];
        rows.Take(expected.Count).ShouldBe(expected);
    });

    [Then(@"^it offers ""([^""]+)"", ""([^""]+)"", ""([^""]+)"" and ""([^""]+)"", and no ""([^""]+)""$")]
    public void ThenItOffers(string first, string second, string third, string fourth, string absent) => Assert(page =>
    {
        var buttons = page.FindAll("[data-recurring-job] [data-schedule-actions] > button").Select(Text).ToList();
        buttons.ShouldBe([first, second, third, fourth]);
        buttons.ShouldNotContain(absent);
    });

    [Then(@"^the recurring job ""([^""]+)"" is paused by ""([^""]+)"" with the reason ""([^""]+)""$")]
    public async Task ThenTheRecurringJobIsPaused(string name, string by, string reason)
    {
        var job = (await context.JobStorage.GetRecurringJobAsync(name)).ShouldNotBeNull();
        (job.IsPaused, job.PausedBy, job.PauseReason).ShouldBe((true, by, reason));
    }

    [Then(@"^the schedule panel shows the chip ""([^""]+)"" and offers ""([^""]+)"" instead of ""([^""]+)""$")]
    public void ThenTheSchedulePanelShowsTheChip(string chip, string offered, string replaced) => Assert(page =>
    {
        Text(page.Find("[data-recurring-job] .panel-head .chip")).ShouldBe(chip);
        var buttons = page.FindAll("[data-recurring-job] [data-schedule-actions] > button").Select(Text).ToList();
        buttons.ShouldContain(offered);
        buttons.ShouldNotContain(replaced);
    });

    [Then(@"^the backfill form says ""(.+)""$")]
    public void ThenTheBackfillFormSays(string message) => Assert(page =>
    {
        page.FindAll(".alert").Select(a => a.TextContent).ShouldBeEmpty();
        Text(page.Find("[data-backfill-result]")).ShouldBe(message);
    });

    [Then(@"^""([^""]+)"" has no execution$")]
    public async Task ThenHasNoExecution(string name)
        => (await context.JobStorage.QueryJobsAsync(new JobQuery { JobName = name })).Items.ShouldBeEmpty();

    // ---------------------------------------------------------------- runs

    [Then(@"^the panel ""Last 48 runs and the next 12"" charts (\d+) bars, oldest first, coloured ""([^""]+)"", the newest (\d+) ms high and the others (\d+) ms$")]
    public void ThenThePanelCharts(int count, string state, int newest, int others) => Assert(page =>
    {
        Text(page.Find("[data-runs-panel] h2")).ShouldBe("Last 48 runs and the next 12");
        var data = page.FindComponent<BarChart>().Instance.Data.ShouldNotBeNull();
        data.Count.ShouldBe(count);
        data.ShouldAllBe(p => p.Color == $"var(--cr-state-{state.ToLowerInvariant()})");
        data[^1].Value.ShouldBe(newest);
        data.Take(count - 1).ShouldAllBe(p => p.Value == others);
        data.Select(p => p.Label).ShouldBeInOrder(SortDirection.Ascending, StringComparer.Ordinal);
    });

    [Then(@"^each bar is a button, the newest named ""([^""]+)""$")]
    public void ThenEachBarIsAButton(string name) => Assert(page =>
    {
        var bars = page.FindAll("[data-run-bars] button");
        bars.Count.ShouldBe(page.FindComponent<BarChart>().Instance.Data!.Count);
        (bars[^1].GetAttribute("aria-label"), bars[^1].GetAttribute("title")).ShouldBe((name, name));
    });

    [Then(@"^the panel shows (\d+) scheduled slots, the first at (\S+) and the last at (\S+)$")]
    public void ThenThePanelShowsScheduledSlots(int count, string first, string last) => Assert(page =>
    {
        var slots = page.FindAll("[data-scheduled] time").Select(t => t.GetAttribute("datetime")).ToList();
        slots.Count.ShouldBe(count);
        (slots[0], slots[^1]).ShouldBe((first, last));
    });

    [Then(@"^the dashboard navigates to the execution of ""([^""]+)"" created at (\S+)$")]
    public async Task ThenTheDashboardNavigatesToTheExecution(string name, string createdAt)
    {
        var at = CronlynTestContext.ParseTime(createdAt);
        var job = (await context.JobStorage.QueryJobsAsync(new JobQuery { JobName = name })).Items.Single(j => j.CreatedAt == at);
        var navigation = (await dashboard.BunitAsync()).Services.GetRequiredService<NavigationManager>();
        navigation.Uri.ShouldEndWith($"/executions/{job.Id}");
    }

    [Then(@"^""Recent runs"" lists (\d+) executions, newest first, the first created at (\S+)$")]
    public async Task ThenRecentRunsLists(int count, string createdAt)
    {
        var expected = (await context.JobStorage.QueryJobsAsync(new JobQuery { JobName = "hourly-sync", Limit = count })).Items;
        expected[0].CreatedAt.ShouldBe(CronlynTestContext.ParseTime(createdAt));
        Assert(page => page.FindAll("[data-recent-runs] tr[data-job-id]").Select(r => r.GetAttribute("data-job-id")).ShouldBe(expected.Select(j => j.Id.ToString())));
    }

    [Then(@"^each row has its actions behind its ""…"" button$")]
    public void ThenEachRowHasItsActionsBehindItsButton() => Assert(page =>
        page.FindAll("[data-recent-runs] tr[data-job-id]").ShouldAllBe(r => r.QuerySelector("details.row-menu > summary") != null));

    [Then(@"^""All runs"" links to the Runs list filtered by the name ""([^""]+)""$")]
    public void ThenAllRunsLinksToTheRunsList(string name)
        => Assert(page => page.FindAll("[data-recent-runs] a").Single(a => Text(a) == "All runs").GetAttribute("href").ShouldBe($"runs?name={name}"));

    // ---------------------------------------------------------------- helpers

    private async Task OpenAsAsync(string role, string name)
    {
        await dashboard.BunitAsync();
        dashboard.Authorization!.SetRoles(role);
        await dashboard.RenderAsync<JobPage>((nameof(JobPage.Name), name));
    }

    private void Assert(Action<IRenderedComponent<Bunit.Rendering.ContainerFragment>> assertion)
    {
        var page = dashboard.Page!;
        page.WaitForAssertion(() => assertion(page));
    }

    private static async Task ClickAsync(IRenderedComponent<Bunit.Rendering.ContainerFragment> page, Func<IElement> button)
    {
        page.WaitForAssertion(() => button().ShouldNotBeNull());
        await button().ClickAsync(new MouseEventArgs());
        var alerts = page.FindAll(".alert");
        alerts.ShouldBeEmpty(alerts is [var alert, ..] ? alert.TextContent : null);
    }

    private static IReadOnlyList<IElement> HeaderButtons(IRenderedComponent<Bunit.Rendering.ContainerFragment> page)
        => [.. page.FindAll("[data-header-actions] button")];

    private static IElement PanelButton(IRenderedComponent<Bunit.Rendering.ContainerFragment> page, string name, string label)
        => page.FindAll($"[data-recurring-job='{name}'] button").Single(b => Text(b) == label);

    private static (string, string, string) Check(IElement row)
        => (Text(row.QuerySelector("span")!), row.GetAttribute("data-status")!, Text(row.QuerySelector(".v")!));

    /// <summary>An element's text with its whitespace collapsed, as a reader sees it.</summary>
    private static string Text(IElement element) => string.Join(' ', element.TextContent.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private async Task<UnauthorizedAccessException> RefusedAsync(Func<DashboardActions, Task> call)
    {
        // The server-side entry point of the action, in a scope authenticated as the viewer (as a circuit is).
        var app = await dashboard.AppAsync();
        await using var scope = app.Services.CreateAsyncScope();
        var authentication = (IHostEnvironmentAuthenticationStateProvider)scope.ServiceProvider.GetRequiredService<AuthenticationStateProvider>();
        authentication.SetAuthenticationState(Task.FromResult(new AuthenticationState(TestUserHandler.Principal(Viewer))));
        return await Should.ThrowAsync<UnauthorizedAccessException>(() => call(scope.ServiceProvider.GetRequiredService<DashboardActions>()));
    }

    private async Task DeadLetterAsync(string name, int count, string? queue)
    {
        if (!_queues.ContainsKey(name))
        {
            context.EnsureJobRegistered(name); // a job no Given registered: a test job
        }

        var now = context.Clock.GetUtcNow();
        for (var i = 0; i < count; i++)
        {
            var at = now.AddSeconds(-(count - i) * 3);
            bulk.Jobs.Add((await SeedAsync(name, JobState.DeadLettered, at, TimeSpan.FromSeconds(1), queue, "Simulated failure."), name, at));
        }
    }

    /// <summary>
    /// Stores an execution created at <paramref name="createdAt"/> that ran for <paramref name="duration"/> and ended in <paramref name="state"/>
    /// (Skipped and Enqueued ones never ran), straight into the storage the node starts on.
    /// </summary>
    private async Task<JobId> SeedAsync(string name, JobState state, DateTimeOffset createdAt, TimeSpan duration, string? queue = null, string? error = null)
    {
        var storage = context.SharedInMemoryStorage;
        queue ??= _queues.GetValueOrDefault(name, "default");
        var id = new JobId(Guid.CreateVersion7(createdAt));
        var ran = state is not (JobState.Skipped or JobState.Enqueued);
        await storage.EnqueueAsync(new NewJob { Id = id, JobName = name, Queue = queue, State = ran ? JobState.Enqueued : state, CreatedAt = createdAt, DueAt = createdAt });
        if (!ran)
        {
            return id;
        }

        var lease = await storage.TryAcquireAsync(new AcquireRequest { NodeId = "seed", Queues = [queue], JobNames = [name], Now = createdAt })
            ?? throw new InvalidOperationException($"The seeded execution of '{name}' was not acquired.");
        await storage.CompleteAttemptAsync(lease, new AttemptCompletion
        {
            Outcome = state == JobState.Succeeded ? AttemptOutcome.Succeeded : AttemptOutcome.Failed,
            NewState = state,
            FinishedAt = createdAt + duration,
            ExceptionType = error is null ? null : "System.InvalidOperationException",
            ExceptionMessage = error,
        });
        return id;
    }

    private void AddSlackChannel(string name)
    {
        if (_endpoints is null)
        {
            var endpoints = _endpoints = new FakeAlertEndpoints(() => context.Clock);
            context.ServiceConfiguration.Add(services => services.Replace(ServiceDescriptor.Singleton<AlertTransport>(endpoints)));
        }

        context.CronlynConfiguration.Add(cronlyn => cronlyn.AddAlerts(alerts => alerts.AddSlack(name, $"https://alerts.example.com/slack/{name}")));
    }
}
