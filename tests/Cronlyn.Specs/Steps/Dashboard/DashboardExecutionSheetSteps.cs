using System.Globalization;
using System.Web;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Bunit;
using Cronlyn.Dashboard;
using Cronlyn.Dashboard.Internal;
using Cronlyn.Dashboard.Internal.Pages;
using Cronlyn.Storage;
using DaisyBlazor;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Cronlyn.Specs.Steps.Dashboard;

/// <summary>
/// DashboardExecutionSheet.feature: the execution sheet rendered with bUnit over a fake address, and the addresses prerendered by the TestServer
/// dashboard. The Given steps write the execution, its attempts and its logs straight into the storage with exact times; its job is never
/// registered, so no worker claims it once it is retried.
/// </summary>
[Binding]
[Scope(Feature = "Dashboard execution sheet")]
public sealed class DashboardExecutionSheetSteps(CronlynTestContext context, DashboardDriver dashboard)
{
    private const string Worker = "worker-a41c07";
    private JobId _id;
    private string _name = "";
    private string _queue = "default";
    private string? _user;

    // ---------------------------------------------------------------- the execution

    // The optional queue is captured as a whole (possibly empty), because Reqnroll drops unmatched groups.
    [Given(@"^the execution ([0-9a-f]{32}) of ""([^""]+)""((?: on the queue ""[^""]+"")?) was created at (\S+)$")]
    public Task GivenTheExecutionWasCreated(string id, string name, string queuePart, string at)
        => CreateAsync(JobId.Parse(id, CultureInfo.InvariantCulture), name, queuePart.Length == 0 ? "default" : queuePart.Split('"')[1], CronlynTestContext.ParseTime(at));

    [Given(@"^it ran 1 attempt on the node ""([^""]+)"" from (\S+) to (\S+), which failed with the error code ""([^""]+)"" and dead-lettered it$")]
    public async Task GivenItRanOneAttempt(string node, string from, string to, string code)
    {
        var lease = await AcquireAsync(node, CronlynTestContext.ParseTime(from));
        await CompleteAsync(lease, AttemptOutcome.Failed, JobState.DeadLettered, CronlynTestContext.ParseTime(to), errorCode: code);
    }

    [Given(@"^a (Dead-lettered|Running|Succeeded) execution of ""([^""]+)""$")]
    public async Task GivenAnExecutionInState(string state, string name)
    {
        var now = context.Clock.GetUtcNow();
        await CreateAsync(new JobId(Guid.CreateVersion7(now.AddMinutes(-5))), name, "default", now.AddMinutes(-5));
        var lease = await AcquireAsync(Worker, now.AddMinutes(-1));
        if (state != "Running")
        {
            var succeeded = state == "Succeeded";
            await CompleteAsync(lease, succeeded ? AttemptOutcome.Succeeded : AttemptOutcome.Failed, succeeded ? JobState.Succeeded : JobState.DeadLettered, now.AddSeconds(-50));
        }
    }

    [Given(@"^the execution ([0-9a-f]{32}) of ""([^""]+)"" was dead-lettered at (\S+)$")]
    public Task GivenTheExecutionWasDeadLettered(string id, string name, string at) => DeadLetterAsync(id, name, at, details: null);

    [Given(@"^the execution ([0-9a-f]{32}) of ""([^""]+)"" was dead-lettered at (\S+) by an attempt that threw:$")]
    public Task GivenTheExecutionWasDeadLetteredByAnAttemptThatThrew(string id, string name, string at, string details)
        => DeadLetterAsync(id, name, at, details);

