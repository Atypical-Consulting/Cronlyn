using System.Text.RegularExpressions;
using AngleSharp.Dom;
using Bunit;
using Bunit.Rendering;
using Cronlyn.Dashboard;
using Cronlyn.Dashboard.Internal.Pages;
using Cronlyn.Specs.Steps.Security;
using Cronlyn.Specs.Steps.Shared;
using Cronlyn.Storage;
using DaisyBlazor.Charts;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Specs.Steps.Dashboard;

/// <summary>
/// DashboardOverview.feature: the Overview rendered with bUnit on the first node's services (<see cref="DashboardDriver"/>), in-memory storage,
/// fake clock. Executions that only feed counts are stored directly; those that feed Throughput finish through the engine.
/// </summary>
[Binding]
[Scope(Feature = "Dashboard overview")]
public sealed partial class DashboardOverviewSteps(CronlynTestContext context, DashboardDriver dashboard, BulkRetryState retries, SecuritySteps security)
{
    // ---------------------------------------------------------------- what storage holds

    [Given(@"^(\d+) executions of ""([^""]+)"" are running$")]
    public Task GivenRunning(int count, string name) => StoreRunningAsync(name, count);

    [Given(@"^(\d+) executions of ""([^""]+)"" are running and (\d+) wait in the queue ""([^""]+)""$")]
    public async Task GivenRunningAndWaiting(int running, string name, int waiting, string queue)
    {
        // A waiting job is claimable whatever its due time: at most `running` at a time keeps the started node from claiming the waiting ones.
        context.RegisterJob(name, job => job.MaxConcurrency = running);
        await StoreRunningAsync(name, running);
        await StoreWaitingAsync(name, waiting, queue);
    }

    [Given(@"^(\d+) executions of ""([^""]+)"" wait in the queue ""([^""]+)""$")]
    public Task GivenWaiting(int count, string name, string queue) => StoreWaitingAsync(name, count, queue);

    [Given(@"^(\d+) executions of ""([^""]+)"" succeeded$")]
    public Task GivenSucceeded(int count, string name) => StoreFinishedAsync(name, count, JobState.Succeeded);

    [Given(@"^(\d+) executions of ""([^""]+)"" succeeded and (\d+) was dead-lettered$")]
    public async Task GivenSucceededAndDeadLettered(int succeeded, string name, int dead)
    {
        context.EnsureJobRegistered(name); // the health reads dead letters per registered job: "across 1 job"
        await StoreFinishedAsync(name, succeeded, JobState.Succeeded);
        await StoreDeadLetteredAsync(name, dead, null, context.Clock.GetUtcNow());
    }

    [Given(@"^""([^""]+)"" has (\d+) dead-lettered jobs that failed with ""([^""]+)"", all (\d+) minutes ago$")]
    public async Task GivenDeadLetteredJobsThatFailedWith(string name, int count, string errorCode, int minutes)
    {
        context.EnsureJobRegistered(name);
        var at = context.Clock.GetUtcNow().AddMinutes(-minutes);
        foreach (var id in await StoreDeadLetteredAsync(name, count, errorCode, at))
        {
            retries.Jobs.Add((id, name, at));
        }
    }

    /// <summary>Stored as <see cref="IJobScheduler.PauseQueueAsync"/> stores it, at that time, without moving the clock.</summary>
    [Given(@"^the queue ""([^""]+)"" was paused by ""([^""]+)"" (\d+) hours ago with the reason ""([^""]+)""$")]
    public Task GivenTheQueueWasPaused(string queue, string user, int hours, string reason)
    {
        OpsSteps.KnowQueue(context, queue);
        return Cronlyn.Engine.QueuePauses.PauseAsync(ReplaySteps.StorageOf(context), queue, reason, user, context.Clock.GetUtcNow().AddHours(-hours));
    }

    [Given(@"^the LLM spend is ([\d.]+) EUR today and ([\d.]+) EUR yesterday$")]
    public async Task GivenTheLlmSpend(decimal today, decimal yesterday)
    {
        var storage = ReplaySteps.StorageOf(context);
        var now = context.Clock.GetUtcNow();
        await Cronlyn.Engine.LlmSpend.AddAsync(storage, "EUR", now, today);
        await Cronlyn.Engine.LlmSpend.AddAsync(storage, "EUR", now.AddDays(-1), yesterday);
    }

