using System.Net;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Bunit;
using Cronlyn.Dashboard;
using Cronlyn.Dashboard.Internal;
using Cronlyn.Dashboard.Internal.Pages;
using Cronlyn.Storage;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Cronlyn.Specs.Steps.Dashboard;

/// <summary>DASH work package: Dashboard.feature. Components and live updates through bUnit, authorization through a TestServer app.</summary>
[Binding]
public sealed class DashboardSteps(CronlynTestContext context, DashboardDriver dashboard)
{
    private static readonly string[] Actions = ["Retry", "Cancel", "Delete", "Trigger now", "Pause…", "Change schedule…"];

    private const string Running = "import-catalog";
    private const string Succeeding = "send-welcome-email";
    private const string Failing = "sync-invoices";
    private const string Recurring = "nightly-report";
    private const string Viewer = "viewer@example.com;viewer";
    private const string Admin = "admin@example.com;admin";

    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _proceed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _progressed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string? _loggingJob;

    // ---------------------------------------------------------------- live activity

    [Given(@"^the dashboard is mapped at ""([^""]+)""$")]
    public void GivenTheDashboardIsMappedAt(string path)
    {
        path.ShouldBe("/cronlyn"); // the default path, which the components do not depend on
        context.RegisterJob(Running);
        context.RegisterJob(Succeeding);
        context.RegisterJob(Failing, job => job.Retry = RetryPolicy.Exponential(1, TimeSpan.FromSeconds(1)));
        context.Runs.Throw(Failing, () => new InvalidOperationException("Simulated failure."));
        context.Runs.SetBehaviour(Running, async run =>
        {
            _started.TrySetResult();
            await _finish.Task.WaitAsync(run.CancellationToken);
        });
    }

    [When(@"^a job starts, succeeds or fails$")]
    public async Task WhenAJobStartsSucceedsOrFails()
    {
        // The page is open before anything happens; the test never renders it again.
        await dashboard.RenderAsync<RunsPage>();
        await context.EnqueueAsync(Succeeding);
        await context.EnqueueAsync(Failing);
        await context.WaitUntilIdleAsync();
        await context.EnqueueAsync(Running);
        await _started.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Then(@"^the dashboard shows the new state without a page reload$")]
    public async Task ThenTheDashboardShowsTheNewStateWithoutAPageReload()
    {
        dashboard.RefreshUntil(() =>
        {
            AssertState(Succeeding, JobState.Succeeded);
            AssertState(Failing, JobState.DeadLettered);
            AssertState(Running, JobState.Running);
        });

        _finish.TrySetResult();
        await context.WaitUntilIdleAsync();
        dashboard.RefreshUntil(() => AssertState(Running, JobState.Succeeded));
    }

    private void AssertState(string jobName, JobState state)
    {
        var row = dashboard.Page!.FindAll("tr[data-job-id]").SingleOrDefault(r => r.QuerySelector("td[data-label=Job] > a")?.TextContent.Trim() == jobName);
        row.ShouldNotBeNull($"'{jobName}' is not listed.");
        (row.QuerySelector("[data-state]")?.GetAttribute("data-state")).ShouldBe(state.ToString());
    }

    // ---------------------------------------------------------------- logs and progress

    [Given(@"^""([^""]+)"" logs through ILogger and reports (\d+)% progress$")]
    public void GivenLogsThroughILoggerAndReportsProgress(string name, int percent)
    {
        context.RegisterJob(name);
        context.Runs.SetBehaviour(name, async run =>
        {
            var logger = run.Context.Services.GetRequiredService<ILoggerFactory>().CreateLogger(name);
            logger.LogInformation("Importing the catalog");
            await run.Context.ReportProgressAsync(percent);
            _started.TrySetResult();

            await _proceed.Task.WaitAsync(run.CancellationToken);
            logger.LogInformation("Imported 800 products");
            await run.Context.ReportProgressAsync(80);
            _progressed.TrySetResult();

            await _finish.Task.WaitAsync(run.CancellationToken);
        });
        _loggingJob = name;
    }