    [Given(@"^it has these attempts:$")]
    public async Task GivenItHasTheseAttempts(DataTable table)
    {
        var rows = table.Rows.ToList();
        for (var i = 0; i < rows.Count; i++)
        {
            var lease = await AcquireAsync(Worker, CronlynTestContext.ParseTime(rows[i]["started"]));
            if (rows[i]["finished"] is not { Length: > 0 } finished)
            {
                continue; // still running
            }

            var outcome = Enum.Parse<AttemptOutcome>(rows[i]["outcome"]);
            var next = i + 1 < rows.Count ? CronlynTestContext.ParseTime(rows[i + 1]["started"]) : (DateTimeOffset?)null;
            var state = outcome == AttemptOutcome.Succeeded ? JobState.Succeeded : next is null ? JobState.DeadLettered : JobState.Enqueued;
            await CompleteAsync(lease, outcome, state, CronlynTestContext.ParseTime(finished), nextDueAt: next);
        }
    }

    [Given(@"^it reports (\d+)% progress$")]
    public Task GivenItReportsProgress(int percent) => Storage.SetProgressAsync(_id, percent);

    [Given(@"^it logged these lines:$")]
    public Task GivenItLoggedTheseLines(DataTable table) => Storage.AppendLogsAsync([.. table.Rows.Select(row => new ExecutionLogEntry
    {
        JobId = _id,
        Attempt = 1,
        Timestamp = CronlynTestContext.ParseTime(row["at"]),
        Level = Enum.Parse<LogLevel>(row["level"]),
        Message = row["message"],
    })]);