    /// <summary>Added once the nodes run, so that later steps may still register jobs.</summary>
    [Given(@"^the recurring job ""([^""]+)"" runs ""([^""]+)"" every (\d+) minutes, added at runtime$")]
    public void GivenARuntimeRecurringJob(string name, string jobName, int minutes)
    {
        context.EnsureJobRegistered(jobName);
        context.AfterStart.Add(() => context.Scheduler.AddOrUpdateRecurringAsync(name, jobName, new RecurringSchedule { Interval = TimeSpan.FromMinutes(minutes) }));
    }

    /// <summary>Each row at its time: enqueued and run by the node (Succeeded, or DeadLettered on its only attempt), or scheduled and cancelled.</summary>
    [Given(@"^these executions finish through the engine:$")]
    public async Task GivenTheseExecutionsFinish(DataTable table)
    {
        var rows = table.Rows.Select(r => (Job: r["job"], Outcome: Enum.Parse<JobState>(r["outcome"]), At: CronlynTestContext.ParseTime(r["at"]))).ToList();
        foreach (var name in rows.Select(r => r.Job).Distinct(StringComparer.Ordinal))
        {
            context.RegisterJob(name, job => job.Retry = RetryPolicy.Exponential(1, TimeSpan.FromSeconds(1)));
        }

        foreach (var (job, outcome, at) in rows)
        {
            await context.AdvanceToAsync(at);
            if (outcome == JobState.Cancelled)
            {
                var id = await context.Scheduler.ScheduleAsync(job, null, at.AddHours(1));
                (await context.Scheduler.CancelAsync(id)).ShouldBe(CancelResult.Cancelled);
                continue;
            }

            if (outcome == JobState.DeadLettered)
            {
                context.Runs.Throw(job, () => new InvalidOperationException("Simulated failure."));
            }

            var enqueued = await context.EnqueueAsync(job);
            await context.WaitUntilIdleAsync();
            context.Runs.SetBehaviour(job, _ => Task.CompletedTask);
            (await context.Scheduler.GetJobAsync(enqueued))!.State.ShouldBe(outcome);
        }
    }

    // ---------------------------------------------------------------- opening the page

    [When(@"^an operator opens the overview$")]
    public Task WhenAnOperatorOpensTheOverview() => dashboard.RenderAsync<Home>();

    [When(@"^a user in the role ""([^""]+)"" opens the overview$")]
    public async Task WhenAUserInTheRoleOpensTheOverview(string role)
    {
        await security.EnsureDeadLetteredAsync();
        await dashboard.BunitAsync();
        dashboard.Authorization!.SetRoles(role);
        await dashboard.RenderAsync<Home>();
    }

    /// <summary>The segmented control is a set of links: following one changes the address, which the page reloads on.</summary>
    [When(@"^an operator opens the overview at (\S+) and chooses ""([^""]+)"" in the Throughput panel$")]
    public async Task WhenAnOperatorChoosesARange(string at, string range)
    {
        await context.AdvanceToAsync(CronlynTestContext.ParseTime(at));
        var page = await dashboard.RenderAsync<Home>();
        var link = page.FindAll("[data-panel='throughput'] .seg a").Single(a => a.TextContent.Trim() == range);
        (await dashboard.BunitAsync()).Services.GetRequiredService<NavigationManager>().NavigateTo(link.GetAttribute("href")!);
        page.WaitForAssertion(() => page.Find("[data-panel='throughput'] .seg [aria-current]").TextContent.Trim().ShouldBe(range));
    }

    [When(@"^an operator clicks ""([^""]+)"" on the ""([^""]+)"" row$")]
    public async Task WhenAnOperatorClicksOnTheRow(string action, string subject)
    {
        var page = await dashboard.RenderAsync<Home>();
        await Row(subject).QuerySelectorAll(".a button").Single(b => Text(b.TextContent) == action).ClickAsync(new MouseEventArgs());
        await context.WaitUntilIdleAsync();
        page.FindAll(".alert").Select(a => a.TextContent).ShouldBeEmpty();
    }

    // ---------------------------------------------------------------- headline and tiles

    [Then(@"^the headline reads ""([^""]+)""$")]
    public void ThenTheHeadlineReads(string text) => Text(Page.Find("p.headline").TextContent).ShouldBe(text);

    [Then(@"^the headline carries no dead-lettered count$")]
    public void ThenTheHeadlineCarriesNoDeadLetteredCount() => Page.Find("p.headline").TextContent.ShouldNotContain("dead-lettered");

