using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Bunit;
using Bunit.Rendering;
using Cronlyn.Dashboard;
using Cronlyn.Dashboard.Internal;
using Cronlyn.Dashboard.Internal.Pages;
using Cronlyn.Dashboard.Internal.Scene;
using Cronlyn.Specs.Steps.Shared;
using Cronlyn.Storage;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Specs.Steps.Dashboard;

/// <summary>
/// DashboardFactoryFloor.feature: the queues scene. The scenarios run in client mode (no node claims jobs or sends heartbeats), so every
/// queue, worker and execution is exactly what the Given steps write through the storage SPI.
/// </summary>
[Binding]
public sealed partial class DashboardFactoryFloorSteps(CronlynTestContext context, DashboardDriver dashboard)
{
    private const string Floor = "Dashboard factory floor";
    private const string SpecJob = "spec-job";

    private readonly List<string> _queues = [];
    private readonly Dictionary<string, string> _roles = [];
    private int _seen;

    [BeforeScenario]
    [Scope(Feature = Floor)]
    public void UseClientMode() => context.ClientMode = true;

    // ---------------------------------------------------------------- the floor's contents

    [Given(@"^the queues (.+), highest priority first$")]
    public void GivenTheQueues(string list) => ConfigureQueues([.. Quoted(list)]);

    [Given(@"^the queue ""([^""]+)""$")]
    [Given(@"^the queue ""([^""]+)"" is active$")]
    public void GivenTheQueue(string queue) => ConfigureQueues([queue]);

    [Given(@"^(\d+) jobs wait in ""([^""]+)"", (\d+) in ""([^""]+)"" and none in ""([^""]+)""$")]
    public async Task GivenJobsWaitIn(int first, string firstQueue, int second, string secondQueue, string _)
    {
        await WaitAsync(first, firstQueue);
        await WaitAsync(second, secondQueue);
    }

    [Given(@"^(\d+) jobs wait in ""([^""]+)""$")]
    public Task GivenJobsWaitInQueue(int count, string queue) => WaitAsync(count, queue);

    [Given(@"^""([^""]+)"" paused the queue ""([^""]+)"" with the reason ""([^""]+)""$")]
    public async Task GivenAUserPausedTheQueue(string user, string queue, string reason)
    {
        var bunit = await dashboard.BunitAsync();
        dashboard.Authorization!.SetAuthorized(user);
        await bunit.Services.GetRequiredService<DashboardActions>().PauseQueueAsync(queue, reason);
        dashboard.Authorization.SetAuthorized(DashboardDriver.Operator);
    }

    [Given(@"^the live workers (.+), none running a job$")]
    public async Task GivenTheLiveWorkers(string list)
    {
        foreach (var node in Quoted(list))
        {
            await HeartbeatAsync(node, context.Clock.GetUtcNow());
        }
    }

    [Given(@"^the live worker ""([^""]+)"" running (\d+) jobs and the live worker ""([^""]+)"" running none$")]
    public async Task GivenTheLiveWorkerRunning(string busy, int count, string idle)
    {
        await HeartbeatAsync(busy, context.Clock.GetUtcNow());
        await RunAsync(busy, [.. Enumerable.Repeat("import-catalog", count)]);
        await HeartbeatAsync(idle, context.Clock.GetUtcNow());
    }

    [Given(@"^the live worker ""([^""]+)"" running ""([^""]+)"" and ""([^""]+)"", its last heartbeat at (\S+)$")]
    public async Task GivenTheLiveWorkerRunningJobs(string node, string first, string second, string time)
    {
        await HeartbeatAsync(node, CronlynTestContext.ParseTime(time));
        await RunAsync(node, [first, second]);
    }

    [Given(@"^the worker ""([^""]+)"" marked dead, its last heartbeat at (\S+)$")]
    public async Task GivenTheWorkerMarkedDead(string node, string time)
    {
        var last = CronlynTestContext.ParseTime(time);
        await HeartbeatAsync(node, last);
        await ReplaySteps.StorageOf(context).MarkDeadNodesAsync(new Dictionary<string, DateTimeOffset> { [node] = last }, context.Clock.GetUtcNow());
    }

    [Given(@"^(\d+) executions succeeded$")]
    public Task GivenExecutionsSucceeded(int count) => FinishAsync(count, SpecJob, "default", JobState.Succeeded);

    [Given(@"^(\d+) executions of ""([^""]+)"" succeeded$")]
    public Task GivenExecutionsOfSucceeded(int count, string name) => FinishAsync(count, JobOf(name), QueueOf(name), JobState.Succeeded);

    [Given(@"^(\d+) dead-lettered executions with the error code ""([^""]+)""$")]
    public Task GivenDeadLetteredWithCode(int count, string code) => FinishAsync(count, SpecJob, "default", JobState.DeadLettered, code: code);

    [Given(@"^(\d+) dead-lettered executions whose last attempt threw ""([^""]+)""$")]
    public Task GivenDeadLetteredThatThrew(int count, string type) => FinishAsync(count, SpecJob, "default", JobState.DeadLettered, exception: type);

    [Given(@"^(\d+) dead-lettered executions of ""([^""]+)"" whose last attempt threw ""([^""]+)""$")]
    public Task GivenDeadLetteredOfThatThrew(int count, string name, string type) => FinishAsync(count, name, "default", JobState.DeadLettered, exception: type);

    [Given(@"^dead-lettered executions with the error codes ""CRN-A"" to ""CRN-K"", 11 codes with one execution each$")]
    public async Task GivenDeadLetteredWithElevenCodes()
    {
        for (var c = 'A'; c <= 'K'; c++)
        {
            await FinishAsync(1, SpecJob, "default", JobState.DeadLettered, code: $"CRN-{c}");
        }
    }

    [Given(@"^the clock advances by (\d+) hours$")]
    [Scope(Feature = Floor)]
    public Task GivenTheClockAdvancesBy(int hours) => context.AdvanceAsync(TimeSpan.FromHours(hours));

    // ---------------------------------------------------------------- the browser

    [Given(@"^the browser has no WebGL$")]
    public void GivenTheBrowserHasNoWebGl() => dashboard.SceneMount = (false, false);

