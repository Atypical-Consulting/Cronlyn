using Bunit;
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

/// <summary>DashboardOperationsPages.feature: the Queues page, the Workers page and the worker sheet.</summary>
[Binding]
public sealed class DashboardOperationsSteps(CronlynTestContext context, DashboardDriver dashboard)
{
    private readonly Dictionary<string, string> _roles = [];

    // ---------------------------------------------------------------- queues and their backlog

    [Given(@"^the queues by priority are (.+)$")]
    public void GivenTheQueuesByPriorityAre(string list)
    {
        string[] queues = [.. Quoted(list)];
        context.CronlynConfiguration.Add(c => c.Queues = queues);
    }

    [Given(@"^(\d+) ""([^""]+)"" jobs? (?:is|are) enqueued on the queue ""([^""]+)""$")]
    public async Task GivenJobsAreEnqueuedOnTheQueue(int count, string name, string queue)
    {
        // Written through the storage SPI under a name no node registers, so they stay waiting.
        var now = context.Clock.GetUtcNow();
        var jobs = Enumerable.Range(0, count)
            .Select(_ => new NewJob { Id = JobId.New(context.Clock), JobName = name, State = JobState.Enqueued, Queue = queue, CreatedAt = now, DueAt = now })
            .ToList();
        await ReplaySteps.StorageOf(context).EnqueueBatchAsync(jobs);
    }

    [Given(@"^1 ""([^""]+)"" job is scheduled on the queue ""([^""]+)"" for (\S+)$")]
    public async Task GivenAJobIsScheduledOnTheQueue(string name, string queue, string time)
    {
        var now = context.Clock.GetUtcNow();
        await ReplaySteps.StorageOf(context).EnqueueAsync(new NewJob
        {
            Id = JobId.New(context.Clock), JobName = name, State = JobState.Scheduled, Queue = queue, CreatedAt = now, DueAt = CronlynTestContext.ParseTime(time),
        });
    }

    [When(@"^a user in the role ""([^""]+)"" opens the Queues page$")]
    public async Task WhenAUserInTheRoleOpensTheQueuesPage(string role)
    {
        await dashboard.BunitAsync();
        dashboard.Authorization!.SetRoles(role);
        await dashboard.RenderAsync<QueuesPage>();
    }

    [Then(@"^the queues table lists (.+), in that order$")]
    public void ThenTheQueuesTableLists(string list) => QueueRowsShouldBe([.. Quoted(list)]);

    [Then(@"^the queues table lists ""([^""]+)"" only$")]
    public void ThenTheQueuesTableListsOnly(string queue) => QueueRowsShouldBe([queue]);

    [Then(@"^""([^""]+)"" and ""([^""]+)"" show ""([^""]+)"", and ""([^""]+)"" shows ""([^""]+)""$")]
    public void ThenTheyShowAndItShows(string first, string second, string text, string third, string other)
    {
        ThenShows(first, text);
        ThenShows(second, text);
        ThenShows(third, other);
    }

    [Then(@"^""([^""]+)"" and ""([^""]+)"" show ""([^""]+)""$")]
    public void ThenTheyShow(string first, string second, string text)
    {
        ThenShows(first, text);
        ThenShows(second, text);
    }

    /// <summary>"N waiting" is the Waiting cell; any other text is the queue's status ("Active", or the chip "Paused"). The LLM usage page's tiles have their own step.</summary>
    [Then(@"^""(?!(?:Spend today|Calls today|Tokens today|Over budget)"")([^""]+)"" shows ""([^""]+)""$")]
    public void ThenShows(string queue, string text)
    {
        var page = dashboard.Page!;
        page.WaitForAssertion(() =>
        {
            var row = page.Find($"tr[data-queue='{queue}']");
            var cell = text.EndsWith(" waiting", StringComparison.Ordinal)
                ? row.QuerySelector("[data-queue-waiting]")!
                : row.QuerySelector("[data-queue-status] .chip") ?? row.QuerySelector("[data-queue-status]")!;
            Normalized(cell.TextContent).ShouldBe(text);
        });
    }

    [Then(@"^""(?!(?:Spend today|Calls today|Tokens today|Over budget)"")([^""]+)"" shows ""([^""]+)"" with the title ""([^""]+)""$")]
    public void ThenShowsWithTheTitle(string queue, string text, string title)
    {
        ThenShows(queue, text);
        dashboard.Page!.Find($"tr[data-queue='{queue}'] [data-queue-waiting]").GetAttribute("title").ShouldBe(title);
    }