    [Then(@"^the KPI tiles read:$")]
    public void ThenTheKpiTilesRead(DataTable table)
    {
        Page.FindAll("a.kpi").Select(k => Text(k.QuerySelector(".l")!.TextContent)).ShouldBe(table.Rows.Select(r => r["tile"]));
        foreach (var row in table.Rows)
        {
            var tile = Tile(row["tile"]);
            (Text(tile.QuerySelector(".v")!.TextContent), Text(tile.QuerySelector(".c")!.TextContent), tile.GetAttribute("href"), tile.QuerySelector(".spl")?.TextContent)
                .ShouldBe((row["value"], row["caption"], row["link"], row["sparkline"]), $"tile {row["tile"]}");
            Sparkline(row["tile"]).ShouldNotBeNull($"tile {row["tile"]}").Instance.Data.Count.ShouldBe(row["sparkline"] == "last 7 days" ? 7 : 60);
        }
    }

    [Then(@"^the LLM spend today tile has the tooltip ""([^""]+)""$")]
    public void ThenTheLlmTileHasTheTooltip(string tooltip) => Tile("LLM spend today").QuerySelector(".v")!.GetAttribute("title").ShouldBe(tooltip);

    [Then(@"^the Succeeded tile shows ""([^""]+)"" with (no tooltip|the tooltip ""[^""]+"")$")]
    public void ThenTheSucceededTileShows(string shown, string tooltip)
    {
        var value = Tile("Succeeded").QuerySelector(".v")!;
        Text(value.TextContent).ShouldBe(shown);
        value.GetAttribute("title").ShouldBe(tooltip == "no tooltip" ? null : tooltip.Split('"')[1]);
    }

    [Then(@"^the (Dead-lettered|LLM spend today) tile shows ""([^""]+)"" and ""([^""]+)"", with no sparkline$")]
    public void ThenTheTileShowsWithNoSparkline(string name, string value, string caption)
    {
        var tile = Tile(name);
        (Text(tile.QuerySelector(".v")!.TextContent), Text(tile.QuerySelector(".c")!.TextContent)).ShouldBe((value, caption));
        tile.QuerySelector(".spl").ShouldBeNull();
        Sparkline(name).ShouldBeNull();
    }

    [Then(@"^the Running, Succeeded and Dead-lettered tiles show ""([^""]+)"" with the tooltip ""([^""]+)""$")]
    public void ThenTheCountTilesShow(string value, string tooltip)
    {
        foreach (var name in new[] { "Running", "Succeeded", "Dead-lettered" })
        {
            var shown = Tile(name).QuerySelector(".v")!;
            (Text(shown.TextContent), shown.GetAttribute("title")).ShouldBe((value, tooltip), name);
            Sparkline(name).ShouldBeNull(name);
        }
    }

    // ---------------------------------------------------------------- Needs attention

    [Then(@"^the ""Needs attention"" panel says ""([^""]+)"" and ""([^""]+)""$")]
    public void ThenTheNeedsAttentionPanelSays(string first, string second)
    {
        Page.FindAll("section.att .arow").ShouldBeEmpty();
        var empty = Text(Page.Find("section.att .empty").TextContent);
        empty.ShouldStartWith(first, Case.Sensitive);
        empty.ShouldEndWith(second, Case.Sensitive);
    }

    [Then(@"^the ""Needs attention"" panel lists ""([^""]+)"" but not ""([^""]+)""$")]
    public void ThenTheNeedsAttentionPanelListsButNot(string listed, string hidden)
    {
        var targets = Page.FindAll("section.att .arow").Select(r => r.GetAttribute("data-target")).ToList();
        targets.ShouldContain(listed);
        targets.ShouldNotContain(hidden);
        Page.Find("section.att").TextContent.ShouldNotContain(hidden);
    }

    [Then(@"^the ""Needs attention"" panel does not list ""([^""]+)""$")]
    public void ThenTheNeedsAttentionPanelDoesNotList(string subject)
        => Page.WaitForAssertion(() => Page.FindAll("section.att .arow").Select(r => r.GetAttribute("data-target")).ShouldNotContain(subject));

    [Then(@"^the ""Needs attention"" rows read, in this order:$")]
    public void ThenTheNeedsAttentionRowsRead(DataTable table)
        => Page.FindAll("section.att .arow").Select(r =>
            (Text(r.QuerySelector(".rb")!.TextContent), Text(r.QuerySelector(".m")!.TextContent), Text(r.QuerySelector(".a")!.TextContent), r.QuerySelector(".rb")!.GetAttribute("href")))
            .ShouldBe(table.Rows.Select(r => (r["subject"], r["meta"], r["action"], (string?)r["link"])));