    [Given(@"^the browser asks for reduced motion$")]
    public void GivenTheBrowserAsksForReducedMotion() => dashboard.SceneMount = (true, true);

    [Given(@"^the overview's scene is hidden, as on a phone$")]
    public void GivenTheScenesHostIsHidden() => dashboard.SceneHidden = true;

    [Given(@"^the scene's module fails to start$")]
    public void GivenTheScenesModuleFails() => dashboard.FailSceneMount();

    [Given(@"^""([^""]+)"" may change jobs$")]
    public void GivenAUserMayChangeJobs(string user)
    {
        context.ConfigureSecurity(s => s.MapRole("ops", CronlynPermissions.All).MapRole("reader", CronlynPermissions.JobsRead));
        _roles[user] = "ops";
    }

    [Given(@"^the user ""([^""]+)"" has ""([^""]+)"" only$")]
    public void GivenTheUserHasOnly(string user, string permission)
    {
        context.ConfigureSecurity(s => s.MapRole("reader", CronlynAuthorization.Parse(permission)!.Value));
        _roles[user] = "reader";
    }

    [Given(@"^a rule hides ""([^""]+)"" from ""([^""]+)""$")]
    public void GivenARuleHides(string name, string user)
    {
        context.ConfigureSecurity(s => s.MapRole("ops", CronlynPermissions.All).Authorize((who, _, job) => job.Name != name || who.Identity?.Name != user));
        _roles[user] = "ops";
    }

    // ---------------------------------------------------------------- opening pages

    [Given(@"^an operator has ""(/cronlyn[^""]*)"" open$")]
    public async Task GivenAnOperatorHasOpen(string path)
    {
        await OpenAsync(path);
        WaitForFrame();
    }

    [When(@"^an operator opens ""(/cronlyn/[^""]+)""$")]
    public Task WhenAnOperatorOpens(string path) => OpenAsync(path);

    [When(@"^they open ""(/cronlyn[^""]*)""$")]
    public async Task WhenTheyOpen(string path)
    {
        await OpenAsync(path);
        await LoadHtmlAsync(path);
    }

    [When(@"^""([^""]+)"" opens ""(/cronlyn[^""]*)""$")]
    public async Task WhenAUserOpens(string user, string path)
    {
        await dashboard.BunitAsync();
        var authorized = dashboard.Authorization!.SetAuthorized(user);
        if (_roles.TryGetValue(user, out var role))
        {
            authorized.SetRoles(role);
        }

        await OpenAsync(path);
    }

    [When(@"^an operator opens ""(/cronlyn/[^""]+)"" and clicks ""([^""]+)"" in the camera toolbar$")]
    public async Task WhenAnOperatorClicksInTheCameraToolbar(string path, string label)
    {
        await OpenAsync(path);
        await ClickAsync($".fctl button[aria-label='{label}']");
    }

    [When(@"^an operator opens ""(/cronlyn/[^""]+)"" and clicks the (belt|machine|pallet) label ""([^""]+)""$")]
    public async Task WhenAnOperatorOpensAndClicksTheLabel(string path, string kind, string name)
    {
        await OpenAsync(path);
        await ClickLabelAsync(kind, name);
    }

    [When(@"^""([^""]+)"" opens ""(/cronlyn/[^""]+)"", clicks the pallet label ""([^""]+)"" and clicks ""([^""]+)""$")]
    public async Task WhenAUserRetriesThePallet(string user, string path, string code, string button)
    {
        await WhenAUserOpens(user, path);
        await ClickLabelAsync("pallet", code);
        await ClickButtonAsync("[data-sheet-pallet] button", button);
    }

    [When(@"^they click the (belt|pallet) label ""([^""]+)""$")]
    public Task WhenTheyClickTheLabel(string kind, string name) => ClickLabelAsync(kind, name);

    [When(@"^they click the tray label$")]
    public Task WhenTheyClickTheTrayLabel() => ClickAsync("[data-scene-label='tray:0'] button.lk");

    [When(@"^they close it and click the tray label$")]
    public async Task WhenTheyCloseItAndClickTheTrayLabel()
    {
        await ClickAsync("dialog[open] .sheet-close");
        await WhenTheyClickTheTrayLabel();
    }

    [When(@"^""([^""]+)"" loses ""jobs:write"" and clicks the Pause button of the belt label ""([^""]+)""$")]
    public async Task WhenAUserLosesWriteAndClicksPause(string user, string queue)
    {
        // The page still shows the button: the next load would hide it, but the click reaches the server first, which refuses it.
        Wait(() => dashboard.Page!.Find($"[data-scene-queue='{queue}'] [data-act='pause']"));
        dashboard.Authorization!.SetAuthorized(user).SetRoles("reader");
        await ClickAsync($"[data-scene-queue='{queue}'] [data-act='pause']");
    }

    [When(@"^(\d+) of the (\d+) executions are retried from code before they click ""([^""]+)""$")]
    public async Task WhenSomeAreRetriedBeforeTheyClick(int retried, int total, string button)
    {
        var ids = await DeadLetteredIdsAsync();
        ids.Count.ShouldBe(total);
        foreach (var id in ids.Take(retried))
        {
            (await context.Scheduler.RetryAsync(id)).ShouldBeTrue();
        }

        await ClickButtonAsync("[data-sheet-pallet] button", button);
    }

    [When(@"^they close it and click the Pause button of the belt label ""([^""]+)""$")]
    public async Task WhenTheyCloseItAndClickPause(string queue)
    {
        await ClickAsync("dialog[open] .sheet-close");
        dashboard.Page!.FindAll("dialog[open]").ShouldBeEmpty();
        _seen = dashboard.SceneFrames.Count;
        await ClickAsync($"[data-scene-queue='{queue}'] [data-act='pause']");
    }

    // ---------------------------------------------------------------- the scene reports

    [When(@"^the scene reports a click on ""([^""]+)""$")]
    public Task WhenTheSceneReportsAClick(string key) => dashboard.Page!.InvokeAsync(() => Scene().OpenAsync(key));

    [When(@"^the scene reports that the browser no longer asks for reduced motion$")]
    public Task WhenTheSceneReportsMotion() => dashboard.Page!.InvokeAsync(() => Scene().MotionChangedAsync(false));

