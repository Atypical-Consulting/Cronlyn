using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Bunit;
using Bunit.Rendering;
using Cronlyn.Dashboard;
using Cronlyn.Dashboard.Internal;
using Cronlyn.Dashboard.Internal.Pages;
using Cronlyn.Specs.Steps.Shared;
using Cronlyn.Storage;
using DaisyBlazor;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Specs.Steps.Dashboard;

/// <summary>
/// DashboardRuns.feature: the Runs and Dead letters pages (<see cref="RunsPage"/>) through bUnit, on a client-mode node (no worker runs a job
/// the page retried, so it stays Enqueued) and in-memory storage written through the SPI. A bulk run is held at its second page by
/// <see cref="StorageProbe.BeforeQueryJobs"/> until the next step, so a step can click Stop between two pages.
/// </summary>
[Binding]
public sealed partial class DashboardRunsSteps(CronlynTestContext context, DashboardDriver dashboard)
{
    private const string Viewer = "viewer@example.com;viewer";

    private readonly List<string> _seen = [];
    private readonly List<(string Text, bool Complete)> _toasts = [];
    private readonly Dictionary<string, List<JobId>> _seeded = [];
    private string _role = "operator";
    private int _roles;
    private int _seq;
    private string? _lastName;
    private Task? _run;
    private TaskCompletionSource? _release;
    private Exception? _refusal;

    private StorageProbe Probe => (StorageProbe)(object)context.ProbedStorage;

    private InMemoryJobStorage Storage => context.SharedInMemoryStorage;

    // ---------------------------------------------------------------- the user and the clock

    [Given(@"^the dashboard clock reads (\S+)$")]
    public void GivenTheDashboardClockReads(string time)
    {
        context.ClientMode = true;
        context.SetCurrentTime(CronlynTestContext.ParseTime(time));
    }

    [Given(@"^a dashboard user with ""([^""]+)""(?: only)?$")]
    public void GivenADashboardUserWith(string permissions)
    {
        var role = _role = $"runs-{++_roles}";
        var granted = permissions.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Aggregate(CronlynPermissions.None, (all, name) => all | CronlynAuthorization.Parse(name)!.Value);
        context.ConfigureSecurity(s => s.MapRole(role, granted));
    }

    [Given(@"^a dashboard user in the role ""([^""]+)""$")]
    public void GivenADashboardUserInTheRole(string role) => _role = role;

    // ---------------------------------------------------------------- executions

    [Given(@"^(\d+) (succeeded|dead-lettered|enqueued|cancelled) executions of ""([^""]+)""((?:, created one second apart| created the day before| with the exception ""[^""]+"")?)$")]
    public async Task GivenExecutionsOf(int count, string state, string name, string how)
    {
        var ids = _seeded.TryGetValue(state, out var list) ? list : _seeded[state] = [];
        var start = context.Clock.GetUtcNow().AddDays(-1);
        var exception = Inner(how);
        for (var i = 0; i < count; i++)
        {
            var at = how == " created the day before" ? start.AddSeconds(i) : Next();
            ids.Add(exception.Length > 0
                ? await DeadLetterAsync(name, "default", at, null, exception, "The call failed.")
                : await ExecutionSeed.AddAsync(Storage, name, State(state), at));
        }
    }

    [Given(@"^(\d+) dead-lettered executions of ""([^""]+)"" and (\d+) of ""([^""]+)"", each with the exception ""([^""]+)""$")]
    public async Task GivenDeadLettersOfTwoJobs(int count, string name, int otherCount, string other, string exception)
    {
        await DeadLettersAsync(count, name, "default", null, exception);
        await DeadLettersAsync(otherCount, other, "default", null, exception);
    }

    [Given(@"^(\d+) dead-lettered executions of ""([^""]+)"" in the queue ""([^""]+)"" and (\d+) of ""([^""]+)"" in the queue ""([^""]+)"", each with the exception ""([^""]+)""$")]
    public async Task GivenDeadLettersInTwoQueues(int count, string name, string queue, int otherCount, string other, string otherQueue, string exception)
    {
        await DeadLettersAsync(count, name, queue, null, exception);
        await DeadLettersAsync(otherCount, other, otherQueue, null, exception);
    }

    [Given(@"^(\d+) dead-lettered executions of ""([^""]+)"" with the code ""([^""]+)""$")]
    public Task GivenDeadLettersWithTheCode(int count, string name, string code) => DeadLettersAsync(count, name, "default", code, "Cronlyn.CronlynException");

    [Given(@"^these dead-lettered executions:$")]
    public async Task GivenTheseDeadLetteredExecutions(DataTable table)
    {
        var created = table.ContainsColumn("created at");
        foreach (var row in table.Rows)
        {
            var at = ExecutionSeed.Time(context, row["dead-lettered at"]);
            await DeadLetterAsync(
                row["job"], row["queue"], at, row["error code"] is { Length: > 0 } code ? code : null, row["exception type"], row["message"],
                created ? ExecutionSeed.Time(context, row["created at"]) : null);
        }
    }