    [Then(@"^no queue row shows ""([^""]+)""$")]
    public void ThenNoQueueRowShows(string text)
        => dashboard.Page!.FindAll("tr[data-queue]").Select(r => r.TextContent).ShouldAllBe(t => !t.Contains(text, StringComparison.Ordinal));

    [Then(@"^no queue row shows a waiting count$")]
    public void ThenNoQueueRowShowsAWaitingCount()
    {
        var page = dashboard.Page!;
        page.FindAll("tr[data-queue]").ShouldNotBeEmpty();
        page.FindAll("[data-queue-waiting]").ShouldBeEmpty();
        page.FindAll("tr[data-queue]").Select(r => r.TextContent).ShouldAllBe(t => !t.Contains("waiting", StringComparison.Ordinal));
    }

    // ---------------------------------------------------------------- pause and resume

    [When(@"^""([^""]+)"" clicks ""Pause"" for the queue ""([^""]+)"" on the Queues page, leaves ""Reason \(optional\)"" empty and clicks ""Pause queue""$")]
    public async Task WhenAUserPausesWithoutAReason(string user, string queue)
    {
        await dashboard.BunitAsync();
        dashboard.Authorization!.SetAuthorized(user);
        var page = await dashboard.RenderAsync<QueuesPage>();
        await page.Find($"tr[data-queue='{queue}'] [data-act='pause']").ClickAsync(new MouseEventArgs());

        var form = page.Find($"[data-queue-form='{queue}'] form");
        Normalized(form.QuerySelector("label")!.TextContent).ShouldBe("Reason (optional)");
        var reason = form.QuerySelector("input[name='reason']")!;
        (reason.GetAttribute("value") ?? "").ShouldBeEmpty();
        reason.GetAttribute("maxlength").ShouldBe("500");
        form.QuerySelector("button[type='submit']")!.TextContent.Trim().ShouldBe("Pause queue");
        await form.SubmitAsync();
        page.FindAll(".alert").ShouldBeEmpty();
    }

    [When(@"^""([^""]+)"" clicks ""Resume"" for the queue ""([^""]+)"" on the Queues page$")]
    public async Task WhenAUserResumes(string user, string queue)
    {
        await dashboard.BunitAsync();
        dashboard.Authorization!.SetAuthorized(user);
        var page = await dashboard.RenderAsync<QueuesPage>();
        await page.Find($"tr[data-queue='{queue}'] [data-act='resume']").ClickAsync(new MouseEventArgs());
        page.FindAll(".alert").ShouldBeEmpty();
    }

    [Then(@"^the queue ""([^""]+)"" is paused with no reason$")]
    public async Task ThenTheQueueIsPausedWithNoReason(string queue)
    {
        var status = await QueueAsync(queue);
        (status.IsPaused, status.PauseReason).ShouldBe((true, null));
    }

    [Then(@"^the queue ""([^""]+)"" is not paused$")]
    public async Task ThenTheQueueIsNotPaused(string queue)
        => (await (await context.EnsureStartedAsync()).Scheduler.GetQueuesAsync()).ShouldNotContain(q => q.Name == queue && q.IsPaused);

    [Then(@"^the queue ""([^""]+)"" is not paused and the queue ""([^""]+)"" is paused$")]
    public async Task ThenTheQueueIsNotPausedAndTheOtherIs(string resumed, string paused)
    {
        (await QueueAsync(resumed)).IsPaused.ShouldBeFalse();
        (await QueueAsync(paused)).IsPaused.ShouldBeTrue();
    }

    [Then(@"^the toast offers ""([^""]+)""$")]
    public async Task ThenTheToastOffers(string action) => (await LastToastAsync()).Options.Action.ShouldBe(action);

    [Then(@"^the toast says ""([^""]+)"" and offers ""([^""]+)""$")]
    public async Task ThenTheToastSays(string message, string action)
    {
        var toast = await LastToastAsync();
        (toast.Message, toast.Options.Action).ShouldBe((message, action));
    }

    [Then(@"^the audit log records ""([^""]+)"" of ""([^""]+)"" by ""([^""]+)""$")]
    public Task ThenTheAuditLogRecords(string action, string target, string actor) => AuditShouldHoldAsync(action, target, actor, succeeded: true);

    [Then(@"^the audit log records the refused ""([^""]+)"" of ""([^""]+)"" and the refused ""([^""]+)"" of ""([^""]+)"" by ""([^""]+)""$")]
    public async Task ThenTheAuditLogRecordsTheRefused(string action, string target, string otherAction, string otherTarget, string actor)
    {
        await AuditShouldHoldAsync(action, target, actor, succeeded: false);
        await AuditShouldHoldAsync(otherAction, otherTarget, actor, succeeded: false);
    }

