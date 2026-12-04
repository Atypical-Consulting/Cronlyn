using System.Text.RegularExpressions;
using System.Web;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Bunit;
using Cronlyn.Dashboard.Components.Pages;
using Cronlyn.Specs.Steps.AI;
using Cronlyn.Specs.Steps.Shared;
using Cronlyn.Storage;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Specs.Steps.Dashboard;

/// <summary>
/// DASH work package: Dashboard.feature, search and filter (executions, audit log), "Retry all" and the audit page.
/// The operator works through bUnit; a viewer opens the shared address on the TestServer app, prerendered as a browser would get it.
/// </summary>
[Binding]
public sealed partial class DashboardSearchSteps(CronlynTestContext context, DashboardDriver dashboard, BulkRetryState bulk)
{
    private const string Viewer = "viewer@example.com;viewer";

    private readonly Dictionary<JobId, (string Name, DateTimeOffset CreatedAt)> _executions = [];
    private readonly List<string> _seenTargets = [];
    private string? _address;
    private string? _nextPage;

    // ---------------------------------------------------------------- executions

    /// <summary>Written through the storage SPI: no node registers these job names, so they stay as written.</summary>
    [Given(@"^these executions:$")]
    public async Task GivenTheseExecutions(DataTable table)
    {
        foreach (var row in table.Rows)
        {
            var createdAt = CronlynTestContext.ParseTime(row["created at"]);
            var id = JobId.New(context.Clock);
            await context.SharedInMemoryStorage.EnqueueAsync(new NewJob
            {
                Id = id,
                JobName = row["job"],
                State = Enum.Parse<JobState>(row["state"]),
                Queue = row["queue"],
                CreatedAt = createdAt,
                DueAt = createdAt.AddYears(1),
            });
            _executions[id] = (row["job"], createdAt);
        }
    }

    [When(@"^an operator filters the executions by (.+)$")]
    public async Task WhenAnOperatorFiltersTheExecutions(string text)
    {
        var page = await dashboard.RenderAsync<Home>();
        var name = Part(text, QuotedName());
        Fill(page.Find, "input[name=name]", name);
        Fill(page.Find, "select[name=state]", Part(text, QuotedState()));
        Fill(page.Find, "input[name=queue]", Part(text, QuotedQueue()));
        if (BetweenPattern().Match(text) is { Success: true } between)
        {
            var (from, to) = (BulkRetryState.Today(context, between.Groups[1].Value), BulkRetryState.Today(context, between.Groups[2].Value));
            Fill(page.Find, "input[name=from]", from.ToString("yyyy-MM-dd'T'HH:mm", System.Globalization.CultureInfo.InvariantCulture));
            Fill(page.Find, "input[name=to]", to.ToString("yyyy-MM-dd'T'HH:mm", System.Globalization.CultureInfo.InvariantCulture));
            bulk.Filter = (name!, from, to);
        }

        await page.Find("form[role=search]").SubmitAsync();
    }

    [Then(@"^only the execution of ""([^""]+)"" created at (\d\d:\d\d) is listed$")]
    public void ThenOnlyTheExecutionIsListed(string name, string time)
    {
        var expected = _executions.Single(e => e.Value.Name == name && e.Value.CreatedAt == BulkRetryState.Today(context, time)).Key;
        var page = dashboard.Page!;
        page.WaitForAssertion(() =>
            page.FindAll("tr[data-job-id]").Select(r => r.GetAttribute("data-job-id")).ShouldBe([expected.ToString()]));
    }

    [Then(@"^the page's address carries the filter$")]
    public async Task ThenTheAddressCarriesTheFilter()
    {
        var uri = new Uri((await dashboard.BunitAsync()).Services.GetRequiredService<NavigationManager>().Uri);
        var query = HttpUtility.ParseQueryString(uri.Query);
        (query["name"], query["state"], query["queue"], query["from"], query["to"])
            .ShouldBe(("import-catalog", "Enqueued", "bulk", "2026-12-04T09:00", "2026-12-04T10:00"));
        _address = "/cronlyn" + uri.Query;
    }

    [Then(@"^a viewer who opens that address sees the same execution only$")]
    public async Task ThenAViewerSeesTheSameExecution()
    {
        UseViewerAndAdminPolicies();
        var document = await GetAsViewerAsync(_address!);
        var expected = dashboard.Page!.FindAll("tr[data-job-id]").Select(r => r.GetAttribute("data-job-id")).ToList();
        document.QuerySelectorAll("tr[data-job-id]").Select(r => r.GetAttribute("data-job-id")).ShouldBe(expected);
        document.QuerySelectorAll("button").ShouldNotContain(b => b.TextContent.Trim() == "Retry all");
    }