    [When(@"^the scene reports that its 3D renderer could not start$")]
    public Task WhenTheSceneReportsTheRendererFailed() => dashboard.Page!.InvokeAsync(() => Scene().PlanAsync());

    [When(@"^the scene reports that it shows again and the clock advances by 1 second$")]
    public async Task WhenTheSceneReportsItShows()
    {
        Mark();
        await dashboard.Page!.InvokeAsync(() => Scene().HiddenChangedAsync(false));
        await context.AdvanceAsync(TimeSpan.FromSeconds(1));
    }

    // ---------------------------------------------------------------- changes between two polls

    [When(@"^(\d+) executions? of ""([^""]+)"" succeeds? and the clock advances by 1 second$")]
    public async Task WhenExecutionsSucceedAndTheClockAdvances(int count, string queue)
    {
        await WhenExecutionsSucceed(count, queue);
        await context.AdvanceAsync(TimeSpan.FromSeconds(1));
    }

    [When(@"^(\d+) executions? of ""([^""]+)"" succeeds?$")]
    public Task WhenExecutionsSucceed(int count, string queue)
    {
        Mark();
        return FinishAsync(count, JobOf(queue), QueueOf(queue), JobState.Succeeded);
    }

    [When(@"^1 execution of ""([^""]+)"" succeeds and 1 execution of ""([^""]+)"" is dead-lettered with the error code ""([^""]+)""$")]
    public async Task WhenOneSucceedsAndOneIsDeadLettered(string succeeded, string dead, string code)
    {
        Mark();
        await FinishAsync(1, SpecJob, succeeded, JobState.Succeeded);
        await FinishAsync(1, SpecJob, dead, JobState.DeadLettered, code: code);
    }

    [When(@"^(\d+) executions of ""([^""]+)"" and (\d+) of ""([^""]+)"" succeed$")]
    public async Task WhenExecutionsOfTwoQueuesSucceed(int first, string firstQueue, int second, string secondQueue)
    {
        Mark();
        await FinishAsync(first, SpecJob, firstQueue, JobState.Succeeded);
        await FinishAsync(second, SpecJob, secondQueue, JobState.Succeeded);
    }

    [When(@"^(\d+) executions of ""([^""]+)"" succeed and 1 is dead-lettered with the error code ""([^""]+)""$")]
    public async Task WhenExecutionsSucceedAndOneIsDeadLettered(int count, string queue, string code)
    {
        Mark();
        await FinishAsync(count, SpecJob, queue, JobState.Succeeded);
        await FinishAsync(1, SpecJob, queue, JobState.DeadLettered, code: code);
    }

    [When(@"^an execution of ""([^""]+)"" is dead-lettered with the error code ""([^""]+)"" and the clock advances by 1 second$")]
    public async Task WhenAnExecutionIsDeadLetteredWithTheCode(string queue, string code)
    {
        Mark();
        await FinishAsync(1, SpecJob, queue, JobState.DeadLettered, code: code);
        await context.AdvanceAsync(TimeSpan.FromSeconds(1));
    }

    [When(@"^an execution of ""([^""]+)"" is dead-lettered and the clock advances by 1 second$")]
    public async Task WhenAnExecutionOfTheJobIsDeadLettered(string name)
    {
        Mark();
        await FinishAsync(1, name, "default", JobState.DeadLettered, exception: "System.TimeoutException");
        await context.AdvanceAsync(TimeSpan.FromSeconds(1));
    }

    [When(@"^the (\d+) executions are retried from code and the clock advances by 1 second$")]
    public async Task WhenTheExecutionsAreRetriedFromCode(int count)
    {
        Mark();
        (await context.Scheduler.RetryManyAsync(new JobFilter { State = JobState.DeadLettered })).ShouldBe(count);
        await context.AdvanceAsync(TimeSpan.FromSeconds(1));
    }

    [When(@"^1 of the 9 executions is retried from code and an execution of ""([^""]+)"" is dead-lettered with the error code ""([^""]+)""$")]
    public async Task WhenOneIsRetriedAndAnotherIsDeadLettered(string queue, string code)
    {
        Mark();
        (await context.Scheduler.RetryAsync((await DeadLetteredIdsAsync())[0])).ShouldBeTrue();
        await FinishAsync(1, SpecJob, queue, JobState.DeadLettered, code: code);
    }

    [When(@"^the viewer's session asks to retry the pallet ""([^""]+)"" anyway$")]
    public async Task WhenTheViewersSessionAsksToRetry(string code)
    {
        // The button is not rendered, so the retries are sent as a crafted circuit message would: on the server, as that user.
        var actions = (await dashboard.BunitAsync()).Services.GetRequiredService<DashboardActions>();
        foreach (var id in await DeadLetteredIdsAsync())
        {
            await Should.ThrowAsync<UnauthorizedAccessException>(() => actions.RetryAsync(id));
        }

        code.ShouldNotBeEmpty();
    }

    // ---------------------------------------------------------------- the page

    [Then(@"^the page is titled ""([^""]+)"" with the heading ""([^""]+)""$")]
    public async Task ThenThePageIsTitled(string title, string heading)
    {
        await LoadHtmlAsync("/cronlyn/floor");
        var page = new HtmlParser().ParseDocument(dashboard.Html!);
        page.Title.ShouldBe(title);
        (page.QuerySelector("main h1")?.TextContent.Trim()).ShouldBe(heading);
    }

    [Then(@"^the scene's camera toolbar offers (.+)$")]
    public void ThenTheCameraToolbarOffers(string list)
        => Wait(() => dashboard.Page!.FindAll(".scene .fctl button").Select(b => b.GetAttribute("aria-label")).ShouldBe(Quoted(list)));

    [Then(@"^the scene's drawing is hidden from assistive technology$")]
    public void ThenTheDrawingIsHidden() => dashboard.Page!.Find(".scene > .draw").GetAttribute("aria-hidden").ShouldBe("true");

    [Then(@"^the scene imports its module from ""([^""]+)""$")]
    public void ThenTheSceneImportsItsModule(string path)
    {
        path.ShouldBe(DashboardDriver.ScenePath);
        Wait(() => dashboard.SceneModule.ShouldNotBeNull().Invocations.Count(i => i.Identifier == "mount").ShouldBe(1));
    }