    [Given(@"^a succeeded execution of ""([^""]+)"" for the tenant ""([^""]+)"" and one of ""([^""]+)"" for the tenant ""([^""]+)""$")]
    public async Task GivenExecutionsForTwoTenants(string name, string tenant, string other, string otherTenant)
    {
        foreach (var (job, owner) in new[] { (name, tenant), (other, otherTenant) })
        {
            _seeded[job] = [await ExecutionSeed.AddAsync(Storage, job, JobState.Succeeded, Next(), new ExecutionSeed.Run { Tenant = owner, Attempts = 1 })];
        }
    }

    /// <summary>A rule that lets a job without a tenant through, as a tenant rule often does: only the tenant check can hide a job.</summary>
    [Given(@"^an Authorize rule lets the role ""([^""]+)"" see only the tenant ""([^""]+)""$")]
    public void GivenAnAuthorizeRuleLetsTheRoleSeeOnlyTheTenant(string role, string tenant)
        => context.ConfigureSecurity(s => s.Authorize((user, _, job) => !user.IsInRole(role) || job.Tenant is not { } t || t == tenant));

    // ---------------------------------------------------------------- opening and acting

    /// <summary>The side sheet the router shows over the page for <c>?run=</c> (bUnit renders the page alone, so the sheet is rendered on its own).</summary>
    [When(@"^the user opens ""/cronlyn/runs\?run="" followed by the id of the ""([^""]+)"" execution$")]
    public async Task WhenTheUserOpensTheSheetOf(string name)
    {
        var id = _seeded[name].Single();
        var bunit = await dashboard.BunitAsync();
        dashboard.Authorization!.SetAuthorized(DashboardDriver.Operator).SetRoles(_role);
        Navigation(bunit).NavigateTo($"runs?run={id}");
        await dashboard.RenderAsync<ExecutionSheet>((nameof(ExecutionSheet.Id), id.ToString()));
    }

    [Then(@"^the execution sheet says ""([^""]+)""$")]
    public void ThenTheExecutionSheetSays(string text)
        => Page.WaitForAssertion(() => Normalized(Page.Find("[data-execution-sheet] [role=status]").TextContent).ShouldBe(text));

    [When(@"^the user opens ""([^""]+)""$")]
    public Task WhenTheUserOpens(string address) => OpenAsync(address);

    [When(@"^the user opens ""([^""]+)"" and clicks ""([^""]+)""$")]
    public async Task WhenTheUserOpensAndClicks(string address, string label)
    {
        await OpenAsync(address);
        await ClickAsync(Button(label));
    }

    [When(@"^the user opens ""([^""]+)"" and ticks both rows$")]
    public async Task WhenTheUserOpensAndTicksBothRows(string address)
    {
        await OpenAsync(address);
        Page.FindAll("tr[data-job-id] input[type=checkbox]").Count.ShouldBe(2);
        for (var i = 0; i < 2; i++)
        {
            Page.FindAll("tr[data-job-id] input[type=checkbox]")[i].Change(true);
        }
    }

    [When(@"^the user opens ""([^""]+)"" and ticks the box that selects every row shown$")]
    public async Task WhenTheUserOpensAndSelectsEveryRowShown(string address)
    {
        await OpenAsync(address);
        Page.Find("thead input[type=checkbox]").Change(true);
    }

    [When(@"^the user opens ""([^""]+)"", selects every row shown, then (?:all \d+ that match|every match), and clicks ""([^""]+)"" in the selection bar$")]
    public async Task WhenTheUserSelectsEveryMatchAndClicks(string address, string label)
    {
        await WhenTheUserOpensAndSelectsEveryRowShown(address);
        await Page.Find(".selbar button.link").ClickAsync(new MouseEventArgs());
        await ClickAsync(Button(label, ".selbar"));
    }

    [When(@"^the user picks the queue ""([^""]+)"" and the creation range (\S+) to (\S+) in the filter bar$")]
    public async Task WhenTheUserPicksTheQueueAndTheCreationRange(string queue, string from, string to)
    {
        await OpenAsync("/cronlyn/runs");
        Page.Find("select[name=queue]").Change(queue);
        Page.Find("input[name=from]").Change(from);
        Page.Find("input[name=to]").Change(to);
    }

    [When(@"^the user follows ""Older"" twice$")]
    public async Task WhenTheUserFollowsOlderTwice()
    {
        await FinishRunAsync();
        for (var i = 0; i < 2; i++)
        {
            var before = Rows().First();
            Navigation(await dashboard.BunitAsync()).NavigateTo(Page.Find("a[rel=next]").GetAttribute("href")!);
            Page.WaitForAssertion(() => Rows().First().ShouldNotBe(before));
            _seen.AddRange(Rows());
        }
    }