    [When(@"^an operator opens the running execution$")]
    public async Task WhenAnOperatorOpensTheRunningExecution()
    {
        var id = await context.EnqueueAsync(_loggingJob!);
        await _started.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await dashboard.RenderAsync<ExecutionSheet>((nameof(ExecutionSheet.Id), id.ToString()));
    }

    [Then(@"^its log lines and its progress appear live$")]
    public async Task ThenItsLogLinesAndItsProgressAppearLive()
    {
        dashboard.RefreshUntil(() =>
        {
            dashboard.Page!.Find("[data-logs]").TextContent.ShouldContain("Importing the catalog", Case.Sensitive);
            dashboard.Page!.Find("[data-progress]").GetAttribute("data-progress").ShouldBe("40");
        });

        // While the page stays open, the job goes on: the new line and the new progress show up.
        _proceed.TrySetResult();
        await _progressed.Task.WaitAsync(TimeSpan.FromSeconds(30));
        dashboard.RefreshUntil(() =>
        {
            dashboard.Page!.Find("[data-logs]").TextContent.ShouldContain("Imported 800 products", Case.Sensitive);
            dashboard.Page!.Find("[data-progress]").GetAttribute("data-progress").ShouldBe("80");
        });

        _finish.TrySetResult();
        await context.WaitUntilIdleAsync();
    }

    // ---------------------------------------------------------------- actions

    /// <summary>The audit action of the button the operator clicked.</summary>
    private string? _audited;

    [When(@"^an operator clicks ""([^""]+)""$")]
    public async Task WhenAnOperatorClicks(string action)
    {
        var id = context.LastJobId ?? throw new InvalidOperationException("No job in this scenario.");
        var page = await dashboard.RenderAsync<ExecutionSheet>((nameof(ExecutionSheet.Id), id.ToString()));
        var button = page.FindAll("button").Single(b => b.TextContent.Trim() == action);
        _audited = action == "Run again" ? "run-again" : action.ToLowerInvariant();
        await button.ClickAsync(new MouseEventArgs());
        var alerts = page.FindAll(".alert:not(.cr-toast)"); // the toast of the action is an alert too
        alerts.ShouldBeEmpty(alerts is [var alert, ..] ? alert.TextContent : null);
    }

    [Then(@"^the action is recorded in the audit log with the operator's identity$")]
    public async Task ThenTheActionIsRecordedInTheAuditLogWithTheOperatorsIdentity()
    {
        var audit = await context.JobStorage.QueryAuditAsync(new AuditQuery { Target = context.LastJobId!.Value.ToString() });
        var entry = audit.Items.Where(e => e.Action == (_audited ?? "retry")).ShouldHaveSingleItem();
        (entry.Actor, entry.Source, entry.Succeeded).ShouldBe((DashboardDriver.Operator, DashboardActions.Source, true));
    }

    [Then(@"^the page shows a summary, the probable cause and suggested fixes$")]
    public void ThenThePageShowsAnExplanation()
    {
        var page = dashboard.Page!;
        page.Find("[data-explanation-summary]").TextContent.ShouldNotBeNullOrWhiteSpace();
        page.Find("[data-explanation-cause]").TextContent.ShouldNotBeNullOrWhiteSpace();
        page.FindAll("[data-explanation-fixes] li").ShouldNotBeEmpty();
    }

    // ---------------------------------------------------------------- authorization

    [When(@"^an anonymous user opens ""([^""]+)""$")]
    public async Task WhenAnAnonymousUserOpens(string path)
        => dashboard.Response = await dashboard.GetAsync(path, user: null);

    [When(@"^a request to ""([^""]+)"" comes from a non-local address$")]
    public async Task WhenARequestComesFromANonLocalAddress(string path)
    {
        var server = (await dashboard.AppAsync()).GetTestServer();
        var http = await server.SendAsync(request =>
        {
            request.Request.Method = "GET";
            request.Request.Path = path;
            request.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.10");
        });
        dashboard.Response = new HttpResponseMessage((HttpStatusCode)http.Response.StatusCode);
    }

    [Then(@"^access is denied$")]
    public void ThenAccessIsDenied()
        => dashboard.Response!.StatusCode.ShouldBeOneOf(HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden);

    // ---------------------------------------------------------------- read-only role