    [When(@"^they click ""([^""]+)""$")]
    public async Task WhenTheyClick(string label)
    {
        var page = dashboard.Page!;
        page.WaitForAssertion(() => page.FindAll("button").ShouldContain(b => b.TextContent.Trim() == label && !b.HasAttribute("disabled")));
        await page.FindAll("button").Single(b => b.TextContent.Trim() == label).ClickAsync(new MouseEventArgs());
        page.FindAll(".alert").ShouldBeEmpty();
    }

    // ---------------------------------------------------------------- audit page

    [Given(@"^an operator retried ""([^""]+)"" from the dashboard$")]
    public async Task GivenAnOperatorRetried(string name)
    {
        var job = (await context.FindLatestJobAsync(name)).ShouldNotBeNull();
        var page = await dashboard.RenderAsync<ExecutionPage>((nameof(ExecutionPage.Id), job.Id.ToString()));
        await page.FindAll("button").Single(b => b.TextContent.Trim() == "Retry").ClickAsync(new MouseEventArgs());
        page.FindAll(".alert").ShouldBeEmpty();
        context.Clock.Advance(TimeSpan.FromSeconds(1));
    }

    [When(@"^an operator opens the audit page$")]
    public async Task WhenAnOperatorOpensTheAuditPage()
        => context.LastResult = (await dashboard.RenderAsync<AuditPage>()).Markup;

    [Then(@"^the MCP pause is listed first, then the dashboard retry$")]
    public void ThenTheMcpPauseIsListedFirst()
    {
        var rows = AuditRows(dashboard.Page!.FindAll("tr[data-audit-id]"));
        rows.Count.ShouldBeGreaterThanOrEqualTo(2);
        rows[0]["Source"].ShouldBe("mcp");
        rows[0]["Target"].ShouldBe("nightly-report");
        rows[^1]["Source"].ShouldBe("dashboard");
        rows[^1]["Action"].ShouldBe("retry");
        rows.Select(r => DateTimeOffset.Parse(r["Time"], System.Globalization.CultureInfo.InvariantCulture)).ShouldBeInOrder(SortDirection.Descending);
    }

    [Then(@"^each entry shows its time, actor identity, source, action, target and result$")]
    public void ThenEachEntryShowsItsDetails()
    {
        var rows = AuditRows(dashboard.Page!.FindAll("tr[data-audit-id]"));
        rows.ShouldAllBe(r => r["Time"].Length > 0 && r["Actor"].Length > 0 && r["Source"].Length > 0 && r["Action"].Length > 0 && r["Result"].Length > 0);
        var retry = rows[^1];
        (retry["Actor"], retry["Target"], retry["Result"]).ShouldBe((DashboardDriver.Operator, context.LastJobId.ToString(), "replayed"));
        rows.ShouldContain(r => r["Actor"] == CronlynTestContext.McpAgentName && r["Action"] == "pause_job");
    }

    [Given(@"^the audit log holds (\d+) entries by ""([^""]+)"" from the dashboard and (\d+) by ""([^""]+)"" from MCP$")]
    public async Task GivenTheAuditLogHolds(int count, string actor, int otherCount, string otherActor)
    {
        var start = context.Clock.GetUtcNow();
        for (var i = 0; i < count + otherCount; i++)
        {
            // Interleaved, one second apart.
            var mine = i % ((count + otherCount) / otherCount) != 0 || i / ((count + otherCount) / otherCount) >= otherCount;
            await context.SharedInMemoryStorage.AppendAuditAsync(new AuditEntry
            {
                Timestamp = start.AddSeconds(i),
                Actor = mine ? actor : otherActor,
                Source = mine ? "dashboard" : "mcp",
                Action = mine ? "retry" : "pause_job",
                Target = $"entry-{i}",
                Result = "replayed",
            });
        }

        (await context.SharedInMemoryStorage.QueryAuditAsync(new AuditQuery { Actor = actor, Limit = 1000 })).Items.Count.ShouldBe(count);
    }

    [When(@"^a viewer opens the audit page filtered by actor ""([^""]+)"" and source ""([^""]+)""$")]
    public async Task WhenAViewerOpensTheFilteredAuditPage(string actor, string source)
    {
        UseViewerAndAdminPolicies();
        await ReadAuditPageAsync($"/cronlyn/audit?actor={Uri.EscapeDataString(actor)}&source={source}");
    }