    [When(@"^the user clicks ""([^""]+)""$")]
    public async Task WhenTheUserClicks(string label)
    {
        await FinishRunAsync();
        var target = Page.FindAll("button, a").Where(e => Normalized(e.TextContent) == label).ShouldHaveSingleItem();
        await ClickAsync(target);
    }

    [When(@"^the user clicks ""([^""]+)"" in the selection bar$")]
    public async Task WhenTheUserClicksInTheSelectionBar(string label)
    {
        await FinishRunAsync();
        await ClickAsync(Button(label, ".selbar"));
    }

    [When(@"^the user clicks ""([^""]+)"" on the group ""([^""]+)""$")]
    public async Task WhenTheUserClicksOnTheGroup(string label, string error)
    {
        await FinishRunAsync();
        await ClickAsync(Button(label, $"tr[data-error='{error}']"));
    }

    [When(@"^the user clicks ""([^""]+)"" in the toast$")]
    public async Task WhenTheUserClicksInTheToast(string action)
    {
        await FinishRunAsync();
        var toast = (await SnackbarAsync()).Shown.Last(m => m.Options.Action == action);
        await Page.InvokeAsync(() => toast.Options.OnAction!());
    }

    [When(@"^the user clicks ""Stop"" once the toast reads ""([^""]+)""$")]
    public async Task WhenTheUserClicksStopOnceTheToastReads(string text)
    {
        (_run is not null).ShouldBeTrue("No bulk run is in progress.");
        Page.WaitForAssertion(() => Normalized(Page.Find(".bulk-toast span").TextContent).ShouldBe(text));
        await Page.Find(".bulk-toast button").ClickAsync(new MouseEventArgs());
        await FinishRunAsync();
    }

    [When(@"^the user's circuit calls the bulk retry of the dead letters of ""([^""]+)"" directly$")]
    public async Task WhenTheCircuitCallsTheBulkRetryDirectly(string name)
    {
        await FinishRunAsync();
        var actions = (await dashboard.BunitAsync()).Services.GetRequiredService<DashboardActions>();
        var ids = (await JobsOfAsync(name)).Select(j => j.Id).ToList();
        _refusal = await Should.ThrowAsync<UnauthorizedAccessException>(() => actions.ChangeAsync(BulkKind.Retry, ids));
    }

    // ---------------------------------------------------------------- the list

    [Then(@"^the page title is ""([^""]+)"" with the line ""([^""]+)""$")]
    public async Task ThenThePageTitleIs(string title, string line)
    {
        await FinishRunAsync();
        Normalized(Page.Find("h1").TextContent).ShouldBe(title);
        Normalized(Page.Find(".page-sub").TextContent).ShouldBe(line);
    }

    [Then(@"^the rows are ""([^""]+)"" then ""([^""]+)""$")]
    public void ThenTheRowsAre(string first, string second)
        => Page.WaitForAssertion(() => Page.FindAll("tr[data-job-id]").Select(JobOf).ShouldBe([first, second]));

    [Then(@"^the ""([^""]+)"" row shows the state ""([^""]+)""((?: with the code ""[^""]+"")?), the queue ""([^""]+)"", the attempt ""(\d+)"", created ""([^""]+)"" and the duration ""([^""]+)""$")]
    public void ThenTheRowShows(string name, string state, string code, string queue, string attempt, string created, string duration)
    {
        var row = Row(name);
        Normalized(row.QuerySelector("td[data-label=State] .chip")!.TextContent).ShouldBe(state);
        (row.QuerySelector("td[data-label=State] code")?.TextContent.Trim() ?? "").ShouldBe(Inner(code));
        Cell(row, "Queue").ShouldBe(queue);
        Cell(row, "Attempt").ShouldBe(attempt);
        Cell(row, "Created").ShouldBe(created);
        Cell(row, "Duration").ShouldBe(duration);
    }

    [Then(@"^the job name ""([^""]+)"" links to ""([^""]+)""$")]
    public void ThenTheJobNameLinksTo(string name, string address)
        => Address(Row(name).QuerySelector("td[data-label=Job] > a")!.GetAttribute("href")!).ShouldBe(address);

    [Then(@"^the execution id of ""([^""]+)"" reads its first 8 and last 4 characters joined by ""…"" and links to ""([^""]+)"" followed by its id$")]
    public void ThenTheExecutionIdReads(string name, string prefix)
    {
        var row = Row(name);
        var id = row.GetAttribute("data-job-id")!;
        var link = row.QuerySelector("a.id")!;
        link.TextContent.Trim().ShouldBe($"{id[..8]}…{id[^4..]}");
        link.GetAttribute("title").ShouldBe(id);
        Address(link.GetAttribute("href")!).ShouldBe(prefix + id);
    }