    [Given(@"^a user whose role maps to ""([^""]+)"" only$")]
    public void GivenAUserWhoseRoleMapsToOnly(string permission)
    {
        dashboard.UseViewerAndAdmin(CronlynAuthorization.Parse(permission)!.Value);
        context.RegisterJob(Recurring, job => job.RunOn("0 1 * * *"));
    }

    [When(@"^they open a job$")]
    public async Task WhenTheyOpenAJob()
    {
        await context.EnsureStartedAsync();
        context.LastJobId = await context.Scheduler.TriggerRecurringAsync(Recurring);
        await context.WaitUntilIdleAsync();

        var response = await dashboard.GetAsync($"/cronlyn/jobs/{Recurring}", Viewer);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        dashboard.Html = await response.Content.ReadAsStringAsync();
    }

    [Then(@"^they can see its history$")]
    public void ThenTheyCanSeeItsHistory()
        => dashboard.Html!.ShouldContain($"data-job-id=\"{context.LastJobId}\"", Case.Sensitive);

    [Then(@"^the ""Retry"", ""Cancel"", ""Delete"", ""Trigger now"", ""Pause…"" and ""Change schedule…"" actions are hidden$")]
    public async Task ThenTheActionsAreHidden()
    {
        // The page's content only: the reconnect dialog has its own Retry and Resume, for the connection, not for jobs.
        static string Main(string html) => new HtmlParser().ParseDocument(html).QuerySelector("main")!.InnerHtml;

        var viewer = Main(dashboard.Html!);
        foreach (var action in Actions)
        {
            viewer.ShouldNotContain($">{action}</button>", Case.Sensitive);
        }

        viewer.ShouldNotContain(">Run again</button>", Case.Sensitive);

        // The same page shows them to an admin, so the check above looks for the right markup (Run again in place of Retry: the execution succeeded).
        var admin = Main(await (await dashboard.GetAsync($"/cronlyn/jobs/{Recurring}", Admin)).Content.ReadAsStringAsync());
        foreach (var action in Actions)
        {
            admin.ShouldContain($">{(action == "Retry" ? "Run again" : action)}</button>", Case.Sensitive);
        }
    }

    [Then(@"^calling those actions directly on the server is refused$")]
    public async Task ThenCallingThoseActionsDirectlyOnTheServerIsRefused()
    {
        // The server-side entry point of every action, in a scope authenticated as the viewer (as a circuit is).
        var app = await dashboard.AppAsync();
        await using var scope = app.Services.CreateAsyncScope();
        var authentication = (IHostEnvironmentAuthenticationStateProvider)scope.ServiceProvider.GetRequiredService<AuthenticationStateProvider>();
        authentication.SetAuthenticationState(Task.FromResult(new AuthenticationState(TestUserHandler.Principal(Viewer))));
        var actions = scope.ServiceProvider.GetRequiredService<DashboardActions>();
        var id = context.LastJobId!.Value;

        Func<Task>[] calls =
        [
            () => actions.RetryAsync(id),
            () => actions.CancelAsync(id),
            () => actions.DeleteAsync(id),
            () => actions.TriggerAsync(Recurring),
            () => actions.PauseAsync(Recurring),
            () => actions.ResumeAsync(Recurring),
            () => actions.ChangeScheduleAsync(Recurring, "0 2 * * *", null),
        ];
        foreach (var call in calls)
        {
            (await Should.ThrowAsync<UnauthorizedAccessException>(call)).ShouldBeOfType<UnauthorizedAccessException>(); // this exact type, not a subclass
        }

        (await context.Scheduler.GetJobAsync(id)).ShouldNotBeNull();
        var recurring = await context.JobStorage.GetRecurringJobAsync(Recurring);
        (recurring!.Schedule.Cron, recurring.IsPaused).ShouldBe(("0 1 * * *", false));
        // Each refusal is audited as a failed action of the viewer, and nothing else came from the dashboard.
        var audit = (await context.JobStorage.QueryAuditAsync(new AuditQuery { Source = DashboardActions.Source })).Items;
        audit.Count.ShouldBe(calls.Length);
        audit.ShouldAllBe(entry => !entry.Succeeded && entry.Actor == "viewer@example.com");
        audit.Select(e => e.Action).Order().ShouldBe(["cancel", "delete", "pause", "resume", "retry", "trigger", "update-schedule"]);
    }