    // ---------------------------------------------------------------- a reader

    [Given(@"^""([^""]+)"" has a role that maps to ""([^""]+)"" only$")]
    public void GivenAUserHasARoleThatMapsTo(string user, string permission)
    {
        context.ConfigureSecurity(s => s.MapRole("reader", CronlynAuthorization.Parse(permission)!.Value));
        _roles[user] = "reader";
    }

    [When(@"^""([^""]+)"" opens the Queues page$")]
    public async Task WhenAUserOpensTheQueuesPage(string user)
    {
        await dashboard.BunitAsync();
        dashboard.Authorization!.SetAuthorized(user).SetRoles(_roles[user]);
        await dashboard.RenderAsync<QueuesPage>();
    }

    [Then(@"^it shows no ""([^""]+)"" or ""([^""]+)"" button$")]
    public void ThenItShowsNoButton(string first, string second)
    {
        var page = dashboard.Page!;
        page.FindAll("[data-act]").ShouldBeEmpty();
        page.FindAll("button").Select(b => b.TextContent.Trim())
            .ShouldAllBe(t => !t.StartsWith(first, StringComparison.Ordinal) && !t.StartsWith(second, StringComparison.Ordinal));
    }

    [Then(@"^(pausing|resuming) the queue ""([^""]+)"" on the server as ""([^""]+)"" is refused with ""([^""]+)""$")]
    public async Task ThenTheServerRefuses(string action, string queue, string user, string message)
    {
        // The buttons are not rendered, so the action is called as a crafted circuit message would: on the server, as that user.
        dashboard.Authorization!.SetAuthorized(user).SetRoles(_roles[user]);
        var actions = (await dashboard.BunitAsync()).Services.GetRequiredService<DashboardActions>();
        var error = await Should.ThrowAsync<UnauthorizedAccessException>(() => action == "pausing" ? actions.PauseQueueAsync(queue) : actions.ResumeQueueAsync(queue));
        error.Message.ShouldBe(message);
    }

    // ---------------------------------------------------------------- workers

    [Given(@"^the node ""([^""]+)"" sent its last heartbeat (\d+) seconds ago and runs no job$")]
    public Task GivenTheNodeSentItsLastHeartbeatAndRunsNoJob(string nodeId, int seconds) => GivenTheNodeSentItsLastHeartbeat(nodeId, seconds, 0, "");

    [Given(@"^the node ""([^""]+)"" sent its last heartbeat (\d+) seconds ago and runs (\d+) ""([^""]+)"" jobs?$")]
    public async Task GivenTheNodeSentItsLastHeartbeat(string nodeId, int seconds, int count, string name)
    {
        var storage = ReplaySteps.StorageOf(context);
        var now = context.Clock.GetUtcNow();
        await storage.HeartbeatAsync(new NodeInfo { NodeId = nodeId, StartedAt = now.AddHours(-1) }, now.AddSeconds(-seconds));
        for (var i = 0; i < count; i++)
        {
            // Claimed from a queue no node knows, under that node's id: the job runs there until the scenario ends.
            await storage.EnqueueAsync(new NewJob { Id = JobId.New(context.Clock), JobName = name, State = JobState.Enqueued, Queue = ReplaySteps.Held, CreatedAt = now, DueAt = now });
            (await storage.TryAcquireAsync(new AcquireRequest { NodeId = nodeId, Queues = [ReplaySteps.Held], JobNames = [name], Now = now })).ShouldNotBeNull();
        }
    }

    [Given(@"^the node ""([^""]+)"" was marked lost with its last heartbeat at (\S+)$")]
    public async Task GivenTheNodeWasMarkedLost(string nodeId, string time)
    {
        var storage = ReplaySteps.StorageOf(context);
        var last = CronlynTestContext.ParseTime(time);
        await storage.HeartbeatAsync(new NodeInfo { NodeId = nodeId, StartedAt = last.AddHours(-1) }, last);
        await storage.MarkDeadNodesAsync(new Dictionary<string, DateTimeOffset> { [nodeId] = last }, context.Clock.GetUtcNow());
    }

    [Given(@"^the node ""([^""]+)"" stopped gracefully at (\S+)$")]
    public async Task GivenTheNodeStoppedGracefully(string nodeId, string time)
    {
        var storage = ReplaySteps.StorageOf(context);
        var at = CronlynTestContext.ParseTime(time);
        await storage.HeartbeatAsync(new NodeInfo { NodeId = nodeId, StartedAt = at.AddHours(-1) }, at);
        await storage.StopNodeAsync(nodeId, at);
    }