    [Then(@"^the scene has no camera toolbar$")]
    public void ThenTheSceneHasNoCameraToolbar()
    {
        WaitForFrame();
        dashboard.Page!.FindAll(".scene").ShouldNotBeEmpty();
        dashboard.Page!.FindAll(".fctl").ShouldBeEmpty();
    }

    [Then(@"^the sidebar lists ""([^""]+)"" linking to ""([^""]+)""$")]
    public async Task ThenTheSidebarLists(string label, string address)
    {
        var layout = await OpenLayoutAsync();
        var link = layout.FindAll("nav#sidenav a").Single(a => a.QuerySelector("span")!.TextContent.Trim() == label);
        Address(link.GetAttribute("href")!).ShouldBe(address);
    }

    [Then(@"^the palette lists the page ""([^""]+)"" linking to ""([^""]+)""$")]
    public async Task ThenThePaletteLists(string label, string address)
    {
        var layout = await OpenLayoutAsync();
        await layout.Find("button[data-command-palette]").ClickAsync(new MouseEventArgs());
        var option = layout.FindAll(".modal-box.palette [role=option]").Single(o => o.QuerySelector("span:not(.k)")!.TextContent.Trim() == label);
        Address(option.GetAttribute("href")!).ShouldBe(address);
    }

    [Then(@"^the Queues panel's ""([^""]+)"" button links to ""([^""]+)""$")]
    public async Task ThenTheQueuesPanelButtonLinks(string label, string address)
    {
        await dashboard.RenderAsync<Home>();
        Address(dashboard.Page!.Find($"[data-panel='queues'] a[aria-label='{label}']").GetAttribute("href")!).ShouldBe(address);
    }

    [Then(@"^the scene is asked to move its camera ""([^""]+)""$")]
    public void ThenTheSceneIsAskedToMove(string move) => dashboard.SceneMoves.ShouldBe([move]);

    [Then(@"^the scene is marked as drawn in 2D$")]
    public void ThenTheSceneIsDrawnIn2D() => Wait(() => dashboard.Page!.Find(".scene").GetAttribute("data-renderer").ShouldBe("svg"));

    // ---------------------------------------------------------------- labels

    [Then(@"^the scene has the belt labels (.+), each name a button$")]
    public void ThenTheSceneHasTheBeltLabelsEachAButton(string list)
    {
        ThenTheSceneHasTheBeltLabels(list);
        ThenEachBeltNameIsAButton();
    }

    [Then(@"^the scene has the belt labels (?!.*, each name a button$)(.+)$")]
    public void ThenTheSceneHasTheBeltLabels(string list)
    {
        var expected = Pairs(list);
        Wait(() => Labels("queue").Select(l => (Name(l), Detail(l))).ShouldBe(expected));
    }

    [Then(@"^each belt label's name is a button$")]
    public void ThenEachBeltNameIsAButton() => Labels("queue").ShouldAllBe(l => l.QuerySelector("button.lk") != null);

    [Then(@"^the ""Paused"" chip of ""([^""]+)"" has the title ""([^""]+)""$")]
    public void ThenThePausedChipHasTheTitle(string queue, string title)
        => dashboard.Page!.Find($"[data-scene-queue='{queue}'] [data-scene-chip]").GetAttribute("title").ShouldBe(title);

    [Then(@"^the scene has (\d+) belt labels and the link ""([^""]+)"" to the Queues page$")]
    public void ThenTheSceneHasBeltLabelsAndTheLink(int count, string text)
    {
        Wait(() => Labels("queue").Count.ShouldBe(count));
        var more = dashboard.Page!.Find("[data-scene-label='more:queues']");
        (more.TextContent.Trim(), more.GetAttribute("href")).ShouldBe((text, "queues"));
    }

    [Then(@"^the scene has (\d+) belt labels and no camera toolbar$")]
    public void ThenTheSceneHasBeltLabelsAndNoToolbar(int count)
    {
        Wait(() => Labels("queue").Count.ShouldBe(count));
        ThenTheSceneHasNoCameraToolbar();
    }

    [Then(@"^the scene has (\d+) belt labels and no ""\+N queues"" link$")]
    public void ThenTheSceneHasBeltLabelsAndNoMoreLink(int count)
    {
        Wait(() => Labels("queue").Count.ShouldBe(count));
        dashboard.Page!.FindAll("[data-scene-label='more:queues']").ShouldBeEmpty();
    }

    [Then(@"^the scene has the label ""([^""]+)"" ""([^""]+)"" in place of a label per machine$")]
    public void ThenTheSceneHasTheWorkersLabel(string name, string detail)
    {
        Wait(() => Text(dashboard.Page!.Find("[data-scene-label='workers:0']").QuerySelector(".lk")!).ShouldBe(name));
        Text(dashboard.Page!.Find("[data-scene-label='workers:0'] > span")).ShouldBe(detail);
        Labels("worker").ShouldBeEmpty();
    }

    [Then(@"^the scene has the machine labels (.+)$")]
    public void ThenTheSceneHasTheMachineLabels(string list)
    {
        var expected = Pairs(list);
        Wait(() => Labels("worker").Select(l => (Name(l), Detail(l))).ShouldBe(expected));
    }

    [Then(@"^the shipping label reads ""([^""]+)"" ""([^""]+)""$")]
    public void ThenTheShippingLabelReads(string name, string detail)
        => Wait(() =>
        {
            var label = dashboard.Page!.Find("[data-scene-label='ship:0']");
            (Text(label.QuerySelector(".lk")!), Text(label.QuerySelector("[data-scene-count]")!)).ShouldBe((name, detail));
        });

    [Then(@"^""([^""]+)"" has the title ""([^""]+)""$")]
    public void ThenHasTheTitle(string text, string title)
        => dashboard.Page!.FindAll(".scene [title]").Where(e => Text(e) == text).ShouldHaveSingleItem().GetAttribute("title").ShouldBe(title);