    // ---------------------------------------------------------------- secrets in logs

    private const string Secret = Cronlyn.Specs.Steps.AI.FailureDiagnosisSteps.LoggedPassword;

    [Given(@"^an execution whose log line, logged exception and attempt error contain a connection string with a password$")]
    public async Task GivenAnExecutionWithSecretsInItsLogsAndError()
    {
        var connection = $"Server=sql01;Database=billing;User Id=sync;Password={Secret};";
        var storage = context.SharedInMemoryStorage;
        var at = context.Clock.GetUtcNow();
        var id = JobId.New(context.Clock);
        await storage.EnqueueAsync(new NewJob { Id = id, JobName = Failing, State = JobState.Enqueued, CreatedAt = at, DueAt = at });
        var lease = await storage.TryAcquireAsync(new AcquireRequest { NodeId = "node-1", Queues = ["default"], JobNames = [Failing], Now = at });
        await storage.AppendLogsAsync(
        [
            new ExecutionLogEntry { JobId = id, Attempt = 1, Timestamp = at, Level = LogLevel.Information, Message = $"Connecting with {connection}" },
            new ExecutionLogEntry
            {
                JobId = id, Attempt = 1, Timestamp = at.AddSeconds(1), Level = LogLevel.Error, Message = "The connection failed",
                Exception = $"System.InvalidOperationException: Cannot open {connection}",
            },
        ]);
        await storage.CompleteAttemptAsync(lease!, new AttemptCompletion
        {
            Outcome = AttemptOutcome.Failed,
            NewState = JobState.DeadLettered,
            FinishedAt = at.AddSeconds(2),
            ExceptionType = "System.InvalidOperationException",
            ExceptionMessage = $"Cannot open {connection}",
            ExceptionDetails = $"System.InvalidOperationException: Cannot open {connection}",
        });
        context.LastJobId = id;
    }

    [When(@"^a user with ""([^""]+)"" opens the execution$")]
    public async Task WhenAUserWithOpensTheExecution(string permissions)
    {
        var granted = permissions.Split(',').Aggregate(CronlynPermissions.None, (p, name) => p | CronlynAuthorization.Parse(name)!.Value);
        context.ConfigureSecurity(s => s.MapRole("reader", granted));
        var response = await dashboard.GetAsync($"/cronlyn/executions/{context.LastJobId}", "reader@example.com;reader");
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var html = await response.Content.ReadAsStringAsync();
        html.ShouldContain("Cannot open"); // the attempt error and the logged exception are on the page...
        html.ShouldContain("Connecting with");
        context.LastResult = html; // ...and the shared step checks that no password is left
    }

    [When(@"^an operator clicks ""([^""]+)"" for the queue ""([^""]+)"" on the dashboard$")]
    public async Task WhenAnOperatorClicksForTheQueue(string action, string queue)
    {
        var page = await dashboard.RenderAsync<QueuesPage>();
        var button = page.Find($"tr[data-queue='{queue}'] [data-act]");
        button.TextContent.ShouldStartWith(action);
        await button.ClickAsync(new MouseEventArgs());
        if (page.FindAll($"[data-queue-form='{queue}'] form") is [var form])
        {
            await form.SubmitAsync(); // Pause opens the row's reason form: paused with no reason
        }

        page.FindAll(".alert").ShouldBeEmpty();
    }

    [Then(@"^the dashboard lists the queue ""([^""]+)"" as paused$")]
    public void ThenTheDashboardListsTheQueueAsPaused(string queue)
    {
        var page = dashboard.Page!;
        page.WaitForAssertion(() => page.Find($"tr[data-queue='{queue}'] .chip").TextContent.Trim().ShouldBe("Paused"));
    }