    [When(@"^an operator opens the Workers page$")]
    [When(@"^they open the Workers page$")]
    public Task WhenAnOperatorOpensTheWorkersPage() => dashboard.RenderAsync<WorkersPage>();

    [Then(@"^(?:the workers table|it) shows ""([^""]+)"" as ""([^""]+)"", running (\d+), with the last heartbeat ""([^""]+)""$")]
    public void ThenTheWorkersTableShowsRunning(string nodeId, string status, int running, string heartbeat)
        => WorkerRowShouldBe(nodeId, status, running.ToString(System.Globalization.CultureInfo.InvariantCulture), heartbeat);

    [Then(@"^the workers table shows ""([^""]+)"" as ""([^""]+)"", with the last heartbeat ""([^""]+)""$")]
    public void ThenTheWorkersTableShows(string nodeId, string status, string heartbeat) => WorkerRowShouldBe(nodeId, status, null, heartbeat);

    [Then(@"^the workers table shows ""([^""]+)"" as ""([^""]+)"" with no running count$")]
    public void ThenTheWorkersTableShowsWithNoRunningCount(string nodeId, string status)
    {
        WorkerRowShouldBe(nodeId, status, null, null);
        dashboard.Page!.FindAll("[data-node-running]").ShouldBeEmpty();
        dashboard.Page!.FindAll("th").Select(h => h.TextContent.Trim()).ShouldNotContain("Running");
    }

    [Then(@"^it does not list ""([^""]+)"" or ""([^""]+)""$")]
    public void ThenItDoesNotList(string first, string second)
    {
        var listed = dashboard.Page!.FindAll("tr[data-node]").Select(r => r.GetAttribute("data-node")).ToList();
        listed.ShouldNotBeEmpty();
        listed.ShouldNotContain(first);
        listed.ShouldNotContain(second);
    }

    [When(@"^an operator opens the Workers page and clicks ""([^""]+)""$")]
    public async Task WhenAnOperatorOpensTheWorkersPageAndClicks(string nodeId)
    {
        await dashboard.RenderAsync<WorkersPage>();
        await ClickWorkerAsync(nodeId);
    }

    [When(@"^the operator closes the sheet and clicks ""([^""]+)""$")]
    public async Task WhenTheOperatorClosesTheSheetAndClicks(string nodeId)
    {
        await dashboard.Page!.Find("dialog[open] .sheet-close").ClickAsync(new MouseEventArgs());
        dashboard.Page!.FindAll("dialog[open]").ShouldBeEmpty();
        await ClickWorkerAsync(nodeId);
    }

    [Then(@"^the sheet ""([^""]+)"" shows ""([^""]+)"" and ""([^""]+)""$")]
    public void ThenTheSheetShows(string nodeId, string chip, string detail)
    {
        var page = dashboard.Page!;
        page.WaitForAssertion(() =>
        {
            var box = page.Find("dialog[open] .modal-box.sheet");
            page.Find($"[id='{box.GetAttribute("aria-labelledby")}']").TextContent.Trim().ShouldBe(nodeId);
            var sheet = page.Find($"[data-sheet-node='{nodeId}']");
            Normalized(sheet.QuerySelector(".chip")!.TextContent).ShouldBe(chip);
            var cell = sheet.QuerySelector("[data-node-running]") ?? sheet.QuerySelector("[data-node-lost]")!;
            Normalized(cell.TextContent).ShouldBe(detail);
        });
    }

    [Then(@"^its ""Running now"" list shows the (\d+) running ""([^""]+)"" executions, each linking to the job ""([^""]+)"" and to its execution$")]
    public async Task ThenItsRunningNowListShows(int count, string name, string job)
    {
        var page = dashboard.Page!;
        var nodeId = page.Find("[data-sheet-node]").GetAttribute("data-sheet-node");
        var running = (await context.JobStorage.QueryJobsAsync(new JobQuery { NodeId = nodeId, States = [JobState.Running] })).Items;
        running.Count.ShouldBe(count);
        running.ShouldAllBe(j => j.JobName == name);

        var rows = page.FindAll("[data-sheet-node] li[data-run]");
        rows.Select(r => r.GetAttribute("data-run")).ShouldBe(running.Select(j => j.Id.ToString()), ignoreOrder: true);
        foreach (var row in rows)
        {
            var links = row.QuerySelectorAll("a").Select(a => a.GetAttribute("href")).ToList();
            links.ShouldBe([$"jobs/{job}", $"executions/{row.GetAttribute("data-run")}"]);
        }
    }

    // ---------------------------------------------------------------- navigation