    [Then(@"^the tab ""([^""]+)"" shows ""([^""]+)""((?: with the tooltip ""[^""]+""| with no tooltip)?)((?: and links to ""[^""]+"")?)$")]
    public void ThenTheTabShows(string label, string count, string tooltip, string links)
    {
        var tab = Tab(label);
        var number = tab.QuerySelector(".num").ShouldNotBeNull($"The tab {label} shows no count.");
        number.TextContent.Trim().ShouldBe(count);
        if (tooltip == " with no tooltip")
        {
            number.HasAttribute("title").ShouldBeFalse();
        }
        else if (tooltip.Length > 0)
        {
            number.GetAttribute("title").ShouldBe(Inner(tooltip));
        }

        if (links.Length > 0)
        {
            Address(tab.GetAttribute("href")!).ShouldBe(Inner(links));
        }
    }

    [Then(@"^the tab ""([^""]+)"" links to ""([^""]+)""$")]
    public void ThenTheTabLinksTo(string label, string address) => Address(Tab(label).GetAttribute("href")!).ShouldBe(address);

    [Then(@"^no state tab shows a count$")]
    public void ThenNoStateTabShowsACount()
    {
        Page.FindAll("nav.states a").Count.ShouldBe(9);
        Page.FindAll("nav.states .num").ShouldBeEmpty();
    }

    [Then(@"^the address is ""([^""]+)""$")]
    public async Task ThenTheAddressIs(string address) => Address(Navigation(await dashboard.BunitAsync()).Uri).ShouldBe(address);

    [Then(@"^only the execution created at (\S+) is listed$")]
    public async Task ThenOnlyTheExecutionCreatedAtIsListed(string time)
    {
        var at = ExecutionSeed.Time(context, time);
        var expected = (await AllJobsAsync()).Where(j => j.CreatedAt == at).ShouldHaveSingleItem().Id.ToString();
        Page.WaitForAssertion(() => Rows().ShouldBe([expected]));
    }

    [Then(@"^a viewer with ""jobs:read"" who opens that address sees the same execution only$")]
    public async Task ThenAViewerSeesTheSameExecution()
    {
        dashboard.UseViewerAndAdmin(CronlynPermissions.JobsRead);
        var response = await dashboard.GetAsync(Address(Navigation(await dashboard.BunitAsync()).Uri), Viewer);
        response.StatusCode.ShouldBe(System.Net.HttpStatusCode.OK);
        var document = new HtmlParser().ParseDocument(await response.Content.ReadAsStringAsync());
        document.QuerySelectorAll("tr[data-job-id]").Select(r => r.GetAttribute("data-job-id")).ShouldBe(Rows());
        document.QuerySelectorAll("tr[data-job-id] input[type=checkbox]").ShouldBeEmpty();
    }

    [Then(@"^(\d+) rows are listed and the footer reads ""([^""]+)""$")]
    public async Task ThenRowsAreListedAndTheFooterReads(int count, string footer)
    {
        await FinishRunAsync();
        Page.WaitForAssertion(() => Rows().Count.ShouldBe(count));
        Footer().ShouldBe(footer);
        _seen.AddRange(Rows());
    }

    [Then(@"^(\d+) rows are listed and there is no ""Older"" link$")]
    public void ThenRowsAreListedAndThereIsNoOlderLink(int count)
    {
        Rows().Count.ShouldBe(count);
        Page.FindAll("a[rel=next]").ShouldBeEmpty();
    }

    [Then(@"^the (\d+) executions were each listed once$")]
    public async Task ThenTheExecutionsWereEachListedOnce(int count)
    {
        _seen.Count.ShouldBe(count);
        _seen.ShouldBe((await AllJobsAsync()).Select(j => j.Id.ToString()), ignoreOrder: true);
    }

    [Then(@"^only the ""([^""]+)"" execution is listed$")]
    public void ThenOnlyTheExecutionIsListed(string name)
        => Page.WaitForAssertion(() => Page.FindAll("tr[data-job-id]").Select(JobOf).ShouldBe([name]));

    [Then(@"^the footer reads ""([^""]+)""$")]
    public void ThenTheFooterReads(string footer) => Footer().ShouldBe(footer);

    // ---------------------------------------------------------------- dead letters

    [Then(@"^the segmented control shows ""([^""]+)"" as current and ""([^""]+)"" linking to ""([^""]+)""$")]
    public void ThenTheSegmentedControlShows(string current, string other, string address)
    {
        var links = Page.FindAll("nav.seg a");
        links.Where(a => a.HasAttribute("aria-current")).Select(a => a.TextContent.Trim()).ShouldBe([current]);
        Address(links.Single(a => a.TextContent.Trim() == other).GetAttribute("href")!).ShouldBe(address);
    }

