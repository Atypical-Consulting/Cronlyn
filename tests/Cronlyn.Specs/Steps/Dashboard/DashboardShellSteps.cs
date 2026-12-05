using System.Globalization;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Bunit;
using Cronlyn.Dashboard.Internal;
using Cronlyn.Dashboard.Internal.Pages;
using Cronlyn.Storage;
using DaisyBlazor;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Specs.Steps.Dashboard;

/// <summary>DashboardShell.feature: the sidebar, the top bar, the phone tab bar, the command palette, the side sheet and the toasts.</summary>
[Binding]
public sealed class DashboardShellSteps(CronlynTestContext context, DashboardDriver dashboard)
{
    private CultureInfo? _culture;

    // ---------------------------------------------------------------- opening pages

    [When(@"^an operator opens a dashboard page$")]
    [Given(@"^an operator has a dashboard page open$")]
    public async Task WhenAnOperatorOpensADashboardPage()
    {
        // When a step configured the security (the alert channels map a role per permission), the operator holds those roles.
        await dashboard.BunitAsync();
        dashboard.Authorization!.SetRoles(CronlynAuthorization.Name(CronlynPermissions.JobsRead), CronlynAuthorization.Name(CronlynPermissions.JobsWrite));
        await OpenLayoutAsync();
    }

    [When(@"^a user in the role ""([^""]+)"" opens a dashboard page$")]
    public async Task WhenAUserInTheRoleOpensADashboardPage(string role)
    {
        await dashboard.BunitAsync();
        dashboard.Authorization!.SetRoles(role);
        await OpenLayoutAsync();
    }

    [When(@"^an operator opens the Dead letters page$")]
    public Task WhenAnOperatorOpensTheDeadLettersPage() => dashboard.RenderAsync<RunsPage>((nameof(RunsPage.DeadLetters), true));

    [Then(@"^only the dead-lettered execution of ""([^""]+)"" is listed$")]
    public void ThenOnlyTheDeadLetteredExecutionIsListed(string name)
    {
        var page = dashboard.Page!;
        page.WaitForAssertion(() => page.FindAll("tr[data-job-id]").ShouldHaveSingleItem().QuerySelector("td a")!.TextContent.Trim().ShouldBe(name));
        page.Find("tr[data-job-id]").TextContent.ShouldContain("Dead-lettered");
    }

    [When(@"^an operator opens the Queues page$")]
    public Task WhenAnOperatorOpensTheQueuesPage() => dashboard.RenderAsync<QueuesPage>();

    /// <summary>Any page inside the layout (the Overview): what the sidebar, the top bar and the tab bar show does not depend on it.</summary>
    private async Task OpenLayoutAsync()
    {
        if (_culture is not null)
        {
            // Set in this async flow, so the render below runs under it and the culture goes back when the step ends.
            CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = _culture;
        }

        RenderFragment overview = builder =>
        {
            builder.OpenComponent<Home>(0);
            builder.CloseComponent();
        };
        await dashboard.RenderAsync<DashboardLayout>((nameof(DashboardLayout.ChildContent), overview));
    }

    [Then(@"^the page's heading is ""([^""]+)"" and the browser tab reads ""([^""]+)""$")]
    public void ThenThePagesHeadingIs(string heading, string title)
    {
        var page = Document();
        (page.QuerySelector("main h1")?.TextContent.Trim()).ShouldBe(heading, dashboard.Html);
        page.Title.ShouldBe(title);
    }

    [Then(@"^the sidebar marks ""([^""]+)"" as the current page$")]
    public void ThenTheSidebarMarksAsTheCurrentPage(string label)
        => Document().QuerySelectorAll("#sidenav a[aria-current='page']").Select(Label).ShouldBe([label]);

    [When(@"^the browser requests ""([^""]+)""$")]
    public async Task WhenTheBrowserRequests(string path) => dashboard.Response = await dashboard.GetAsync(path, user: null);