    [When(@"^an operator backfills ""([^""]+)"" from (\S+) to (\S+) on its page$")]
    public async Task WhenAnOperatorBackfills(string name, string first, string last)
    {
        var page = await dashboard.RenderAsync<JobPage>((nameof(JobPage.Name), name));
        var form = page.Find("form[aria-label='Backfill a past range']");
        form.QuerySelector("input[name='backfillFrom']")!.Change(Local(first));
        form.QuerySelector("input[name='backfillTo']")!.Change(Local(last));
        // Backfill stays disabled until Preview counted the range.
        await page.FindAll("form[aria-label='Backfill a past range'] button").Single(b => b.TextContent.Trim() == "Preview").ClickAsync(new MouseEventArgs());
        await page.Find("form[aria-label='Backfill a past range']").SubmitAsync();
        await context.WaitUntilIdleAsync();
    }

    [Then(@"^the page reports ""([^""]+)""$")]
    public void ThenThePageReports(string message)
    {
        var page = dashboard.Page!;
        page.FindAll(".alert").Select(a => a.TextContent).ShouldBeEmpty();
        page.WaitForAssertion(() => page.Find("[data-backfill-result]").TextContent.Trim().ShouldBe(message));
    }

    [When(@"^an operator opens the page of ""([^""]+)""$")]
    public Task WhenAnOperatorOpensThePageOf(string name) => dashboard.RenderAsync<JobPage>((nameof(JobPage.Name), name));

    [Then(@"^the page explains ""(.+)""$")]
    public void ThenThePageExplains(string message)
    {
        var page = dashboard.Page!;
        page.WaitForAssertion(() => page.FindAll("[data-diagnosis] li .v").Select(v => v.TextContent).ShouldContain(message));
    }

    // ---------------------------------------------------------------- reconnect dialog

    [When(@"^the browser loads ""([^""]+)""$")]
    public async Task WhenTheBrowserLoads(string path)
    {
        var response = await dashboard.GetAsync(path, user: null);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        dashboard.Html = await response.Content.ReadAsStringAsync();
    }

    [Then(@"^the page holds the dialog ""([^""]+)"" and loads its script from the dashboard's static assets$")]
    public void ThenThePageHoldsTheDialog(string id)
    {
        // blazor.web.js looks the dialog up by this id; without it, it draws its own unstyled one in a shadow root.
        var page = new HtmlParser().ParseDocument(dashboard.Html!);
        (page.GetElementById(id)?.LocalName).ShouldBe("dialog", dashboard.Html);
        page.QuerySelectorAll("script[type='module']").Select(s => s.GetAttribute("src"))
            .ShouldContain("_content/Cronlyn.Dashboard/Components/App.razor.js");
    }

    [Then(@"^the dialog says (.+)$")]
    public void ThenTheDialogSays(string texts)
    {
        var text = string.Join(' ', ReconnectDialog().TextContent.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        foreach (var expected in QuotedTexts(texts))
        {
            text.ShouldContain(expected, Case.Sensitive);
        }
    }

    [Then(@"^the dialog offers (.+)$")]
    public void ThenTheDialogOffers(string actions)
        => ReconnectDialog().QuerySelectorAll("button").Select(b => b.TextContent.Trim()).Distinct().Order(StringComparer.Ordinal)
            .ShouldBe(QuotedTexts(actions).Order(StringComparer.Ordinal));

    [Then(@"^the top bar's connection indicator has the labels (.+) next to its live one$")]
    public void ThenTheConnectionIndicatorHasTheLabels(string labels)
    {
        // The page is prerendered before the circuit starts, so its live label reads "Connecting"; App.razor.js shows the others.
        var indicator = new HtmlParser().ParseDocument(dashboard.Html!).QuerySelector("[data-connection-indicator]")
            ?? throw new InvalidOperationException($"The top bar has no connection indicator:\n{dashboard.Html}");
        indicator.Children.Select(label => label.TextContent.Trim()).ShouldBe(["Connecting", .. QuotedTexts(labels)]);
    }

    private IElement ReconnectDialog()
        => new HtmlParser().ParseDocument(dashboard.Html!).GetElementById("components-reconnect-modal")
            ?? throw new InvalidOperationException($"The page has no reconnect dialog:\n{dashboard.Html}");

    private static string[] QuotedTexts(string list) => [.. list.Split('"').Where((_, i) => i % 2 == 1)];

    /// <summary>What a datetime-local input sends: the UTC time the operator typed, without an offset.</summary>
    internal static string Local(string time) => CronlynTestContext.ParseTime(time).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
}