    [Then(@"^the banner reads ""([^""]+)"" with the button ""([^""]+)""$")]
    public void ThenTheBannerReads(string text, string button)
    {
        Normalized(Page.Find(".retryall .msg").TextContent).ShouldBe(text);
        Normalized(Page.Find(".retryall button").TextContent).ShouldBe(button);
    }

    [Then(@"^the groups are, in this order:$")]
    public void ThenTheGroupsAre(DataTable table)
    {
        var groups = Page.FindAll("tr[data-error]").Select(row => (
            Error: row.QuerySelector("code")!.TextContent.Trim(),
            Executions: Cell(row, "Executions"),
            Jobs: string.Join(", ", row.QuerySelectorAll("td[data-label=Jobs] a").Select(a => a.TextContent.Trim())),
            Why: Normalized(row.QuerySelector(".why")?.TextContent ?? ""),
            Since: Cell(row, "Since"),
            Action: Normalized(row.QuerySelector("button")?.TextContent ?? ""))).ToList();
        groups.ShouldBe(table.Rows.Select(r => (r["error"], r["executions"], r["jobs"], r["why"], r["since"], r["action"])));
    }

    [Then(@"^the error ""([^""]+)"" has the tooltip ""([^""]+)""$")]
    public void ThenTheErrorHasTheTooltip(string error, string tooltip)
        => Page.Find($"tr[data-error='{error}'] code").GetAttribute("title").ShouldBe(tooltip);

    [Then(@"^the group ""([^""]+)"" lists the job ""([^""]+)"" only, with no execution count, and its button reads ""([^""]+)""$")]
    public void ThenTheGroupListsTheJobOnly(string error, string name, string button)
    {
        var row = Page.Find($"tr[data-error='{error}']");
        row.QuerySelectorAll("td[data-label=Jobs] a").Select(a => a.TextContent.Trim()).ShouldBe([name]);
        row.QuerySelector("td[data-label=Executions]").ShouldBeNull();
        Normalized(row.QuerySelector("button")!.TextContent).ShouldBe(button);
    }

    [Then(@"^the group ""([^""]+)"" has no ""Retry"" button$")]
    public void ThenTheGroupHasNoRetryButton(string error) => Page.Find($"tr[data-error='{error}']").QuerySelectorAll("button").ShouldBeEmpty();

    // ---------------------------------------------------------------- selection, toasts and states

    [Then(@"^the selection bar reads ""([^""]+)""((?: with the buttons .+| with the link ""[^""]+"")?)$")]
    public void ThenTheSelectionBarReads(string text, string more)
    {
        Normalized(Page.Find(".selbar b").TextContent).ShouldBe(text);
        if (more.StartsWith(" with the buttons", StringComparison.Ordinal))
        {
            Page.FindAll(".selbar .sp button").Select(b => Normalized(b.TextContent)).ShouldBe(Quoted().Matches(more).Select(m => m.Groups[1].Value));
        }
        else if (more.Length > 0)
        {
            Normalized(Page.Find(".selbar button.link").TextContent).ShouldBe(Inner(more));
        }
    }

    [Then(@"^the toast reads ""([^""]+)""((?: with the button ""[^""]+"")?)$")]
    public async Task ThenTheToastReads(string message, string button)
    {
        await FinishRunAsync();
        var toast = ((await SnackbarAsync()).Shown is [.., var last] ? last : null).ShouldNotBeNull("No toast was shown.");
        toast.Message.ShouldBe(message);
        toast.Options.Action.ShouldBe(button.Length > 0 ? Inner(button) : null);
    }

    [Then(@"^the toast showed (.+), each with its progress bar and a ""Stop"" button$")]
    public async Task ThenTheToastShowed(string texts)
    {
        await FinishRunAsync();
        var expected = Quoted().Matches(texts).Select(m => m.Groups[1].Value).ToList();
        List<string> shown;
        lock (_toasts)
        {
            shown = [.. _toasts.Where(t => t.Complete).Select(t => t.Text).Distinct()];
        }

        shown.Where(expected.Contains).ShouldBe(expected, $"Progress shown: {string.Join(" | ", shown)}");
    }

    [Then(@"^the (\d+) executions of ""([^""]+)""((?: and ""[^""]+"")?) are (?:still )?""(\w+)""((?: with a fresh retry budget)?)$")]
    public async Task ThenTheExecutionsAre(int count, string name, string and, string state, string fresh)
    {
        await FinishRunAsync();
        _lastName = name;
        var jobs = (await JobsOfAsync(name)).Concat(and.Length > 0 ? await JobsOfAsync(Inner(and)) : []).ToList();
        jobs.Count.ShouldBe(count);
        jobs.ShouldAllBe(j => j.State == Enum.Parse<JobState>(state));
        if (fresh.Length > 0)
        {
            jobs.ShouldAllBe(j => j.RetryBudgetStart == j.Attempt);
        }
    }