    [Then(@"^the dashboard answers (\d+) with the location ""([^""]+)""$")]
    public void ThenTheDashboardAnswersWithTheLocation(int status, string location)
    {
        var response = dashboard.Response!;
        ((int)response.StatusCode).ShouldBe(status);
        var target = response.Headers.Location.ShouldNotBeNull();
        Uri.UnescapeDataString(target.IsAbsoluteUri ? target.PathAndQuery : target.OriginalString).ShouldBe(location);
    }

    // ---------------------------------------------------------------- the sidebar

    [Then(@"^the sidebar lists at least these links, in this relative order:$")]
    public void ThenTheSidebarListsAtLeastTheseLinks(DataTable table)
    {
        var links = new List<(string Group, string Link, string Address)>();
        var group = "";
        foreach (var child in dashboard.Page!.Find("nav#sidenav").Children)
        {
            if (child.ClassList.Contains("menu-title"))
            {
                group = child.TextContent.Trim();
            }
            else if (child.LocalName == "a")
            {
                links.Add((group, Label(child), child.GetAttribute("href")!));
            }
        }

        var expected = table.Rows.Select(r => (r["group"], r["link"], r["address"])).ToList();
        links.Where(expected.Contains).ShouldBe(expected);
    }

    [Given(@"^the storage holds (\d+) succeeded executions of ""([^""]+)"" and (\d+) dead-lettered executions of ""([^""]+)""$")]
    public async Task GivenTheStorageHolds(int succeeded, string succeeding, int deadLettered, string failing)
    {
        await WriteAsync(succeeding, JobState.Succeeded, succeeded);
        await WriteAsync(failing, JobState.DeadLettered, deadLettered);
    }

    [When(@"^(\d+) more execution of ""([^""]+)"" is dead-lettered$")]
    public Task WhenMoreExecutionsAreDeadLettered(int count, string name) => WriteAsync(name, JobState.DeadLettered, count);

    /// <summary>Written through the storage SPI, as <c>these executions:</c> writes them: no node registers these names.</summary>
    private async Task WriteAsync(string name, JobState state, int count)
    {
        var storage = context.IsStarted ? context.JobStorage : context.SharedInMemoryStorage;
        for (var i = 0; i < count; i++)
        {
            var now = context.Clock.GetUtcNow();
            await storage.EnqueueAsync(new NewJob { Id = JobId.New(context.Clock), JobName = name, State = state, Queue = "default", CreatedAt = now, DueAt = now.AddYears(1) });
        }
    }

    [Given(@"^the server's culture is ""([^""]+)""$")]
    public void GivenTheServersCultureIs(string culture) => _culture = CultureInfo.GetCultureInfo(culture);

    [Then(@"^((?:within the next refresh )?)the sidebar's ""([^""]+)"" count reads ""([^""]+)""((?: with the tooltip ""[^""]+""| without a tooltip)?)((?:,? in the (?:Dead-lettered|ordinary) colour)?)$")]
    public void ThenTheSidebarsCountReads(string refresh, string link, string text, string tooltip, string colour)
    {
        void Assert()
        {
            var count = dashboard.Page!.Find($"#sidenav a[data-nav='{link}'] .ct");
            count.TextContent.Trim().ShouldBe(text);
            if (tooltip.Length > 0)
            {
                count.GetAttribute("title").ShouldBe(tooltip.Contains('"', StringComparison.Ordinal) ? tooltip.Split('"')[1] : null);
            }

            if (colour.Length > 0)
            {
                count.ClassList.Contains("bad").ShouldBe(colour.Contains("Dead-lettered", StringComparison.Ordinal));
            }
        }

        if (refresh.Length > 0)
        {
            dashboard.RefreshUntil(Assert);
        }
        else
        {
            dashboard.Page!.WaitForAssertion(Assert);
        }
    }

    [Then(@"^the sidebar's ""([^""]+)"" badge reads ""([^""]+)"" with the label ""([^""]+)""$")]
    public void ThenTheSidebarsBadgeReads(string link, string text, string label)
    {
        var page = dashboard.Page!;
        page.WaitForAssertion(() =>
        {
            var badge = page.Find($"#sidenav a[data-nav='{link}'] .badge");
            string.Concat(badge.ChildNodes.Where(n => n.NodeType == NodeType.Text).Select(n => n.TextContent)).Trim().ShouldBe(text);
            Normalized(badge.TextContent).ShouldBe(label);
        });
    }