    [Then(@"^at most (\d+) entries are listed, all by ""([^""]+)"" from the dashboard, newest first, with a link to the next page$")]
    public void ThenAtMostEntriesAreListed(int max, string actor)
    {
        _seenTargets.Count.ShouldBeInRange(1, max);
        _lastRows.ShouldAllBe(r => r["Actor"] == actor && r["Source"] == "dashboard");
        _lastRows.Select(r => DateTimeOffset.Parse(r["Time"], System.Globalization.CultureInfo.InvariantCulture)).ShouldBeInOrder(SortDirection.Descending);
        _nextPage.ShouldNotBeNullOrEmpty("No link to the next page.");
    }

    [When(@"^they follow the next-page links to the last page$")]
    public async Task WhenTheyFollowTheNextPageLinks()
    {
        while (_nextPage is not null)
        {
            await ReadAuditPageAsync(_nextPage);
        }
    }

    [Then(@"^they have seen the (\d+) entries once each$")]
    public async Task ThenTheyHaveSeenTheEntriesOnceEach(int count)
    {
        var expected = (await context.SharedInMemoryStorage.QueryAuditAsync(new AuditQuery { Source = "dashboard", Limit = 1000 })).Items.Select(e => e.Target!);
        _seenTargets.Count.ShouldBe(count);
        _seenTargets.ShouldBe(expected, ignoreOrder: true);
    }

    [Given(@"^an audit entry whose arguments contain a connection string with a password$")]
    public Task GivenAnAuditEntryWithAPassword() => context.SharedInMemoryStorage.AppendAuditAsync(new AuditEntry
    {
        Timestamp = context.Clock.GetUtcNow(),
        Actor = "admin@example.com",
        Source = "code",
        Action = "update-connection",
        Target = "billing",
        Arguments = $$"""{"connectionString":"Server=sql01;Database=billing;User Id=sync;Password={{FailureDiagnosisSteps.LoggedPassword}};"}""",
        Result = "updated",
    });

    // ---------------------------------------------------------------- helpers

    private List<Dictionary<string, string>> _lastRows = [];

    private async Task ReadAuditPageAsync(string address)
    {
        var document = await GetAsViewerAsync(address);
        _lastRows = AuditRows(document.QuerySelectorAll("tr[data-audit-id]"));
        _seenTargets.AddRange(_lastRows.Select(r => r["Target"]));
        _nextPage = document.QuerySelector("a[rel=next]")?.GetAttribute("href");
    }

    private void UseViewerAndAdminPolicies() => dashboard.UseViewerAndAdmin(CronlynPermissions.JobsRead | CronlynPermissions.AuditRead);

    private async Task<IDocument> GetAsViewerAsync(string address)
    {
        var response = await dashboard.GetAsync(address, Viewer);
        response.StatusCode.ShouldBe(System.Net.HttpStatusCode.OK);
        return new HtmlParser().ParseDocument(await response.Content.ReadAsStringAsync());
    }

    /// <summary>Each row's cells by column header. A time cell reads as its exact instant (<c>time[datetime]</c>): its text is relative ("2 min ago").</summary>
    private static List<Dictionary<string, string>> AuditRows(IEnumerable<IElement> rows) => [.. rows.Select(row =>
    {
        var headers = row.Closest("table")!.QuerySelectorAll("thead th").Select(h => h.TextContent.Trim()).ToList();
        return row.QuerySelectorAll("td")
            .Select((cell, i) => (headers[i], cell.QuerySelector("time[datetime]")?.GetAttribute("datetime") ?? cell.TextContent.Trim()))
            .ToDictionary(c => c.Item1, c => c.Item2);
    })];

    private static void Fill(Func<string, IElement> find, string selector, string? value)
    {
        if (value is not null)
        {
            find(selector).Change(value);
        }
    }

    private static string? Part(string text, Regex pattern) => pattern.Match(text) is { Success: true } m ? m.Groups[1].Value : null;

    [GeneratedRegex(@"name ""([^""]+)""")]
    private static partial Regex QuotedName();

    [GeneratedRegex(@"state ""([^""]+)""")]
    private static partial Regex QuotedState();

    [GeneratedRegex(@"queue ""([^""]+)""")]
    private static partial Regex QuotedQueue();

    [GeneratedRegex(@"created between (\d\d:\d\d) and (\d\d:\d\d)")]
    private static partial Regex BetweenPattern();
}