    [Then(@"^the ""([^""]+)"" execution is ""(\w+)"" and the ""([^""]+)"" execution is still ""(\w+)""$")]
    public async Task ThenTheExecutionIsAndTheOtherIsStill(string name, string state, string other, string otherState)
    {
        await FinishRunAsync();
        (await JobsOfAsync(name)).ShouldHaveSingleItem().State.ShouldBe(Enum.Parse<JobState>(state));
        (await JobsOfAsync(other)).ShouldHaveSingleItem().State.ShouldBe(Enum.Parse<JobState>(otherState));
    }

    [Then(@"^the (\d+) oldest executions of ""([^""]+)"" are ""(\w+)""$")]
    public async Task ThenTheOldestExecutionsAre(int count, string name, string state)
    {
        await FinishRunAsync();
        _lastName = name;
        (await JobsOfAsync(name)).OrderBy(j => j.CreatedAt).Take(count).ShouldAllBe(j => j.State == Enum.Parse<JobState>(state));
    }

    [Then(@"^the other (\d+) are still ""(\w+)""$")]
    public async Task ThenTheOtherAreStill(int count, string state)
    {
        var jobs = (await JobsOfAsync(_lastName!)).OrderBy(j => j.CreatedAt).ToList();
        jobs.Skip(jobs.Count - count).ShouldAllBe(j => j.State == Enum.Parse<JobState>(state));
        jobs.Count(j => j.State == Enum.Parse<JobState>(state)).ShouldBe(count);
    }

    [Then(@"^the (\d+) enqueued executions are ""(\w+)""$")]
    public Task ThenTheEnqueuedExecutionsAre(int count, string state) => AssertSeededAsync("enqueued", count, state);

    /// <summary>The bulk run cancelled the executions seeded as enqueued; the ones cancelled the day before were seeded as cancelled.</summary>
    [Then(@"^the (\d+) executions (cancelled by the bulk run|cancelled the day before) are (?:still )?""(\w+)""$")]
    public Task ThenTheCancelledExecutionsAre(int count, string which, string state)
        => AssertSeededAsync(which == "cancelled by the bulk run" ? "enqueued" : "cancelled", count, state);

    private async Task AssertSeededAsync(string seeded, int count, string state)
    {
        await FinishRunAsync();
        var ids = _seeded[seeded];
        ids.Count.ShouldBe(count);
        (await Storage.GetJobsAsync(ids)).ShouldAllBe(j => j.State == Enum.Parse<JobState>(state));
    }

    [Then(@"^the audit log holds (\d+) ""(\w+)"" entries from the source ""([^""]+)"" by the user((?:, one per retried execution)?)$")]
    public async Task ThenTheAuditLogHolds(int count, string action, string source, string onePer)
    {
        await FinishRunAsync();
        var entries = await AuditAsync(action);
        entries.Count.ShouldBe(count);
        entries.ShouldAllBe(e => e.Source == source && e.Actor == DashboardDriver.Operator && e.Succeeded && e.Result == "replayed");
        if (onePer.Length > 0)
        {
            var replayed = (await AllJobsAsync()).Where(j => j.State == JobState.Enqueued).Select(j => j.Id.ToString());
            entries.Select(e => e.Target).ShouldBe(replayed, ignoreOrder: true);
        }
    }

    [Then(@"^the audit log holds no ""(\w+)"" entry$")]
    public async Task ThenTheAuditLogHoldsNoEntry(string action)
    {
        await FinishRunAsync();
        (await AuditAsync(action)).ShouldBeEmpty();
    }

    // ---------------------------------------------------------------- security

    [Then(@"^no row has a checkbox and there is no ""Retry all"" button$")]
    public void ThenNoRowHasACheckbox()
    {
        Page.FindAll("tr[data-job-id]").ShouldNotBeEmpty();
        Page.FindAll("input[type=checkbox]").ShouldBeEmpty();
        Page.FindAll("button").ShouldNotContain(b => Normalized(b.TextContent).StartsWith("Retry all", StringComparison.Ordinal));
    }

    [Then(@"^it is refused with ""([^""]+)""$")]
    public void ThenItIsRefusedWith(string message) => _refusal.ShouldNotBeNull().Message.ShouldBe(message);

    [Then(@"^the audit log records that refusal for the user from the source ""([^""]+)""$")]
    public async Task ThenTheAuditLogRecordsThatRefusal(string source)
    {
        var entry = (await Storage.QueryAuditAsync(new AuditQuery { Source = source, Limit = 100 })).Items.ShouldHaveSingleItem();
        (entry.Actor, entry.Action, entry.Succeeded, entry.Result).ShouldBe((DashboardDriver.Operator, "retry", false, _refusal!.Message));
    }