    [Then(@"^""Shipped"" links to the runs in the state ""([^""]+)""$")]
    public void ThenShippedLinks(string state) => dashboard.Page!.Find("[data-scene-label='ship:0'] a.lk").GetAttribute("href").ShouldBe($"runs?state={state}");

    [Then(@"^the scene has the pallet labels? (.+)$")]
    public void ThenTheSceneHasThePalletLabels(string list)
    {
        var expected = Pairs(list);
        Wait(() => Labels("pallet").Select(l => (Name(l), Detail(l))).ShouldBe(expected));
    }

    [Then(@"^the scene has (\d+) pallet labels, the last one ""([^""]+)"" ""([^""]+)""$")]
    public void ThenTheSceneHasPalletLabels(int count, string name, string detail)
        => Wait(() =>
        {
            var pallets = Labels("pallet");
            pallets.Count.ShouldBe(count);
            (Name(pallets[^1]), Detail(pallets[^1])).ShouldBe((name, detail));
        });

    [Then(@"^the tray label reads ""([^""]+)""$")]
    public void ThenTheTrayLabelReads(string text) => Wait(() => Text(dashboard.Page!.Find("[data-scene-label='tray:0'] button.lk")).ShouldBe(text));

    [Then(@"^the scene has no pallet label and the tray label ""([^""]+)""$")]
    public void ThenTheSceneHasNoPalletLabel(string text)
    {
        ThenTheTrayLabelReads(text);
        Labels("pallet").ShouldBeEmpty();
    }

    [Then(@"^the scene has no pallet label ""([^""]+)"" and the tray label ""([^""]+)""$")]
    public void ThenTheSceneHasNoPalletLabelForAndTheTray(string code, string tray)
    {
        ThenTheTrayLabelReads(tray);
        ThenTheSceneHasNoPalletLabelFor(code);
    }

    [Then(@"^the scene has no pallet label ""([^""]+)""$")]
    public void ThenTheSceneHasNoPalletLabelFor(string code) => Wait(() => Labels("pallet").Select(Name).ShouldNotContain(code));

    [Then(@"^the belt label of ""([^""]+)"" shows ""([^""]+)""$")]
    public void ThenTheBeltLabelShows(string queue, string text) => Wait(() => Detail(dashboard.Page!.Find($"[data-scene-queue='{queue}']")).ShouldBe(text));

    [Then(@"^the belt label of ""([^""]+)"" has no ""Pause"" button$")]
    public void ThenTheBeltLabelHasNoPause(string queue)
    {
        Wait(() => dashboard.Page!.Find($"[data-scene-queue='{queue}']"));
        dashboard.Page!.FindAll($"[data-scene-queue='{queue}'] [data-act]").ShouldBeEmpty();
    }

    [Then(@"^no belt label shows a waiting count, no machine label a running count and the shipping label no succeeded count$")]
    public void ThenNoLabelShowsACount()
    {
        Wait(() => Labels("queue").ShouldNotBeEmpty());
        dashboard.Page!.FindAll(".scene [data-scene-count]").ShouldBeEmpty();
        dashboard.Page!.Find(".scene").TextContent.ShouldNotContain("waiting");
        dashboard.Page!.Find(".scene").TextContent.ShouldNotContain("running");
        dashboard.Page!.Find(".scene").TextContent.ShouldNotContain("succeeded");
    }

    // ---------------------------------------------------------------- sheets

    [Then(@"^the queue sheet of ""([^""]+)"" opens$")]
    public void ThenTheQueueSheetOpens(string queue) => Wait(() => dashboard.Page!.Find($"dialog[open] [data-sheet-queue='{queue}']"));

    [Then(@"^the queue sheet of ""([^""]+)"" opens with the status ""([^""]+)"" and ""Waiting"" ""([^""]+)""$")]
    public void ThenTheQueueSheetOpensWith(string queue, string status, string waiting)
        => Wait(() =>
        {
            var sheet = dashboard.Page!.Find($"dialog[open] [data-sheet-queue='{queue}']");
            Text(sheet.QuerySelector(".chip")!).ShouldBe(status);
            Definition(sheet, "Waiting").ShouldBe(waiting);
        });

    [Then(@"^a sheet opens with the title ""([^""]+)""$")]
    public void ThenASheetOpensWithTheTitle(string title) => ThenASheetOpensWithTheTitleAndStatus(title, "");

    [Then(@"^a sheet opens with the title ""([^""]+)"" and the status ""([^""]+)""$")]
    public void ThenASheetOpensWithTheTitleAndStatus(string title, string status)
        => Wait(() =>
        {
            var page = dashboard.Page!;
            var box = page.Find("dialog[open] .modal-box.sheet");
            Text(page.Find($"[id='{box.GetAttribute("aria-labelledby")}']")).ShouldBe(title);
            if (!string.IsNullOrEmpty(status))
            {
                Text(box.QuerySelector(".sheet-body .chip")!).ShouldBe(status);
            }
        });

    [Then(@"^it shows ""([^""]+)"" ""([^""]+)"" and ""([^""]+)"" ""([^""]+)""$")]
    public void ThenItShowsTwoDefinitions(string term, string value, string otherTerm, string otherValue)
    {
        var sheet = OpenSheet();
        Definition(sheet, term).ShouldBe(value);
        Definition(sheet, otherTerm).ShouldBe(otherValue);
    }

    [Then(@"^it lists the job ""([^""]+)"" with ""([^""]+)"", linking to its job page$")]
    public void ThenItListsTheJob(string job, string count)
    {
        var row = OpenSheet().QuerySelectorAll("li[data-job]").ShouldHaveSingleItem();
        (row.GetAttribute("data-job"), Text(row.QuerySelector(".num")!), row.QuerySelector("a")!.GetAttribute("href")).ShouldBe((job, count, $"jobs/{job}"));
    }

    [Then(@"^the sheet says ""([^""]+)""$")]
    public void ThenTheSheetSays(string text) => Wait(() => Text(OpenSheet().QuerySelector("[data-grouped]")!).ShouldBe(text));

    [Then(@"^the sheet does not say how many dead letters it grouped$")]
    public void ThenTheSheetDoesNotSayGrouped()
    {
        Wait(() => OpenSheet());
        OpenSheet().QuerySelectorAll("[data-grouped]").ShouldBeEmpty();
    }