    [Then(@"^the sidebar group ""([^""]+)"" lists ""([^""]+)"", ""([^""]+)"" and ""([^""]+)"", in that order, with ""([^""]+)"" linking to ""([^""]+)""$")]
    public async Task ThenTheSidebarGroupLists(string group, string first, string second, string third, string label, string address)
    {
        await OpenLayoutAsync();
        var items = new List<(string Group, string Label, string Href)>();
        var current = "";
        foreach (var element in dashboard.Page!.Find("nav#sidenav").Children)
        {
            if (element.ClassList.Contains("menu-title"))
            {
                current = element.TextContent.Trim();
            }
            else
            {
                items.Add((current, element.QuerySelector("span")!.TextContent.Trim(), Address(element.GetAttribute("href")!)));
            }
        }

        items.Where(i => i.Group == group).Select(i => i.Label).Where(l => l == first || l == second || l == third).ShouldBe([first, second, third]);
        items.Single(i => i.Label == label).Href.ShouldBe(address);
    }

    [When(@"^the operator types ""([^""]+)"" in the command palette$")]
    public async Task WhenTheOperatorTypesInTheCommandPalette(string typed)
    {
        await OpenLayoutAsync();
        await dashboard.Page!.Find("button[data-command-palette]").ClickAsync(new MouseEventArgs());
        await dashboard.Page!.Find(".modal-box.palette input[name=q]").InputAsync(new ChangeEventArgs { Value = typed });
    }

    [Then(@"^the palette offers ""([^""]+)"", which opens ""([^""]+)""$")]
    public void ThenThePaletteOffers(string label, string address)
    {
        var option = dashboard.Page!.FindAll(".modal-box.palette [role=option]").Single(o => o.QuerySelector("span:not(.k)")!.TextContent.Trim() == label);
        Address(option.GetAttribute("href")!).ShouldBe(address);
    }

    // ---------------------------------------------------------------- helpers

    private Task OpenLayoutAsync()
    {
        RenderFragment overview = builder =>
        {
            builder.OpenComponent<Home>(0);
            builder.CloseComponent();
        };
        return dashboard.RenderAsync<DashboardLayout>((nameof(DashboardLayout.ChildContent), overview));
    }

    private void QueueRowsShouldBe(string[] queues)
    {
        var page = dashboard.Page!;
        page.WaitForAssertion(() => page.FindAll("tr[data-queue]").Select(r => r.GetAttribute("data-queue")).ShouldBe(queues));
    }

    private void WorkerRowShouldBe(string nodeId, string status, string? running, string? heartbeat)
    {
        var page = dashboard.Page!;
        page.WaitForAssertion(() =>
        {
            var row = page.Find($"tr[data-node='{nodeId}']");
            Normalized(row.QuerySelector("[data-node-status]")!.TextContent).ShouldBe(status);
            if (running is not null)
            {
                row.QuerySelector("[data-node-running]")!.TextContent.Trim().ShouldBe(running);
            }

            if (heartbeat is not null)
            {
                row.QuerySelector("[data-node-heartbeat]")!.TextContent.Trim().ShouldBe(heartbeat);
            }
        });
    }

    private async Task ClickWorkerAsync(string nodeId)
    {
        var page = dashboard.Page!;
        page.WaitForAssertion(() => page.Find($"tr[data-node='{nodeId}'] button.rb"));
        await page.Find($"tr[data-node='{nodeId}'] button.rb").ClickAsync(new MouseEventArgs());
    }

    private async Task<QueueStatus> QueueAsync(string queue) => (await context.Scheduler.GetQueuesAsync()).Single(q => q.Name == queue);

    private async Task AuditShouldHoldAsync(string action, string target, string actor, bool succeeded)
    {
        var entry = (await context.JobStorage.QueryAuditAsync(new AuditQuery { Target = target, Action = action })).Items.ShouldHaveSingleItem();
        (entry.Actor, entry.Source, entry.Succeeded).ShouldBe((actor, DashboardActions.Source, succeeded));
    }

    private async Task<SnackbarMessage> LastToastAsync()
    {
        var shown = (await dashboard.BunitAsync()).Services.GetRequiredService<ISnackbar>().Shown;
        shown.ShouldNotBeEmpty();
        return shown[^1];
    }

    /// <summary>A link of the dashboard (relative to its root, <c>/cronlyn/</c>) as an address.</summary>
    private static string Address(string href) => href == "./" ? "/cronlyn" : "/cronlyn/" + href;

    private static IEnumerable<string> Quoted(string list) => list.Split('"').Where((_, i) => i % 2 == 1);

    private static string Normalized(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