    [Then(@"^the sidebar shows no count next to ""([^""]+)"" and ""([^""]+)""$")]
    public void ThenTheSidebarShowsNoCountNextTo(string first, string second)
    {
        var page = dashboard.Page!;
        page.Find($"#sidenav a[data-nav='{first}']"); // the links are there...
        page.FindAll($"#sidenav a[data-nav='{first}'] .ct, #sidenav a[data-nav='{second}'] .ct").ShouldBeEmpty(); // ...without a count
    }

    [Then(@"^the sidebar's footer says ""([^""]+)""$")]
    public void ThenTheSidebarsFooterSays(string text)
        => dashboard.Page!.FindAll(".side .foot .ro").Select(e => e.TextContent.Trim()).ShouldBe([text]);

    // ---------------------------------------------------------------- the top bar

    [Then(@"^the top bar holds the button ""([^""]+)"" with the keyboard shortcuts ""([^""]+)""$")]
    public void ThenTheTopBarHoldsTheButton(string label, string shortcuts)
    {
        var button = dashboard.Page!.Find("header.bar button[data-command-palette]");
        button.QuerySelector("span")!.TextContent.Trim().ShouldBe(label);
        button.GetAttribute("aria-keyshortcuts").ShouldBe(shortcuts);
    }

    [Then(@"^the top bar's connection indicator reads ""([^""]+)""$")]
    public void ThenTheTopBarsConnectionIndicatorReads(string text)
        => dashboard.Page!.Find("header.bar [data-connection-indicator] .live-on").TextContent.Trim().ShouldBe(text);

    [Then(@"^the top bar holds the theme toggle$")]
    public void ThenTheTopBarHoldsTheThemeToggle() => dashboard.Page!.FindAll("header.bar button[data-theme-toggle]").Count.ShouldBe(1);

    // ---------------------------------------------------------------- the phone tab bar

    [Then(@"^the tab bar links (.+)$")]
    public void ThenTheTabBarLinks(string text)
    {
        var quoted = text.Split('"').Where((_, i) => i % 2 == 1).ToList();
        var expected = quoted.Chunk(2).Select(p => (p[0], p[1])).ToList();
        dashboard.Page!.FindAll("nav.tabbar a").Select(a => (Label(a), a.GetAttribute("href")!)).ShouldBe(expected);
    }

    [Then(@"^the ""([^""]+)"" tab shows (no dot|the dot ""[^""]+"")$")]
    public void ThenTheTabShows(string tab, string shown)
    {
        var dot = shown.Contains('"', StringComparison.Ordinal) ? shown.Split('"')[1] : "";
        var page = dashboard.Page!;
        page.WaitForAssertion(() => page.FindAll($"nav.tabbar a[data-tab='{tab}'] .dot").Select(d => d.TextContent.Trim())
            .ShouldBe(dot.Length > 0 ? [dot] : []));
    }

    [Then(@"^the tab bar ends with the button ""([^""]+)"", which controls the sidebar's menu$")]
    public void ThenTheTabBarEndsWithTheButton(string label)
    {
        var children = dashboard.Page!.Find("nav.tabbar").Children;
        var last = children[children.Length - 1];
        last.LocalName.ShouldBe("button");
        last.TextContent.Trim().ShouldBe(label);
        last.GetAttribute("aria-controls").ShouldBe("sidenav");
        dashboard.Page!.FindAll(".side #sidenav").Count.ShouldBe(1);
    }

    [When(@"^an operator opens a dashboard page and clicks ""More""$")]
    public async Task WhenAnOperatorOpensADashboardPageAndClicksMore()
    {
        await OpenLayoutAsync();
        await ClickMoreAsync();
    }

    [When(@"^they click ""More"" again$")]
    public Task WhenTheyClickMoreAgain() => ClickMoreAsync();

    private Task ClickMoreAsync() => dashboard.Page!.Find("nav.tabbar button").ClickAsync(new MouseEventArgs());