    [Then(@"^the floor shows the error ""(.+)""$")]
    public void ThenTheFloorShowsTheError(string message) => Wait(() => Text(dashboard.Page!.Find(".alert")).ShouldBe(message));

    [Then(@"^it shows ""Running"" ""([^""]+)"" and lists ""([^""]+)"" and ""([^""]+)"" under ""Running now""$")]
    public void ThenItShowsRunning(string count, string first, string second)
    {
        var sheet = OpenSheet();
        Definition(sheet, "Running").ShouldBe(count);
        Text(sheet.QuerySelector(".running-now h4")!).ShouldBe("Running now");
        sheet.QuerySelectorAll(".running-now li a.strong").Select(Text).ShouldBe([first, second], ignoreOrder: true);
    }

    [Then(@"^it says ""([^""]+)""$")]
    [Scope(Feature = Floor)]
    public void ThenItSays(string text) => Text(OpenSheet().QuerySelector("[data-node-lost]")!).ShouldBe(text);

    [Then(@"^a sheet opens saying ""([^""]+)""$")]
    public void ThenASheetOpensSaying(string text) => Wait(() => Text(OpenSheet().QuerySelector("[data-tray-empty]")!).ShouldBe(text));

    [Then(@"^the sheet of the pallet ""([^""]+)"" has no ""([^""]+)"" button$")]
    public async Task ThenThePalletSheetHasNoButton(string code, string button)
    {
        await ClickLabelAsync("pallet", code);
        Wait(() => dashboard.Page!.Find($"dialog[open] [data-sheet-pallet='{code}']"));
        OpenSheet().QuerySelectorAll("button").Select(Text).ShouldNotContain(button);
    }

    // ---------------------------------------------------------------- actions

    [Then(@"^the (\d+) executions are enqueued again$")]
    public async Task ThenTheExecutionsAreEnqueuedAgain(int count)
        => (await context.JobStorage.CountJobsAsync(new JobQuery { States = [JobState.Enqueued] })).ShouldBe(count);

    [Then(@"^the audit log has (\d+) ""([^""]+)"" entries by ""([^""]+)"" from ""([^""]+)""$")]
    public async Task ThenTheAuditLogHasEntries(int count, string action, string actor, string source)
    {
        var entries = (await context.JobStorage.QueryAuditAsync(new AuditQuery { Action = action, Limit = 500 })).Items;
        entries.Count.ShouldBe(count);
        entries.ShouldAllBe(e => e.Actor == actor && e.Source == source && e.Succeeded);
    }

    [Then(@"^(\d+) executions of ""([^""]+)"" are cancelled and (\d+) are enqueued$")]
    public async Task ThenExecutionsAreCancelledAndEnqueued(int cancelled, string name, int enqueued)
    {
        (await context.JobStorage.CountJobsAsync(new JobQuery { JobName = name, States = [JobState.Cancelled] })).ShouldBe(cancelled);
        (await context.JobStorage.CountJobsAsync(new JobQuery { JobName = name, States = [JobState.Enqueued] })).ShouldBe(enqueued);
    }

    [Then(@"^no execution of ""([^""]+)"" is enqueued again$")]
    public async Task ThenNoExecutionIsEnqueuedAgain(string name)
    {
        (await context.JobStorage.CountJobsAsync(new JobQuery { JobName = name, States = [JobState.Enqueued] })).ShouldBe(0);
        (await context.JobStorage.CountJobsAsync(new JobQuery { JobName = name, States = [JobState.DeadLettered] })).ShouldBe(9);
    }

    [Then(@"^the audit log records the refused ""([^""]+)"" of ""([^""]+)"" by ""([^""]+)""$")]
    public async Task ThenTheAuditLogRecordsTheRefused(string action, string name, string actor)
    {
        var ids = (await DeadLetteredIdsAsync()).Select(i => i.ToString()).ToList();
        var entries = (await context.JobStorage.QueryAuditAsync(new AuditQuery { Action = action, Limit = 500 })).Items;
        entries.Select(e => e.Target).ShouldBe(ids, ignoreOrder: true);
        entries.ShouldAllBe(e => e.Actor == actor && e.Source == DashboardActions.Source && !e.Succeeded);
        name.ShouldNotBeEmpty();
    }

    // ---------------------------------------------------------------- frames

