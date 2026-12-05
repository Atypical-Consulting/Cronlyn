using System.Text.RegularExpressions;
using AngleSharp.Dom;
using Bunit;
using Cronlyn.Dashboard.Internal.Pages;

namespace Cronlyn.Specs.Steps.Dashboard;

/// <summary>DashboardLlmUsage.feature: the LLM usage page, rendered with bUnit after LLM jobs ran on the nodes with the scripted chat client.</summary>
[Binding]
public sealed partial class DashboardLlmUsageSteps(CronlynTestContext context, DashboardDriver dashboard)
{
    private static readonly Dictionary<string, string> Tiles = new(StringComparer.Ordinal)
    {
        ["Spend today"] = "[data-llm-spend-today]",
        ["Calls today"] = "[data-llm-calls] .v",
        ["Tokens today"] = "[data-llm-tokens-today] .v",
        ["Over budget"] = "[data-llm-over-budget] .v",
    };

    [Given(@"^the LLM job ""([^""]+)"" uses the model alias ""([^""]+)""$")]
    public void GivenTheLlmJobUsesTheModelAlias(string name, string alias)
    {
        name.ShouldBe(CronlynTestContext.ClassifyFeedbackJobName);
        context.RegisterClassifyFeedback(alias);
    }

    [When(@"^an operator opens the LLM usage page$")]
    public Task WhenAnOperatorOpensTheLlmUsagePage() => dashboard.RenderAsync<LlmUsagePage>();

    [When(@"^a user in the role ""([^""]+)"" opens the LLM usage page$")]
    public async Task WhenAUserInTheRoleOpensTheLlmUsagePage(string role)
    {
        await dashboard.BunitAsync();
        dashboard.Authorization!.SetRoles(role);
        await dashboard.RenderAsync<LlmUsagePage>();
    }

    [Then(@"^the page head says ""(.+)""$")]
    public void ThenThePageHeadSays(string text) => Text(Page.Find("[data-llm-head]")).ShouldBe(text);

    /// <summary>A tile's value, and optionally the value's title, the tile's caption and where the tile links.</summary>
    [Then(@"^""(Spend today|Calls today|Tokens today|Over budget)"" shows ""([^""]+)""((?: with the title ""[^""]+"")?)((?: and ""[^""]+"")?)((?:, and links to ""[^""]+"")?)$")]
    public void ThenTheTileShows(string tile, string value, string withTitle, string andCaption, string andLink)
    {
        var (title, caption, link) = (Quoted(withTitle), Quoted(andCaption), Quoted(andLink));
        var shown = Page.Find(Tiles[tile]);
        Text(shown).ShouldBe(value);
        if (!string.IsNullOrEmpty(title))
        {
            shown.GetAttribute("title").ShouldBe(title);
        }

        var kpi = shown.Closest(".kpi")!;
        if (!string.IsNullOrEmpty(caption))
        {
            Text(kpi.QuerySelector(".c")!).ShouldBe(caption);
        }

        if (!string.IsNullOrEmpty(link))
        {
            Link(kpi).ShouldBe(link);
        }
    }

    [Then(@"^""By model today"" lists (.+?)(?:, in that order| only)$")]
    public void ThenByModelTodayLists(string expected)
        => Page.FindAll("[data-llm-model]").Select(m => (m.GetAttribute("data-llm-model"), Text(m.QuerySelector(".num")!)))
            .ShouldBe(Pairs().Matches(expected).Select(m => ((string?)m.Groups[1].Value, m.Groups[2].Value)));

    [Then(@"^""By job today"" lists, in that order:$")]
    public void ThenByJobTodayLists(DataTable table)
    {
        var headers = Page.FindAll("table.llm-jobs thead th").Select(Text).ToList();
        var rows = Page.FindAll("tr[data-llm-job]").Select(r => r.QuerySelectorAll("td").Select(Text).ToList()).ToList();
        var columns = table.Header.ToList();
        rows.Select(r => columns.Select(c => r[headers.IndexOf(c)]).ToList())
            .ShouldBe(table.Rows.Select(r => columns.Select(c => r[c]).ToList()));
    }

    [Then(@"^""By job today"" lists ""([^""]+)"" only$")]
    public void ThenByJobTodayListsOnly(string job)
        => Page.FindAll("tr[data-llm-job]").Select(r => r.GetAttribute("data-llm-job")).ShouldBe([job]);

    [Then(@"^""([^""]+)"" links to ""([^""]+)"" and ""([^""]+)"" to ""([^""]+)""$")]
    public void ThenTheJobsLinkTo(string first, string firstLink, string second, string secondLink)
    {
        Link(Page.Find($"tr[data-llm-job='{first}']")).ShouldBe(firstLink);
        Link(Page.Find($"tr[data-llm-job='{second}']")).ShouldBe(secondLink);
    }

    [Then(@"^the spend per UTC day reads:$")]
    public void ThenTheSpendPerUtcDayReads(DataTable table)
        => Page.FindAll("[data-llm-days] tr[data-llm-day]").Select(r => (Text(r.QuerySelector("th")!), Text(r.QuerySelector("td")!)))
            .ShouldBe(table.Rows.Select(r => (r["Day"], r["Spend"])));

    [Then(@"^it shows no spend, calls, tokens or job table$")]
    public void ThenItShowsNoFigures()
    {
        foreach (var selector in (string[])["[data-llm-spend-today]", "[data-llm-calls]", "[data-llm-tokens-today]", "[data-llm-over-budget]", "table.llm-jobs", "[data-llm-days]"])
        {
            Page.FindAll(selector).ShouldBeEmpty(selector);
        }
    }

    [Then(@"^the sidebar lists ""([^""]+)"" under ""([^""]+)"", right after ""([^""]+)"", linking to ""([^""]+)""$")]
    public void ThenTheSidebarListsRightAfter(string label, string group, string previous, string href)
    {
        var links = new List<(string Group, string Label, string Href)>();
        var current = "";
        foreach (var child in Page.Find("nav#sidenav").Children)
        {
            if (child.ClassList.Contains("menu-title"))
            {
                current = Text(child);
            }
            else if (child.LocalName == "a")
            {
                links.Add((current, Text(child.QuerySelector("span")!), child.GetAttribute("href")!));
            }
        }

        var index = links.FindIndex(l => l.Label == label);
        index.ShouldBeGreaterThan(0);
        links[index].ShouldBe((group, label, href));
        links[index - 1].Label.ShouldBe(previous);
    }

    private IRenderedComponent<Bunit.Rendering.ContainerFragment> Page => dashboard.Page ?? throw new InvalidOperationException("No page is open.");

    /// <summary>A link of the page as the browser resolves it under the dashboard's path (<c>/cronlyn</c>).</summary>
    private static string Link(IElement element)
    {
        var href = (element.LocalName == "a" ? element : element.QuerySelector("a")!).GetAttribute("href")!;
        return "/cronlyn/" + href;
    }

    /// <summary>The quoted value of an optional part of a step (<c>with the title "3 900"</c> gives <c>3 900</c>), or null when the part is absent.</summary>
    private static string? Quoted(string part) => part.Length == 0 ? null : part[(part.IndexOf('"', StringComparison.Ordinal) + 1)..^1];

    private static string Text(IElement element) => string.Join(' ', element.TextContent.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    [GeneratedRegex(@"""([^""]+)"" at ""([^""]+)""")]
    private static partial Regex Pairs();
}