    [Then(@"^""More"" is (expanded|collapsed) and the sidebar's menu is (open|closed)$")]
    public void ThenMoreIs(string expanded, string open)
    {
        var page = dashboard.Page!;
        page.Find("nav.tabbar button").GetAttribute("aria-expanded").ShouldBe(expanded == "expanded" ? "true" : "false");
        page.Find("aside.side").ClassList.Contains("open").ShouldBe(open == "open");
    }

    // ---------------------------------------------------------------- the command palette

    [When(@"^an operator opens the command palette$")]
    public Task WhenAnOperatorOpensTheCommandPalette() => OpenPaletteAsync(null);

    [When(@"^an operator opens the command palette and types ""([^""]*)""$")]
    public Task WhenAnOperatorOpensTheCommandPaletteAndTypes(string typed) => OpenPaletteAsync(typed);

    [When(@"^a user in the role ""([^""]+)"" opens the command palette and types ""([^""]*)""$")]
    public async Task WhenAUserInTheRoleOpensTheCommandPalette(string role, string typed)
    {
        await dashboard.BunitAsync();
        dashboard.Authorization!.SetRoles(role);
        await OpenPaletteAsync(typed);
    }

    private async Task OpenPaletteAsync(string? typed)
    {
        await OpenLayoutAsync();
        await dashboard.Page!.Find("button[data-command-palette]").ClickAsync(new MouseEventArgs());
        if (!string.IsNullOrEmpty(typed))
        {
            await Palette().QuerySelector("input[name=q]")!.InputAsync(new ChangeEventArgs { Value = typed });
        }
    }

    [Then(@"^it lists at most (\d+) results, all marked ""([^""]+)""$")]
    public void ThenItListsAtMostResults(int max, string kind)
    {
        var options = Options();
        options.Count.ShouldBeInRange(1, max);
        options.Select(o => o.Kind).ShouldAllBe(k => k == kind);
    }

    [Then(@"^they include ""([^""]+)"", ""([^""]+)"" and ""([^""]+)"", in that relative order, with ""([^""]+)"" first$")]
    public void ThenTheyInclude(string first, string second, string third, string head)
    {
        var labels = Options().Select(o => o.Label).ToList();
        labels.Where(l => l == first || l == second || l == third).ShouldBe([first, second, third]);
        labels[0].ShouldBe(head);
    }

    [Then(@"^""([^""]+)"" is selected$")]
    public void ThenIsSelected(string label) => ThenIsSelectedLinkingTo(label, null);

    [Then(@"^""([^""]+)"" is selected, linking to ""([^""]+)""$")]
    public void ThenIsSelectedLinkingTo(string label, string? href)
    {
        var selected = Options().Where(o => o.Selected).ShouldHaveSingleItem();
        selected.Label.ShouldBe(label);
        if (!string.IsNullOrEmpty(href))
        {
            selected.Href.ShouldBe(href);
        }
    }

    [Then(@"^it lists the page ""([^""]+)"", marked ""([^""]+)"", linking to ""([^""]+)""$")]
    public void ThenItListsThePage(string label, string kind, string href)
        => Options().Select(o => (o.Label, o.Kind, o.Href)).ShouldContain((label, kind, href));

    [Then(@"^it lists only the (?:job|page) ""([^""]+)"", marked ""([^""]+)"", linking to ""([^""]+)""$")]
    public void ThenItListsOnly(string label, string kind, string href)
        => Options().Select(o => (o.Label, o.Kind, o.Href)).ShouldBe([(label, kind, href)]);

    [When(@"^they press the down arrow twice$")]
    public async Task WhenTheyPressTheDownArrowTwice()
    {
        await Palette().QuerySelector("input[name=q]")!.KeyDownAsync(new KeyboardEventArgs { Key = "ArrowDown" });
        await Palette().QuerySelector("input[name=q]")!.KeyDownAsync(new KeyboardEventArgs { Key = "ArrowDown" });
    }

    [When(@"^they press Enter$")]
    public Task WhenTheyPressEnter() => Palette().QuerySelector("input[name=q]")!.KeyDownAsync(new KeyboardEventArgs { Key = "Enter" });