    // ---------------------------------------------------------------- helpers

    private IRenderedComponent<ContainerFragment> Page => dashboard.Page ?? throw new InvalidOperationException("No page is open.");

    private async Task OpenAsync(string address)
    {
        await FinishRunAsync();
        var bunit = await dashboard.BunitAsync();
        dashboard.Authorization!.SetAuthorized(DashboardDriver.Operator).SetRoles(_role);
        address.ShouldStartWith("/cronlyn/");
        var path = address["/cronlyn/".Length..];
        Navigation(bunit).NavigateTo(path);
        var page = await dashboard.RenderAsync<RunsPage>((nameof(RunsPage.DeadLetters), path.StartsWith("dead-letters", StringComparison.Ordinal)));
        page.OnMarkupUpdated += (_, _) => RecordToast(page);
    }

    /// <summary>Remembers each state of the bulk toast as it renders, with whether it had its progress bar and its Stop button.</summary>
    private void RecordToast(IRenderedComponent<ContainerFragment> page)
    {
        if (page.FindAll(".bulk-toast") is [var toast, ..])
        {
            lock (_toasts)
            {
                _toasts.Add((Normalized(toast.QuerySelector("span")!.TextContent), toast.QuerySelector("progress") is not null && toast.QuerySelector("button")?.TextContent.Trim() == "Stop"));
            }
        }
    }

    /// <summary>
    /// Clicks, and returns once the click's work is done or a bulk run reached its second page, where it waits until the next step
    /// (<see cref="FinishRunAsync"/>), so that a step can click Stop between two pages.
    /// </summary>
    private async Task ClickAsync(IElement target)
    {
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = _release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holding = 0;
        async Task HoldAsync()
        {
            held.TrySetResult();
            await release.Task;
        }

        Probe.BeforeQueryJobs = query => query is { OldestFirst: true, Limit: DashboardActions.BulkPageSize, Cursor: not null } && Interlocked.Exchange(ref holding, 1) == 0
            ? HoldAsync()
            : Task.CompletedTask;
        _run = target.ClickAsync(new MouseEventArgs());
        await Task.WhenAny(_run, held.Task);
        if (_run.IsCompleted)
        {
            await FinishRunAsync();
        }
    }

    private async Task FinishRunAsync()
    {
        Probe.BeforeQueryJobs = null;
        _release?.TrySetResult();
        if (_run is { } run)
        {
            _run = null;
            await run;
        }
    }

    private IElement Button(string label, string scope = "")
        => Page.FindAll($"{scope} button".Trim()).Where(b => Normalized(b.TextContent) == label).ShouldHaveSingleItem($"One button \"{label}\" in \"{scope}\"");

    private IElement Tab(string label)
        => Page.FindAll("nav.states a").Where(a => a.QuerySelector("span")!.TextContent.Trim() == label).ShouldHaveSingleItem();

    private IElement Row(string name) => Page.FindAll("tr[data-job-id]").Where(r => JobOf(r) == name).ShouldHaveSingleItem();

    private List<string> Rows() => [.. Page.FindAll("tr[data-job-id]").Select(r => r.GetAttribute("data-job-id")!)];

    private string Footer() => Normalized(Page.Find(".foot span").TextContent);

    private static string JobOf(IElement row) => row.QuerySelector("td[data-label=Job] > a")!.TextContent.Trim();

    private static string Cell(IElement row, string label) => Normalized(row.QuerySelector($"td[data-label={label}]")?.TextContent ?? "");

    private static NavigationManager Navigation(BunitContext bunit) => bunit.Services.GetRequiredService<NavigationManager>();

    /// <summary>A dashboard link as the browser reads it under <c>/cronlyn/</c> (bUnit's base address stands for the dashboard's), URL-decoded.</summary>
    private static string Address(string href) => "/cronlyn" + Uri.UnescapeDataString(new Uri(new Uri("http://localhost/"), href).PathAndQuery);