    [Then(@"^the ""([^""]+)"" row shows ""([^""]+)"" and no ""([^""]+)"" button$")]
    public void ThenTheRowShowsAndNoButton(string subject, string text, string button)
    {
        var row = Row(subject);
        Text(row.QuerySelector(".a")!.TextContent).ShouldBe(text);
        row.QuerySelectorAll("button").ShouldNotContain(b => Text(b.TextContent) == button);
    }

    [Then(@"^the ""([^""]+)"" row shows no ""([^""]+)"" button$")]
    public void ThenTheRowShowsNoButton(string subject, string button)
        => Row(subject).QuerySelectorAll("button").ShouldNotContain(b => Text(b.TextContent) == button);

    [Then(@"^the ""([^""]+)"" row no longer offers ""([^""]+)""$")]
    public void ThenTheRowNoLongerOffers(string subject, string action)
        => Page.WaitForAssertion(() => Page.FindAll($"section.att .arow[data-target='{subject}'] button").ShouldNotContain(b => b.TextContent.Contains(action, StringComparison.Ordinal)));

    [Then(@"^retrying the dead-lettered ""([^""]+)"" jobs and resuming the queue ""([^""]+)"" as that user on the server are both refused$")]
    public async Task ThenBothActionsAreRefused(string name, string queue)
    {
        var actions = (await dashboard.BunitAsync()).Services.GetRequiredService<DashboardActions>();
        await Should.ThrowAsync<UnauthorizedAccessException>(() => actions.RetryManyAsync(new JobFilter { JobName = name, State = JobState.DeadLettered }));
        await Should.ThrowAsync<UnauthorizedAccessException>(() => actions.ResumeQueueAsync(queue));
        (await context.JobStorage.CountJobsAsync(new JobQuery { JobName = name, States = [JobState.DeadLettered] })).ShouldBe(retries.Jobs.Count);
        (await context.Scheduler.GetQueuesAsync()).Single(q => q.Name == queue).IsPaused.ShouldBeTrue();
    }

    [Then(@"^both refusals are recorded in the audit log with the user's identity$")]
    public async Task ThenBothRefusalsAreAudited()
        => (await context.JobStorage.QueryAuditAsync(new AuditQuery { Actor = DashboardDriver.Operator })).Items
            .Select(e => (e.Action, e.Source, e.Succeeded)).ShouldBe([("resume-queue", DashboardActions.Source, false), ("retry", DashboardActions.Source, false)], ignoreOrder: true);

    [Then(@"^(\d+) ""([^""]+)"" jobs are replayed with a fresh retry budget$")]
    public async Task ThenJobsAreReplayed(int count, string name)
    {
        retries.Jobs.Where(j => j.Name == name).Count().ShouldBe(count);
        foreach (var (id, _, _) in retries.Jobs)
        {
            await BulkRetrySteps.AssertReplayedAsync(context, id);
        }
    }

    [Then(@"^the queue ""([^""]+)"" is not paused$")]
    public async Task ThenTheQueueIsNotPaused(string queue) => (await context.Scheduler.GetQueuesAsync()).Single(q => q.Name == queue).IsPaused.ShouldBeFalse();

    [Then(@"^the audit log records ""([^""]+)"" of ""([^""]+)"" by the operator$")]
    public async Task ThenTheAuditLogRecords(string action, string target)
    {
        var entry = (await context.JobStorage.QueryAuditAsync(new AuditQuery { Target = target, Action = action })).Items.ShouldHaveSingleItem();
        (entry.Actor, entry.Source, entry.Succeeded).ShouldBe((DashboardDriver.Operator, DashboardActions.Source, true));
    }

    [Then(@"^the ""Needs attention"" panel lists ""([^""]+)"" about ""([^""]+)"" with a ""([^""]+)"" link to ""([^""]+)""$")]
    public void ThenTheNeedsAttentionPanelListsTheApproval(string subject, string target, string action, string link)
    {
        var row = Page.FindAll("section.att .arow[data-health='Approval']").ShouldHaveSingleItem();
        (Text(row.QuerySelector(".rb")!.TextContent), row.GetAttribute("data-target"), row.QuerySelector(".rb")!.GetAttribute("href")).ShouldBe((subject, target, link));
        var review = row.QuerySelector(".a a").ShouldNotBeNull();
        (Text(review.TextContent), review.GetAttribute("href")).ShouldBe((action, link));
    }