    [Then(@"^the dashboard goes to ""([^""]+)"" and the command palette is closed$")]
    public async Task ThenTheDashboardGoesTo(string href)
    {
        var navigation = (await dashboard.BunitAsync()).Services.GetRequiredService<NavigationManager>();
        navigation.ToBaseRelativePath(navigation.Uri).ShouldBe(href);
        dashboard.Page!.FindAll(".palette").ShouldBeEmpty();
    }

    [Then(@"^it says ""([^""]+)""$")]
    public void ThenItSays(string text)
    {
        // The command palette when it is open, else the LLM usage page's empty state (DashboardLlmUsage.feature).
        var page = dashboard.Page!;
        if (page.FindAll(".modal-box.palette").Count == 0)
        {
            page.Find("[data-llm-empty]").TextContent.Trim().ShouldBe(text);
            return;
        }

        Options().ShouldBeEmpty();
        Palette().QuerySelector(".none")!.TextContent.Trim().ShouldBe(text);
    }

    private IElement Palette() => dashboard.Page!.Find(".modal-box.palette");

    private List<(string Label, string Kind, string Href, bool Selected)> Options()
        => [.. Palette().QuerySelectorAll("[role=option]").Select(o => (
            o.QuerySelector("span:not(.k)")!.TextContent.Trim(),
            o.QuerySelector(".k")!.TextContent.Trim(),
            o.GetAttribute("href")!,
            o.GetAttribute("aria-selected") == "true"))];

    // ---------------------------------------------------------------- the side sheet

    [Then(@"^the queue ""([^""]+)"" is a button that opens the side sheet titled ""([^""]+)""$")]
    public async Task ThenTheQueueIsAButtonThatOpensTheSideSheet(string queue, string title)
    {
        await ClickQueueAsync(queue);
        SheetTitle().ShouldBe(title);
    }

    [Then(@"^that sheet shows ""([^""]+)"", the priority ""([^""]+)"" and ""([^""]+)""$")]
    public void ThenThatSheetShows(string status, string priority, string pause)
    {
        var sheet = Sheet();
        sheet.QuerySelector(".chip")!.TextContent.Trim().ShouldBe(status);
        sheet.QuerySelector("[data-queue-priority]")!.TextContent.Trim().ShouldBe(priority);
        Normalized(sheet.QuerySelector("[data-queue-pause]")!.TextContent).ShouldBe(pause);
    }

    [Then(@"^that sheet offers ""([^""]+)"" and links ""([^""]+)"" to ""([^""]+)""$")]
    public void ThenThatSheetOffers(string button, string link, string href)
    {
        var sheet = Sheet();
        sheet.QuerySelectorAll("button").Select(b => b.TextContent.Trim()).ShouldContain(button);
        sheet.QuerySelectorAll("a").Select(a => (a.TextContent.Trim(), a.GetAttribute("href"))).ShouldContain((link, href));
    }

    [When(@"^an operator opens the Queues page and clicks the queue ""([^""]+)""$")]
    public async Task WhenAnOperatorOpensTheQueuesPageAndClicksTheQueue(string queue)
    {
        await dashboard.RenderAsync<QueuesPage>();
        await ClickQueueAsync(queue);
    }

    [Then(@"^a modal dialog titled ""([^""]+)"" is open, with a ""([^""]+)"" button$")]
    public void ThenAModalDialogIsOpen(string title, string close)
    {
        var dialog = dashboard.Page!.FindAll("dialog[open]").ShouldHaveSingleItem();
        var box = dialog.QuerySelector("[role=dialog]")!;
        (box.GetAttribute("aria-labelledby") is { } id ? dialog.QuerySelector($"[id='{id}']")?.TextContent.Trim() : null).ShouldBe(title);
        box.QuerySelectorAll("button").Count(b => b.GetAttribute("aria-label") == close).ShouldBe(1);
    }

    [When(@"^they click ""([^""]+)"" in that dialog$")]
    public Task WhenTheyClickInThatDialog(string label)
        => dashboard.Page!.Find("dialog[open] [role=dialog]").QuerySelectorAll("button").Single(b => b.GetAttribute("aria-label") == label)
            .ClickAsync(new MouseEventArgs());

    [Then(@"^no dialog is open$")]
    public void ThenNoDialogIsOpen() => dashboard.Page!.FindAll("dialog[open]").ShouldBeEmpty();