    [Given(@"^the execution ([0-9a-f]{32}) of ""([^""]+)"" has these attempts that called a model:$")]
    public async Task GivenAttemptsThatCalledAModel(string id, string name, DataTable table)
    {
        var created = context.Clock.GetUtcNow().AddMinutes(-10);
        await CreateAsync(JobId.Parse(id, CultureInfo.InvariantCulture), name, "default", created);
        var rows = table.Rows.ToList();
        for (var i = 0; i < rows.Count; i++)
        {
            var started = created.AddSeconds(10 * (i + 1));
            var lease = await AcquireAsync(Worker, started);
            var outcome = Enum.Parse<AttemptOutcome>(rows[i]["outcome"]);
            var cost = rows[i]["estimated cost"].Split(' ');
            var last = i == rows.Count - 1;
            await CompleteAsync(lease, outcome, outcome == AttemptOutcome.Succeeded ? JobState.Succeeded : last ? JobState.DeadLettered : JobState.Enqueued,
                started.AddSeconds(3), nextDueAt: last ? null : started.AddSeconds(10), metadata: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["llm.model"] = rows[i]["model"],
                    ["llm.input_tokens"] = rows[i]["input tokens"],
                    ["llm.output_tokens"] = rows[i]["output tokens"],
                    [Cronlyn.Engine.LlmSpend.CostKey] = cost[0],
                    [Cronlyn.Engine.LlmSpend.CurrencyKey] = cost[1],
                });
        }
    }

    [Given(@"^the execution ([0-9a-f]{32}) of ""([^""]+)"" is tagged ""([^""]+)"" = ""([^""]+)"" and ""([^""]+)"" = ""([^""]+)""$")]
    public Task GivenTheExecutionIsTagged(string id, string name, string key, string value, string otherKey, string otherValue)
        => CreateAsync(JobId.Parse(id, CultureInfo.InvariantCulture), name, "default", context.Clock.GetUtcNow().AddMinutes(-1),
            new Dictionary<string, string>(StringComparer.Ordinal) { [key] = value, [otherKey] = otherValue });

    // ---------------------------------------------------------------- opening and closing

    [When(@"^an operator opens the sheet of that execution$")]
    public Task WhenAnOperatorOpensTheSheet() => OpenAsync(null, null);

    [When(@"^they open the sheet of that execution$")]
    public Task WhenTheyOpenTheSheet() => OpenAsync(null, "viewer");

    [When(@"^a user in the role ""([^""]+)"" opens the sheet of that execution$")]
    public Task WhenAUserInTheRoleOpensTheSheet(string role) => OpenAsync(null, role);

    [When(@"^an operator at ""([^""]+)"" reads the sheet$")]
    public Task WhenAnOperatorAtReadsTheSheet(string address) => OpenAsync(address, null);

    [When(@"^an operator clicks the id of the newest execution in ""Recent runs"" on the page of ""([^""]+)""$")]
    public async Task WhenAnOperatorClicksTheNewestId(string name)
    {
        (_name, _id) = (name, (await Storage.QueryJobsAsync(new JobQuery { JobName = name, Limit = 1 })).Items[0].Id);
        var navigation = await NavigationAsync();
        navigation.NavigateTo($"jobs/{name}");
        var page = await dashboard.RenderAsync<JobPage>((nameof(JobPage.Name), name));
        page.WaitForAssertion(() => page.Find("[data-recent-runs] tr[data-job-id] a.id"));
        // A link: bUnit does not follow it, the browser would.
        navigation.NavigateTo(page.Find("[data-recent-runs] tr[data-job-id] a.id").GetAttribute("href")!);
    }

    [When(@"^an operator requests ""([^""]+)""$")]
    public async Task WhenAnOperatorRequests(string path)
    {
        var response = await dashboard.GetAsync(path, user: null);
        response.EnsureSuccessStatusCode();
        dashboard.Html = await response.Content.ReadAsStringAsync();
    }

    [When(@"^an operator at ""([^""]+)"" closes the sheet$")]
    public async Task WhenAnOperatorAtClosesTheSheet(string address)
    {
        var page = await RenderAtAsync(address);
        page.WaitForAssertion(() => page.Find(".sheet-close"));
        await page.Find(".sheet-close").ClickAsync(new MouseEventArgs());
    }

    // ---------------------------------------------------------------- actions

    [When(@"^an operator clicks ""([^""]+)"" in the sheet of that execution$")]
    public async Task WhenAnOperatorClicksInTheSheet(string label)
    {
        await OpenAsync(null, null);
        await ClickAsync(label);
        context.Clock.Advance(TimeSpan.FromSeconds(1)); // the inverse is audited a second later
    }

    [When(@"^an operator at ""([^""]+)"" clicks ""([^""]+)"" then ""([^""]+)"" in the sheet$")]
    public async Task WhenAnOperatorAtClicksThenInTheSheet(string address, string first, string second)
    {
        await OpenAsync(address, null);
        await ClickAsync(first);
        await ClickAsync(second);
    }

    // ---------------------------------------------------------------- header and facts

    [Then(@"^the sheet title is ""([^""]+)"" under ""([^""]+)""$")]
    public void ThenTheSheetTitleIs(string title, string over) => Assert(page => Title(page.Find(".sheet small")).ShouldBe((title, over)));

    [Then(@"^the sheet shows the chip ""([^""]+)"" and the error ""([^""]+)""$")]
    public void ThenTheSheetShowsTheChipAndTheError(string chip, string error) => Assert(page =>
    {
        Text(page.Find("[data-execution-sheet] [data-state]")).ShouldBe(chip);
        Text(page.Find("[data-execution-sheet] [data-error]")).ShouldBe(error);
    });

    [Then(@"^the sheet shows the error ""([^""]+)""$")]
    public void ThenTheSheetShowsTheError(string error) => Assert(page => Text(page.Find("[data-execution-sheet] [data-error]")).ShouldBe(error));

    [Then(@"^the sheet lists:$")]
    public void ThenTheSheetLists(DataTable table) => Assert(page =>
    {
        var facts = page.FindAll("[data-execution-sheet] dl.sheet-facts dt").ToDictionary(Text, dt => Text(dt.NextElementSibling!), StringComparer.Ordinal);
        foreach (var row in Lines(table))
        {
            facts.ShouldContainKeyAndValue(row[0], row[1]);
        }
    });

    [Then(@"^""Open job"" links to the page of ""([^""]+)""$")]
    public void ThenOpenJobLinksToThePage(string name)
        => Assert(page => page.FindAll("[data-sheet-actions] a").Single(a => Text(a) == "Open job").GetAttribute("href").ShouldBe($"jobs/{name}"));

    // ---------------------------------------------------------------- addresses

    [Then(@"^the address is the page of ""([^""]+)"" with ""run"" set to the id of that execution$")]
    public async Task ThenTheAddressIsThePageWithTheRun(string name)
        => (await AddressAsync()).ShouldBe($"jobs/{name}?run={_id}");

    [Then(@"^requesting that address shows the page of ""([^""]+)"" with the sheet of that execution over it$")]
    public async Task ThenRequestingThatAddressShowsThePageWithTheSheet(string name)
    {
        await WhenAnOperatorRequests("/cronlyn/" + await AddressAsync());
        var document = new HtmlParser().ParseDocument(dashboard.Html!);
        Text(document.QuerySelector("h1")!).ShouldBe(name);
        document.QuerySelector("[data-execution-sheet]").ShouldNotBeNull().GetAttribute("data-execution-sheet").ShouldBe(_id.ToString());
    }

    [Then(@"^the response shows the page of ""([^""]+)"" with the sheet of execution ""([^""]+)"" over it$")]
    public void ThenTheResponseShowsThePageWithTheSheet(string name, string title)
    {
        var document = new HtmlParser().ParseDocument(dashboard.Html!);
        Text(document.QuerySelector("h1")!).ShouldBe(name);
        document.QuerySelector("[data-execution-sheet]").ShouldNotBeNull();
        Title(document.QuerySelector(".sheet small")!).Title.ShouldBe(title);
    }

    [Then(@"^the address is ""([^""]+)""$")]
    public async Task ThenTheAddressIs(string address) => (await AddressAsync()).ShouldBe(address);

    // ---------------------------------------------------------------- actions

    [Then(@"^the sheet offers ""([^""]+)"" in this order$")]
    public void ThenTheSheetOffers(string actions) => Assert(page => page.FindAll("[data-sheet-actions] button, [data-sheet-actions] a")
        .Where(e => e.Closest(".confirm") is null).Select(Text).ShouldBe(actions.Split(", ")));

    [Then(@"^""([^""]+)"" is disabled with the reason ""([^""]+)""$")]
    public void ThenIsDisabledWithTheReason(string label, string reason) => Assert(page =>
    {
        var button = page.FindAll("[data-sheet-actions] button").Single(b => Text(b) == label);
        (button.HasAttribute("disabled"), button.GetAttribute("title")).ShouldBe((true, reason));
    });

    [Then(@"^the execution is (enqueued|cancelled)$")]
    public async Task ThenTheExecutionIs(string state)
        => (await Storage.GetJobAsync(_id)).ShouldNotBeNull().State.ShouldBe(state == "enqueued" ? JobState.Enqueued : JobState.Cancelled);

    [Then(@"^the sheet stays open with the chip ""([^""]+)""$")]
    public async Task ThenTheSheetStaysOpenWithTheChip(string chip)
    {
        (await AddressAsync()).ShouldContain($"run={_id}");
        Assert(page => Text(page.Find("[data-execution-sheet] [data-state]")).ShouldBe(chip));
    }

    [Then(@"^the toast says ""([^""]+)"" and offers (no action|""[^""]+"")$")]
    public async Task ThenTheToastSays(string message, string offered)
    {
        var snackbar = (await dashboard.BunitAsync()).Services.GetRequiredService<ISnackbar>();
        var toast = snackbar.Shown.Where(m => m.Message == message).ShouldHaveSingleItem($"Toasts shown: {string.Join(" | ", snackbar.Shown.Select(m => m.Message))}");
        (toast.Options.Action, toast.Options.VisibleStateDuration).ShouldBe((offered == "no action" ? null : offered.Trim('"'), 6000));
        if (offered == "no action")
        {
            toast.Options.OnAction.ShouldBeNull();
        }
    }

    [Then(@"^the audit log records ""retry"" then ""cancel"" of that execution by the operator$")]
    public async Task ThenTheAuditLogRecordsRetryThenCancel()
    {
        var audit = (await context.JobStorage.QueryAuditAsync(new AuditQuery { Target = _id.ToString(), Source = DashboardActions.Source })).Items.OrderBy(e => e.Timestamp).ToList();
        audit.Select(e => e.Action).ShouldBe(["retry", "cancel"]);
        audit.ShouldAllBe(e => e.Succeeded && e.Actor == DashboardDriver.Operator);
    }

    [Then(@"^(retrying|cancelling|deleting) that execution on the server is refused with ""(.+)""$")]
    public async Task ThenActingOnTheServerIsRefused(string action, string message)
    {
        Func<DashboardActions, Task> call = action switch
        {
            "retrying" => actions => actions.RetryAsync(_id),
            "cancelling" => actions => actions.CancelAsync(_id),
            _ => actions => actions.DeleteAsync(_id),
        };

        // The server-side entry point of the action, in a scope authenticated as the user (as a circuit is).
        var app = await dashboard.AppAsync();
        await using var scope = app.Services.CreateAsyncScope();
        var authentication = (IHostEnvironmentAuthenticationStateProvider)scope.ServiceProvider.GetRequiredService<AuthenticationStateProvider>();
        authentication.SetAuthenticationState(Task.FromResult(new AuthenticationState(TestUserHandler.Principal(_user!))));
        (await Should.ThrowAsync<UnauthorizedAccessException>(() => call(scope.ServiceProvider.GetRequiredService<DashboardActions>()))).Message.ShouldBe(message);
    }

    [Then(@"^the audit log records (both refusals|the refusal)$")]
    public async Task ThenTheAuditLogRecordsTheRefusals(string which)
    {
        var audit = (await context.JobStorage.QueryAuditAsync(new AuditQuery { Source = DashboardActions.Source })).Items;
        audit.Select(e => e.Action).Order(StringComparer.Ordinal).ShouldBe(which == "the refusal" ? ["delete"] : ["cancel", "retry"]);
        audit.ShouldAllBe(e => !e.Succeeded && e.Actor == _user!.Split(';')[0] && e.Target == _id.ToString());
    }

    // ---------------------------------------------------------------- timeline, progress and logs

    [Then(@"^the timeline reads:$")]
    public void ThenTheTimelineReads(DataTable table) => Assert(page => page.FindAll("ol[data-timeline] li[data-segment]")
        .Select(li => (Text(li.QuerySelector(".tl-label")!), Text(li.QuerySelector(".tl-duration")!)))
        .ShouldBe(Lines(table).Select(r => (r[0], r[1]))));

    [Then(@"^the sheet shows ""Progress"" at ""([^""]+)""$")]
    public void ThenTheSheetShowsProgressAt(string value) => Assert(page =>
    {
        var progress = page.Find("[data-progress]");
        (Text(progress.QuerySelector("h3")!), Text(progress.QuerySelector(".num")!)).ShouldBe(("Progress", value));
    });

    [Then(@"^the logs are marked ""live"" and ""([^""]+)""$")]
    public void ThenTheLogsAreMarkedLive(string note) => Assert(page =>
        (Text(page.Find("[data-live]")), Text(page.Find(".logs-note"))).ShouldBe(("live", note)));

    [Then(@"^the logs are not marked ""live""$")]
    public void ThenTheLogsAreNotMarkedLive() => Assert(page => page.FindAll("[data-live]").ShouldBeEmpty());

    [Then(@"^the logs read:$")]
    public void ThenTheLogsRead(DataTable table) => Assert(page => page.FindAll("ol[data-logs] > li")
        .Select(li => (Text(li.QuerySelector("time")!), Text(li.QuerySelector(".lv")!), Text(li.QuerySelector(".msg")!)))
        .ShouldBe(Lines(table).Select(r => (r[0], r[1], r[2]))));

    // ---------------------------------------------------------------- LLM, stack trace and tags

    [Then(@"^the LLM section reads:$")]
    public void ThenTheLlmSectionReads(DataTable table) => Assert(page => page.FindAll("section[data-llm] tr")
        .Select(tr => string.Join(" | ", tr.Children.Select(Text)))
        .ShouldBe(Lines(table).Select(r => string.Join(" | ", r))));

    [Then(@"^the total input tokens ""([^""]+)"" have the tooltip ""([^""]+)""$")]
    public void ThenTheTotalInputTokensHaveTheTooltip(string shown, string exact) => Assert(page =>
    {
        var input = page.Find("section[data-llm] tr.total [data-llm-tokens] span");
        (Text(input), input.GetAttribute("title")).ShouldBe((shown, exact));
    });

    [Then(@"^the folded ""Stack trace"" contains ""([^""]+)""$")]
    public void ThenTheFoldedStackTraceContains(string text) => Assert(page =>
    {
        var trace = page.Find("details[data-stack-trace]");
        (trace.HasAttribute("open"), Text(trace.QuerySelector("summary")!)).ShouldBe((false, "Stack trace"));
        trace.QuerySelector("pre")!.TextContent.ShouldContain(text, Case.Sensitive);
    });

    [Then(@"^the ""Stack trace"" contains ""([^""]+)"" and offers ""([^""]+)""$")]
    public void ThenTheStackTraceContainsAndOffers(string text, string button) => Assert(page =>
    {
        var trace = page.Find("details[data-stack-trace]");
        trace.QuerySelector("pre")!.TextContent.ShouldContain(text, Case.Sensitive);
        Text(trace.QuerySelector("button")!).ShouldBe(button);
    });

    [Then(@"^the tag ""([^""]+)"" links to the Runs list filtered by the tag ""([^""]+)""$")]
    public Task ThenTheTagLinksToTheRunsListFilteredByTheTag(string tag, string filter) => TagLinksToTheRunsListAsync(tag, [filter]);

    [Then(@"^the tag ""([^""]+)"" links to the Runs list filtered by the tags ""([^""]+)"" and ""([^""]+)""$")]
    public Task ThenTheTagLinksToTheRunsListFilteredByTheTags(string tag, string first, string second) => TagLinksToTheRunsListAsync(tag, [first, second]);

    private async Task TagLinksToTheRunsListAsync(string tag, string[] filter)
    {
        var navigation = await NavigationAsync();
        string? href = null;
        Assert(page => href = page.FindAll("a.tag[data-tag]").Single(a => Text(a) == tag).GetAttribute("href"));
        var target = new Uri(new Uri(navigation.BaseUri), href);
        target.AbsolutePath.ShouldBe("/runs");
        var query = HttpUtility.ParseQueryString(target.Query);
        query.GetValues("tag").ShouldBe(filter);
        query["run"].ShouldBeNull();
    }

    // ---------------------------------------------------------------- helpers

    private IJobStorage Storage => DashboardSeedSteps.Storage(context);

    /// <summary>Every line of a table that has no header: its first line is one of the values.</summary>
    private static IEnumerable<string[]> Lines(DataTable table) => [[.. table.Header], .. table.Rows.Select(r => r.Values.ToArray())];

    private async Task CreateAsync(JobId id, string name, string queue, DateTimeOffset createdAt, IReadOnlyDictionary<string, string>? tags = null)
    {
        (_id, _name, _queue) = (id, name, queue);
        context.LastJobId = id;
        await Storage.EnqueueAsync(new NewJob
        {
            Id = id, JobName = name, Queue = queue, State = JobState.Enqueued, CreatedAt = createdAt, DueAt = createdAt,
            Tags = tags ?? new Dictionary<string, string>(StringComparer.Ordinal),
        });
    }

    private async Task DeadLetterAsync(string id, string name, string at, string? details)
    {
        var finished = CronlynTestContext.ParseTime(at);
        await CreateAsync(JobId.Parse(id, CultureInfo.InvariantCulture), name, "default", finished.AddSeconds(-10));
        var lease = await AcquireAsync(Worker, finished.AddSeconds(-8));
        var head = details?.Split('\n')[0];
        await CompleteAsync(lease, AttemptOutcome.Failed, JobState.DeadLettered, finished,
            exceptionType: head?[..head.IndexOf(':', StringComparison.Ordinal)], exceptionMessage: head?[(head.IndexOf(':', StringComparison.Ordinal) + 2)..], exceptionDetails: details);
    }

    private async Task<JobLease> AcquireAsync(string node, DateTimeOffset at)
        => await Storage.TryAcquireAsync(new AcquireRequest { NodeId = node, Queues = [_queue], JobNames = [_name], Now = at })
            ?? throw new InvalidOperationException($"The seeded execution of '{_name}' was not acquired at {at:O}.");

    private Task CompleteAsync(
        JobLease lease, AttemptOutcome outcome, JobState state, DateTimeOffset finishedAt, DateTimeOffset? nextDueAt = null, string? errorCode = null,
        string? exceptionType = null, string? exceptionMessage = null, string? exceptionDetails = null, IReadOnlyDictionary<string, string>? metadata = null)
        => Storage.CompleteAttemptAsync(lease, new AttemptCompletion
        {
            Outcome = outcome,
            NewState = state,
            FinishedAt = finishedAt,
            NextDueAt = nextDueAt,
            ErrorCode = errorCode,
            ExceptionType = exceptionType ?? (outcome == AttemptOutcome.Failed ? "System.InvalidOperationException" : null),
            ExceptionMessage = exceptionMessage ?? (outcome == AttemptOutcome.Failed ? "Simulated failure." : null),
            ExceptionDetails = exceptionDetails,
            AttemptMetadata = metadata,
        });

    private async Task<NavigationManager> NavigationAsync() => (await dashboard.BunitAsync()).Services.GetRequiredService<NavigationManager>();

    private async Task<string> AddressAsync()
    {
        var navigation = await NavigationAsync();
        return navigation.ToBaseRelativePath(navigation.Uri);
    }

    /// <summary>Renders the sheet of the execution at <paramref name="address"/> (its job page with <c>run</c> by default), as <paramref name="role"/>.</summary>
    private async Task OpenAsync(string? address, string? role)
    {
        await dashboard.BunitAsync();
        if (role is not null)
        {
            dashboard.Authorization!.SetRoles(role);
            _user = $"{role}@example.com;{role}";
        }

        await RenderAtAsync(address ?? $"jobs/{_name}?run={_id}");
    }

    /// <summary>What the dashboard renders at <paramref name="address"/> for the execution: the sheet, or the page of executions/&lt;id&gt;.</summary>
    private async Task<IRenderedComponent<Bunit.Rendering.ContainerFragment>> RenderAtAsync(string address)
    {
        (await NavigationAsync()).NavigateTo(address);
        return address.StartsWith("executions/", StringComparison.Ordinal)
            ? await dashboard.RenderAsync<ExecutionPage>((nameof(ExecutionPage.Id), address["executions/".Length..]))
            : await dashboard.RenderAsync<ExecutionSheet>((nameof(ExecutionSheet.Id), _id.ToString()));
    }

    private async Task ClickAsync(string label)
    {
        var page = dashboard.Page!;
        page.WaitForAssertion(() => page.FindAll("[data-execution-sheet] button").ShouldContain(b => Text(b) == label));
        await page.FindAll("[data-execution-sheet] button").Single(b => Text(b) == label).ClickAsync(new MouseEventArgs());
        var alerts = page.FindAll(".alert:not(.cr-toast)"); // the toasts are alerts too
        alerts.ShouldBeEmpty(alerts is [var alert, ..] ? alert.TextContent : null);
    }

    private void Assert(Action<IRenderedComponent<Bunit.Rendering.ContainerFragment>> assertion)
    {
        var page = dashboard.Page!;
        page.WaitForAssertion(() => assertion(page));
    }

    /// <summary>The sheet's title (the short id) and the line over it (<c>job · execution</c>), from the title's <c>small</c>.</summary>
    private static (string Title, string Over) Title(IElement small)
        => (Text(small.ParentElement!)[Text(small).Length..].Trim(), Text(small));

    /// <summary>An element's text with its whitespace collapsed, as a reader sees it.</summary>
    private static string Text(IElement element) => string.Join(' ', element.TextContent.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