    // ---------------------------------------------------------------- Throughput

    [Then(@"^the Throughput panel says ""([^""]+)""$")]
    public void ThenTheThroughputPanelSays(string text)
    {
        Text(Page.Find("[data-panel='throughput']").TextContent).ShouldContain(text);
        Page.FindComponents<BarChart>().ShouldBeEmpty();
    }

    [Then(@"^the Throughput panel says ""([^""]+)"" and the page's address carries ""([^""]+)""$")]
    public async Task ThenTheThroughputPanelSaysAndTheAddressCarries(string caption, string query)
    {
        Text(Page.Find("[data-panel='throughput'] .sub").TextContent).ShouldBe(caption);
        new Uri((await dashboard.BunitAsync()).Services.GetRequiredService<NavigationManager>().Uri).Query.ShouldContain(query);
    }

    [Then(@"^its chart has (\d+) bars, the last labelled ""([^""]+)""$")]
    public void ThenItsChartHasBars(int bars, string last)
    {
        var chart = Page.FindComponent<BarChart>().Instance;
        chart.Stacked.ShouldBeTrue();
        chart.Labels.ShouldNotBeNull().Count.ShouldBe(bars);
        chart.Labels![^1].ShouldBe(last);
        chart.Series.ShouldNotBeNull().ShouldAllBe(s => s.Data.Count == bars);
    }

    [Then(@"^the last bar stacks (\d+) Succeeded, (\d+) ""Skipped, expired, cancelled"" and (\d+) Dead-lettered$")]
    public void ThenTheLastBarStacks(int succeeded, int other, int dead)
        => Page.FindComponent<BarChart>().Instance.Series!.Select(s => (s.Name, s.Data[^1]))
            .ShouldBe([("Succeeded", (double)succeeded), ("Skipped, expired, cancelled", other), ("Dead-lettered", dead)]);

    [Then(@"^the bars hold (\d+) executions in all$")]
    public void ThenTheBarsHold(int total) => Page.FindComponent<BarChart>().Instance.Series!.Sum(s => s.Data.Sum()).ShouldBe(total);

    // ---------------------------------------------------------------- Next runs

    [Then(@"^the ""Next runs"" rows read, in this order:$")]
    public void ThenTheNextRunsRowsRead(DataTable table)
        => Page.FindAll("[data-panel='next-runs'] .srow").Select(r => (
                Text(r.QuerySelector("a")!.TextContent),
                Text(r.QuerySelector(".w")!.TextContent),
                r.GetAttribute("title"),
                Text(r.QuerySelector(".when > span")!.TextContent),
                Text(r.QuerySelector(".when small")?.TextContent ?? "")))
            .ShouldBe(table.Rows.Select(r => (r["job"], r["schedule"], (string?)r["tooltip"], r["next"], r["date"])));

    [Then(@"^each job name links to its job page$")]
    public void ThenEachJobNameLinksToItsJobPage()
        => Page.FindAll("[data-panel='next-runs'] .srow a").ShouldAllBe(a => a.GetAttribute("href") == "jobs/" + a.TextContent.Trim());

    [Then(@"^the panel links ""([^""]+)"" to ""([^""]+)""$")]
    public void ThenThePanelLinks(string text, string href)
    {
        var link = Page.FindAll("[data-panel='next-runs'] .ph a").Single(a => Text(a.TextContent) == text);
        link.GetAttribute("href").ShouldBe(href);
    }

    // ---------------------------------------------------------------- Queues

    [Then(@"^the Queues panel says ""([^""]+)"" and links ""([^""]+)"" to ""([^""]+)""$")]
    public void ThenTheQueuesPanelSays(string sub, string text, string href)
    {
        var panel = Page.Find("[data-panel='queues']");
        Text(panel.QuerySelector(".sub")!.TextContent).ShouldBe(sub);
        panel.QuerySelectorAll(".ph a").Single(a => Text(a.TextContent) == text).GetAttribute("href").ShouldBe(href);
    }