    private async Task ClickQueueAsync(string queue)
    {
        var page = dashboard.Page!;
        page.WaitForAssertion(() => page.Find($"tr[data-queue='{queue}'] button.rb"));
        var button = page.Find($"tr[data-queue='{queue}'] button.rb");
        button.TextContent.Trim().ShouldBe(queue);
        await button.ClickAsync(new MouseEventArgs());
    }

    private IElement Sheet() => dashboard.Page!.Find("dialog[open] .sheet [data-sheet-queue]");

    private string SheetTitle()
    {
        var box = dashboard.Page!.Find("dialog[open] .modal-box.sheet");
        return dashboard.Page!.Find($"[id='{box.GetAttribute("aria-labelledby")}']").TextContent.Trim();
    }

    // ---------------------------------------------------------------- toasts

    [When(@"^an operator (pauses|resumes) the queue ""([^""]+)"" from the Queues page$")]
    public async Task WhenAnOperatorPausesTheQueue(string action, string queue)
    {
        var page = await dashboard.RenderAsync<QueuesPage>();
        var act = action == "pauses" ? "pause" : "resume";
        page.WaitForAssertion(() => page.Find($"tr[data-queue='{queue}'] [data-act='{act}']"));
        await page.Find($"tr[data-queue='{queue}'] [data-act='{act}']").ClickAsync(new MouseEventArgs());
        if (act == "pause")
        {
            await page.Find($"[data-queue-form='{queue}'] form").SubmitAsync(); // the row's reason form, left empty
        }

        page.FindAll(".alert").ShouldBeEmpty();
    }

    [Then(@"^a toast says ""([^""]+)"" and offers (nothing|""[^""]+"")$")]
    public async Task ThenAToastSays(string message, string offered)
    {
        var action = offered.Contains('"', StringComparison.Ordinal) ? offered.Split('"')[1] : "";
        var toast = await ToastAsync(message);
        toast.Options.Action.ShouldBe(action.Length > 0 ? action : null);
        if (action.Length == 0)
        {
            toast.Options.OnAction.ShouldBeNull();
        }
    }

    [Then(@"^no button on the page reads ""([^""]+)""$")]
    public void ThenNoButtonOnThePageReads(string label)
        => dashboard.Page!.FindAll("button").Select(b => b.TextContent.Trim()).ShouldNotContain(label);

    [When(@"^they click ""([^""]+)"" in the toast$")]
    public async Task WhenTheyClickInTheToast(string action)
    {
        var snackbar = await SnackbarAsync();
        var toast = snackbar.Shown.Last(m => m.Options.Action == action);
        await dashboard.Page!.InvokeAsync(() => toast.Options.OnAction!());
    }

    [Then(@"^the queue ""([^""]+)"" is no longer paused$")]
    public async Task ThenTheQueueIsNoLongerPaused(string queue)
        => (await context.Scheduler.GetQueuesAsync()).Single(q => q.Name == queue).IsPaused.ShouldBeFalse();

    [Then(@"^the toast ""([^""]+)"" is given (\d+) seconds on screen$")]
    public async Task ThenTheToastIsGivenSecondsOnScreen(string message, int seconds)
        => (await ToastAsync(message)).Options.VisibleStateDuration.ShouldBe(seconds * 1000);

    private async Task<SnackbarMessage> ToastAsync(string message)
    {
        var snackbar = await SnackbarAsync();
        return snackbar.Shown.Where(m => m.Message == message).ShouldHaveSingleItem($"Toasts shown: {string.Join(" | ", snackbar.Shown.Select(m => m.Message))}");
    }

    private async Task<ISnackbar> SnackbarAsync() => (await dashboard.BunitAsync()).Services.GetRequiredService<ISnackbar>();

    // ---------------------------------------------------------------- helpers

    private IDocument Document() => new HtmlParser().ParseDocument(dashboard.Html!);

    /// <summary>A link's own label: the text of its first span (its count, badge or dot comes after it).</summary>
    private static string Label(IElement link) => link.QuerySelector("span")!.TextContent.Trim();

    private static string Normalized(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