    private static string Normalized(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static JobState State(string state) => state switch
    {
        "succeeded" => JobState.Succeeded,
        "dead-lettered" => JobState.DeadLettered,
        "enqueued" => JobState.Enqueued,
        _ => JobState.Cancelled,
    };

    /// <summary>One second after the previous seeded execution, starting 3 hours before now: executions keep the order of the steps.</summary>
    private DateTimeOffset Next() => context.Clock.GetUtcNow().AddHours(-3).AddSeconds(_seq++);

    private async Task DeadLettersAsync(int count, string name, string queue, string? code, string exception)
    {
        for (var i = 0; i < count; i++)
        {
            await DeadLetterAsync(name, queue, Next(), code, exception, code is null ? "The call failed." : "The output did not match the schema.");
        }
    }

    /// <summary>
    /// A dead letter of a registered job (the view by error groups registered jobs only), with one failed attempt at <paramref name="at"/>,
    /// created at <paramref name="createdAt"/> (by default at <paramref name="at"/> too).
    /// </summary>
    private Task<JobId> DeadLetterAsync(string name, string queue, DateTimeOffset at, string? code, string exception, string message, DateTimeOffset? createdAt = null)
    {
        context.EnsureJobRegistered(name);
        return ExecutionSeed.AddAsync(Storage, name, JobState.DeadLettered, createdAt ?? at, new ExecutionSeed.Run
        {
            Queue = queue,
            StartedAt = at,
            Attempts = 1,
            ErrorCode = code,
            ExceptionType = exception,
            ExceptionMessage = message,
        });
    }

    private async Task<IReadOnlyList<JobExecution>> AllJobsAsync() => (await Storage.QueryJobsAsync(new JobQuery { Limit = 500 })).Items;

    private async Task<IReadOnlyList<JobExecution>> JobsOfAsync(string name) => (await Storage.QueryJobsAsync(new JobQuery { JobName = name, Limit = 500 })).Items;

    private async Task<IReadOnlyList<AuditEntry>> AuditAsync(string action)
        => (await Storage.QueryAuditAsync(new AuditQuery { Action = action, Limit = 500 })).Items;

    private async Task<ISnackbar> SnackbarAsync() => (await dashboard.BunitAsync()).Services.GetRequiredService<ISnackbar>();

    /// <summary>The first quoted value of a step's optional part (<c> with the code "CRN-X"</c>), or "" when it has none.</summary>
    private static string Inner(string text) => Quoted().Match(text) is { Success: true } match ? match.Groups[1].Value : "";

    [GeneratedRegex(@"""([^""]+)""")]
    private static partial Regex Quoted();
}

/// <summary>Executions written through the storage SPI as the engine would have left them, for the dashboard scenarios.</summary>
internal static class ExecutionSeed
{
    /// <summary>How an execution ran: its attempts (0: it never started), their times, and how the last one failed.</summary>
    public sealed record Run
    {
        public string Queue { get; init; } = "default";

        public string? Tenant { get; init; }

        public IReadOnlyDictionary<string, string> Tags { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);

        public int Attempts { get; init; }

        public DateTimeOffset? StartedAt { get; init; }

        public DateTimeOffset? FinishedAt { get; init; }

        public string? ErrorCode { get; init; }

        public string? ExceptionType { get; init; }

        public string? ExceptionMessage { get; init; }
    }

    /// <summary>An instant of a table: ISO 8601, or a time alone (<c>13:35:04.200</c>), today's on the scenario clock.</summary>
    public static DateTimeOffset Time(CronlynTestContext context, string text)
        => text.Contains('T', StringComparison.Ordinal) ? CronlynTestContext.ParseTime(text) : BulkRetryState.Today(context, text);

    /// <summary>
    /// Stores an execution in <paramref name="state"/>. One that never ran is written as is (a waiting one is due in a year, so nothing claims
    /// it); one that ran is claimed and completed once per attempt, the last attempt ending in <paramref name="state"/> at its finish time.
    /// </summary>
    public static async Task<JobId> AddAsync(InMemoryJobStorage storage, string name, JobState state, DateTimeOffset createdAt, Run? run = null)
    {
        run ??= new Run();
        var id = new JobId(Guid.CreateVersion7(createdAt));
        var started = run.StartedAt ?? createdAt;
        await storage.EnqueueAsync(new NewJob
        {
            Id = id,
            JobName = name,
            State = run.Attempts == 0 ? state : JobState.Enqueued,
            Queue = run.Queue,
            Tenant = run.Tenant,
            CreatedAt = createdAt,
            DueAt = run.Attempts == 0 ? createdAt.AddYears(1) : started,
            Tags = run.Tags,
        });
        for (var attempt = 1; attempt <= run.Attempts; attempt++)
        {
            var lease = (await storage.TryAcquireAsync(new AcquireRequest { NodeId = "spec-node", Queues = [run.Queue], JobNames = [name], Now = started })).ShouldNotBeNull();
            lease.Job.Id.ShouldBe(id);
            var last = attempt == run.Attempts;
            var failed = !last || state != JobState.Succeeded;
            (await storage.CompleteAttemptAsync(lease, new AttemptCompletion
            {
                Outcome = failed ? AttemptOutcome.Failed : AttemptOutcome.Succeeded,
                NewState = last ? state : JobState.Enqueued,
                NextDueAt = last ? null : started,
                FinishedAt = last ? run.FinishedAt ?? started : started,
                ExceptionType = failed ? run.ExceptionType : null,
                ExceptionMessage = failed ? run.ExceptionMessage : null,
                ErrorCode = last ? run.ErrorCode : null,
            })).ShouldBeTrue();
        }

        return id;
    }
}