    [Then(@"^its rows read:$")]
    public void ThenItsRowsRead(DataTable table)
        => Page.FindAll("[data-panel='queues'] tr[data-queue]").Select(r => (
                r.GetAttribute("data-queue"),
                Text(r.QuerySelector("[data-queue-status]")!.TextContent),
                Text(r.QuerySelector("[data-queue-pause]")?.TextContent ?? ""),
                Text(r.QuerySelector("[data-queue-waiting]")!.TextContent),
                Text(r.QuerySelector(".row-actions")!.TextContent).Split(' ')[0]))
            .ShouldBe(table.Rows.Select(r => ((string?)r["queue"], r["status"], r["detail"], r["waiting"], r["action"])));

    // ---------------------------------------------------------------- helpers

    private IRenderedComponent<ContainerFragment> Page => dashboard.Page ?? throw new InvalidOperationException("The overview is not open.");

    private IElement Tile(string label) => Page.FindAll("a.kpi").Single(k => Text(k.QuerySelector(".l")!.TextContent) == label);

    private IRenderedComponent<Sparkline>? Sparkline(string label)
    {
        var kpi = label switch { "Dead-lettered" => "DeadLettered", "LLM spend today" => "LlmSpend", _ => label };
        return Page.FindComponents<Sparkline>().SingleOrDefault(s => s.Instance.Class == "kpi-spark-" + kpi);
    }

    private IElement Row(string subject) => Page.Find($"section.att .arow[data-target='{subject}']");

    private async Task StoreRunningAsync(string name, int count)
    {
        var storage = ReplaySteps.StorageOf(context);
        var now = context.Clock.GetUtcNow();
        for (var i = 0; i < count; i++)
        {
            var id = new JobId(Guid.CreateVersion7(now));
            await storage.EnqueueAsync(new NewJob { Id = id, JobName = name, State = JobState.Enqueued, Queue = ReplaySteps.Held, CreatedAt = now, DueAt = now });
            (await storage.TryAcquireAsync(new AcquireRequest { NodeId = "spec-node", Queues = [ReplaySteps.Held], JobNames = [name], Now = now })).ShouldNotBeNull().Job.Id.ShouldBe(id);
        }
    }

    /// <summary>Waiting in their queue: no node claims them while their job is unregistered or at its <c>MaxConcurrency</c>.</summary>
    private async Task StoreWaitingAsync(string name, int count, string queue)
    {
        var now = context.Clock.GetUtcNow();
        await ReplaySteps.StorageOf(context).EnqueueBatchAsync([.. Enumerable.Range(0, count).Select(_ =>
            new NewJob { Id = new JobId(Guid.CreateVersion7(now)), JobName = name, State = JobState.Enqueued, Queue = queue, CreatedAt = now, DueAt = now })]);
    }

    /// <summary>Stored already finished, in one batch: the counts are what the overview reads.</summary>
    private async Task StoreFinishedAsync(string name, int count, JobState state)
    {
        var now = context.Clock.GetUtcNow();
        await ReplaySteps.StorageOf(context).EnqueueBatchAsync([.. Enumerable.Range(0, count).Select(_ =>
            new NewJob { Id = new JobId(Guid.CreateVersion7(now)), JobName = name, State = state, Queue = ReplaySteps.Held, CreatedAt = now, DueAt = now })]);
    }

    /// <summary>Each one attempt that failed with <paramref name="errorCode"/> and dead-lettered the job at <paramref name="at"/>.</summary>
    private async Task<List<JobId>> StoreDeadLetteredAsync(string name, int count, string? errorCode, DateTimeOffset at)
    {
        var storage = ReplaySteps.StorageOf(context);
        var ids = new List<JobId>();
        for (var i = 0; i < count; i++)
        {
            var id = new JobId(Guid.CreateVersion7(at));
            await storage.EnqueueAsync(new NewJob { Id = id, JobName = name, State = JobState.Enqueued, Queue = ReplaySteps.Held, CreatedAt = at, DueAt = at });
            var lease = (await storage.TryAcquireAsync(new AcquireRequest { NodeId = "spec-node", Queues = [ReplaySteps.Held], JobNames = [name], Now = at })).ShouldNotBeNull();
            var completion = new AttemptCompletion { Outcome = AttemptOutcome.Failed, NewState = JobState.DeadLettered, FinishedAt = at, ErrorCode = errorCode, ExceptionMessage = "Simulated failure." };
            (await storage.CompleteAttemptAsync(lease, completion)).ShouldBeTrue();
            ids.Add(id);
        }

        context.LastJobId = ids[^1];
        return ids;
    }

    /// <summary>The text as a reader sees it: runs of white space as one space.</summary>
    private static string Text(string html) => Spaces().Replace(html, " ").Trim();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}