    [Then(@"^the scene receives (?:the belts )?(""queue:.+)$")]
    public void ThenTheSceneReceivesTheBelts(string list)
    {
        var expected = BeltPattern().Matches(list).Select(m => (m.Groups[1].Value, m.Groups[2].Success, m.Groups[3].Success ? long.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture) : (long?)null)).ToList();
        WaitForFrame(frame =>
        {
            var belts = frame.GetProperty("belts").EnumerateArray().ToDictionary(b => b.GetProperty("key").GetString()!);
            foreach (var (key, paused, waiting) in expected)
            {
                belts[key].GetProperty("paused").GetBoolean().ShouldBe(paused);
                if (waiting is not null)
                {
                    belts[key].GetProperty("waiting").GetInt64().ShouldBe(waiting.Value);
                }
            }
        });
    }

    [Then(@"^the scene receives the belt ""([^""]+)"" paused$")]
    public void ThenTheSceneReceivesTheBeltPaused(string key)
        => WaitForFrame(frame => frame.GetProperty("belts").EnumerateArray().Single(b => b.GetProperty("key").GetString() == key).GetProperty("paused").GetBoolean().ShouldBeTrue());

    [Then(@"^the scene receives (\d+) belts and (\d+) machines$")]
    public void ThenTheSceneReceivesBeltsAndMachines(int belts, int machines)
        => WaitForFrame(frame => (frame.GetProperty("belts").GetArrayLength(), frame.GetProperty("machines").GetArrayLength()).ShouldBe((belts, machines)));

    [Then(@"^the scene receives the machines (.+)$")]
    public void ThenTheSceneReceivesTheMachines(string list)
    {
        var expected = MachinePattern().Matches(list).Select(m => (m.Groups[1].Value, m.Groups[2].Success ? long.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) : (long?)null)).ToList();
        WaitForFrame(frame => frame.GetProperty("machines").EnumerateArray()
            .Select(m => (m.GetProperty("key").GetString()!, m.GetProperty("lost").GetBoolean() ? null : (long?)m.GetProperty("running").GetInt64()))
            .ShouldBe(expected));
    }

    [Then(@"^the scene receives the pallet ""([^""]+)"" with (\d+)$")]
    public void ThenTheSceneReceivesThePallet(string key, long count)
        => WaitForFrame(frame => frame.GetProperty("pallets").EnumerateArray().Single(p => p.GetProperty("key").GetString() == key).GetProperty("count").GetInt64().ShouldBe(count));

    [Then(@"^the scene receives no pallet$")]
    public void ThenTheSceneReceivesNoPallet() => WaitForFrame(frame => frame.GetProperty("pallets").GetArrayLength().ShouldBe(0));

    [Then(@"^the scene receives no crate$")]
    public void ThenTheSceneReceivesNoCrate() => Arrivals().ShouldBeEmpty();

    [Then(@"^the scene receives no frame and the shipping label reads ""([^""]+)"" ""([^""]+)""$")]
    public void ThenTheSceneReceivesNoFrame(string name, string detail)
    {
        ThenTheShippingLabelReads(name, detail);
        dashboard.SceneFrames.Count.ShouldBe(_seen);
    }

    [Then(@"^the scene receives a moving frame with no crate$")]
    public void ThenTheSceneReceivesAMovingFrameWithNoCrate()
    {
        var frame = NextFrame();
        frame.GetProperty("still").GetBoolean().ShouldBeFalse();
        Arrivals(frame).ShouldBeEmpty();
    }

    [Then(@"^the scene receives a still frame with no crate$")]
    public void ThenTheSceneReceivesAStillFrame()
    {
        var frame = NextFrame();
        frame.GetProperty("still").GetBoolean().ShouldBeTrue();
        frame.GetProperty("arrivals").GetArrayLength().ShouldBe(0);
    }

    [Then(@"^the scene receives a moving frame with 1 crate from ""([^""]+)"" to the shipping belt$")]
    public void ThenTheSceneReceivesAMovingFrame(string belt)
    {
        var frame = NextFrame();
        frame.GetProperty("still").GetBoolean().ShouldBeFalse();
        Arrivals(frame).ShouldBe([(belt, "ship")]);
    }

    [Then(@"^the scene receives 2 crates: one from ""([^""]+)"" to the shipping belt and one from ""([^""]+)"" to the pallet of ""([^""]+)""$")]
    public void ThenTheSceneReceivesTwoCrates(string shipped, string dead, string code)
        => Arrivals().ShouldBe([(shipped, "ship"), (dead, PalletKey(code))], ignoreOrder: true);

    [Then(@"^the scene receives (\d+) crates, (\d+) from ""([^""]+)"" and (\d+) from ""([^""]+)"", all to the shipping belt$")]
    public void ThenTheSceneReceivesCratesToTheShippingBelt(int total, int first, string firstBelt, int second, string secondBelt)
    {
        var arrivals = Arrivals();
        arrivals.Count.ShouldBe(total);
        arrivals.ShouldAllBe(a => a.To == "ship");
        arrivals.Count(a => a.Belt == firstBelt).ShouldBe(first);
        arrivals.Count(a => a.Belt == secondBelt).ShouldBe(second);
    }

    [Then(@"^the scene receives 2 crates from ""([^""]+)"": one to the pallet of ""([^""]+)"" and one to the shipping belt$")]
    public void ThenTheSceneReceivesDeadLettersFirst(string belt, string code) => Arrivals().ShouldBe([(belt, PalletKey(code)), (belt, "ship")]);

    // ---------------------------------------------------------------- helpers

    private void ConfigureQueues(string[] queues)
    {
        _queues.AddRange(queues);
        context.CronlynConfiguration.Add(c => c.Queues = queues);
    }

    private string QueueOf(string name) => _queues.Contains(name) ? name : "default";

    private string JobOf(string name) => _queues.Contains(name) ? SpecJob : name;

    private async Task WaitAsync(int count, string queue)
    {
        var now = context.Clock.GetUtcNow();
        var jobs = Enumerable.Range(0, count)
            .Select(_ => new NewJob { Id = JobId.New(context.Clock), JobName = "waiting-job", State = JobState.Enqueued, Queue = queue, CreatedAt = now, DueAt = now })
            .ToList();
        await ReplaySteps.StorageOf(context).EnqueueBatchAsync(jobs);
    }

    private Task HeartbeatAsync(string node, DateTimeOffset at)
        => ReplaySteps.StorageOf(context).HeartbeatAsync(new NodeInfo { NodeId = node, StartedAt = at.AddHours(-1) }, at);

    /// <summary>Claims one job per name under <paramref name="node"/>, from a queue no node serves: they run until the scenario ends.</summary>
    private async Task RunAsync(string node, string[] names)
    {
        var storage = ReplaySteps.StorageOf(context);
        var now = context.Clock.GetUtcNow();
        foreach (var name in names)
        {
            await storage.EnqueueAsync(new NewJob { Id = JobId.New(context.Clock), JobName = name, State = JobState.Enqueued, Queue = ReplaySteps.Held, CreatedAt = now, DueAt = now });
            (await storage.TryAcquireAsync(new AcquireRequest { NodeId = node, Queues = [ReplaySteps.Held], JobNames = [name], Now = now })).ShouldNotBeNull();
        }
    }

    /// <summary>Stores <paramref name="count"/> executions of <paramref name="name"/> in <paramref name="queue"/>, each run once to <paramref name="state"/>.</summary>
    private async Task FinishAsync(int count, string name, string queue, JobState state, string? code = null, string? exception = null)
    {
        var storage = ReplaySteps.StorageOf(context);
        var now = context.Clock.GetUtcNow();
        for (var i = 0; i < count; i++)
        {
            var id = JobId.New(context.Clock);
            await storage.EnqueueAsync(new NewJob { Id = id, JobName = name, State = JobState.Enqueued, Queue = queue, CreatedAt = now, DueAt = now });
            var lease = (await storage.TryAcquireAsync(new AcquireRequest { NodeId = "spec-node", Queues = [queue], JobNames = [name], Now = now })).ShouldNotBeNull();
            lease.Job.Id.ShouldBe(id);
            var completion = new AttemptCompletion
            {
                Outcome = state == JobState.Succeeded ? AttemptOutcome.Succeeded : AttemptOutcome.Failed,
                NewState = state,
                FinishedAt = now,
                ErrorCode = code,
                ExceptionType = exception,
            };
            (await storage.CompleteAttemptAsync(lease, completion)).ShouldBeTrue();
        }
    }

    private async Task<IReadOnlyList<JobId>> DeadLetteredIdsAsync()
        => [.. (await context.JobStorage.QueryJobsAsync(new JobQuery { States = [JobState.DeadLettered], Limit = 500 })).Items.Select(j => j.Id)];

    private async Task OpenAsync(string path)
    {
        await dashboard.BunitAsync();
        _seen = dashboard.SceneFrames.Count; // the frames of a page opened before, in the same scenario
        switch (path)
        {
            case "/cronlyn":
                await dashboard.RenderAsync<Home>();
                break;
            case "/cronlyn/queues":
                await dashboard.RenderAsync<QueuesPage>();
                break;
            case "/cronlyn/floor":
                await dashboard.RenderAsync<FloorPage>();
                break;
            default:
                throw new ArgumentException($"No scene on {path}.", nameof(path));
        }

        dashboard.Page!.WaitForAssertion(() => dashboard.Page!.FindAll(".scene").ShouldNotBeEmpty());
    }

    /// <summary>The prerendered page, as a browser receives it: the shell's steps read the sidebar and the title from it.</summary>
    private async Task LoadHtmlAsync(string path)
    {
        var response = await dashboard.GetAsync(path, DashboardDriver.Operator);
        dashboard.Html = await response.Content.ReadAsStringAsync();
    }

    private async Task<IRenderedComponent<ContainerFragment>> OpenLayoutAsync()
    {
        RenderFragment overview = builder =>
        {
            builder.OpenComponent<Home>(0);
            builder.CloseComponent();
        };
        return await dashboard.RenderAsync<DashboardLayout>((nameof(DashboardLayout.ChildContent), overview));
    }

    private QueuesScene Scene() => dashboard.Page!.FindComponent<QueuesScene>().Instance;

    private async Task ClickAsync(string selector)
    {
        Wait(() => dashboard.Page!.Find(selector));
        await dashboard.Page!.Find(selector).ClickAsync(new MouseEventArgs());
    }

    private async Task ClickButtonAsync(string selector, string text)
    {
        Wait(() => dashboard.Page!.FindAll(selector).Where(b => Text(b) == text).ShouldHaveSingleItem());
        await dashboard.Page!.FindAll(selector).Single(b => Text(b) == text).ClickAsync(new MouseEventArgs());
    }

    private Task ClickLabelAsync(string kind, string name) => kind switch
    {
        "belt" => ClickAsync($"[data-scene-queue='{name}'] button.lk"),
        "machine" => ClickAsync($"[data-scene-node='{name}'] button.lk"),
        _ => ClickAsync($"[data-scene-code='{name}'] button.pk"),
    };

    private List<IElement> Labels(string kind) => [.. dashboard.Page!.FindAll($".scene [data-scene-label^='{kind}:']")];

    private static string Name(IElement label) => Text(label.QuerySelector(".lk, .pk")!);

    /// <summary>A label's second part: its count, or its Paused chip.</summary>
    private static string Detail(IElement label) => Text(label.QuerySelector("[data-scene-count]") ?? label.QuerySelector(".chip")!);

    private IElement OpenSheet() => dashboard.Page!.Find("dialog[open] .sheet-body");

    private static string Definition(IElement sheet, string term)
        => Text(sheet.QuerySelectorAll("dt").Single(d => Text(d) == term).NextElementSibling!);

    private string PalletKey(string code) => dashboard.Page!.Find($"[data-scene-code='{code}']").GetAttribute("data-scene-label")!;

    private void Mark() => _seen = dashboard.SceneFrames.Count;

    private void Wait(Action assertion) => dashboard.Page!.WaitForAssertion(assertion, TimeSpan.FromSeconds(5));

    /// <summary>Waits until the last frame passes <paramref name="assertion"/>: frames that only restate the floor.</summary>
    private void WaitForFrame(Action<JsonElement>? assertion = null)
        => Wait(() => (assertion ?? (_ => { }))(dashboard.LastSceneFrame.ShouldNotBeNull()));

    /// <summary>The first frame sent since the last change or check: the one poll the step is about.</summary>
    private JsonElement NextFrame()
    {
        Wait(() => dashboard.SceneFrames.Count.ShouldBeGreaterThan(_seen));
        var frames = dashboard.SceneFrames;
        var frame = frames[_seen];
        _seen = frames.Count;
        return frame;
    }

    private List<(string Belt, string To)> Arrivals() => Arrivals(NextFrame());

    private static List<(string Belt, string To)> Arrivals(JsonElement frame)
        => [.. frame.GetProperty("arrivals").EnumerateArray().Select(a => (a.GetProperty("belt").GetString()!, a.GetProperty("to").GetString()!))];

    private static List<(string, string)> Pairs(string list)
    {
        var quoted = Quoted(list).ToList();
        return [.. Enumerable.Range(0, quoted.Count / 2).Select(i => (quoted[2 * i], quoted[(2 * i) + 1]))];
    }

    /// <summary>A link of the dashboard (relative to its root, <c>/cronlyn/</c>) as an address.</summary>
    private static string Address(string href) => href == "./" ? "/cronlyn" : "/cronlyn/" + href;

    private static IEnumerable<string> Quoted(string list) => list.Split('"').Where((_, i) => i % 2 == 1);

    private static string Text(IElement element) => string.Join(' ', element.TextContent.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    [GeneratedRegex(@"""(queue:\d+)"" (paused )?(?:with (\d+) waiting)?")]
    private static partial Regex BeltPattern();

    [GeneratedRegex(@"""(worker:\d+)"" (?:running (\d+)|lost)")]
    private static partial Regex MachinePattern();
}
