using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Cronlyn.Dashboard;

namespace Cronlyn.Specs.Steps.Dashboard;

/// <summary>DashboardHostTheme.feature: the page the options render, and the theme cronlyn.js applies from it, run by Node.js.</summary>
[Binding]
public sealed partial class DashboardHostThemeSteps(DashboardDriver dashboard)
{
    private readonly Dictionary<string, string> _storage = [];
    private readonly List<object> _then = [];
    private bool _systemIsDark;
    private string _daisyTheme = "";
    private string _hostile = "";

    [Given(@"^the dashboard is mapped with the stylesheets ""([^""]+)"" and ""([^""]+)""$")]
    public void GivenTheStylesheets(string first, string second)
        => dashboard.Configure = o =>
        {
            o.Stylesheets.Add(first);
            o.Stylesheets.Add(second);
        };

    [Given(@"^the dashboard is mapped with the path ""([^""]+)""$")]
    public void GivenThePath(string path) => dashboard.Configure = o => o.Path = path;

    [Given(@"^the dashboard is mapped at ""([^""]+)"", without options$")]
    public void GivenThePathAlone(string path) => dashboard.PathAlone = path;

    [Given(@"^the dashboard follows the host theme stored under ""([^""]*)""$")]
    public void GivenTheHostThemeKey(string key) => dashboard.Configure = o => o.ThemeStorageKey = key;

    [Given(@"^the dashboard follows the host theme stored under ""([^""]+)"", where ""([^""]+)"" is light and ""([^""]+)"" is dark$")]
    public void GivenTheHostTheme(string key, string light, string dark)
        => dashboard.Configure = o =>
        {
            o.ThemeStorageKey = key;
            o.ThemeMap[light] = CronlynDashboardTheme.Light;
            o.ThemeMap[dark] = CronlynDashboardTheme.Dark;
        };

    [Given(@"^the dashboard is mapped with a stylesheet, a theme key and a theme name that each hold ""(.*)""$")]
    public void GivenHostileValues(string value)
    {
        _hostile = value;
        dashboard.Configure = o =>
        {
            o.Stylesheets.Add(value);
            o.ThemeStorageKey = value;
            o.ThemeMap[value] = CronlynDashboardTheme.Dark;
        };
    }

    [Given(@"^the browser stores ""([^""]+)"" under ""([^""]+)"" and its system setting is (light|dark)$")]
    public void GivenTheBrowser(string stored, string key, string system)
    {
        _systemIsDark = system == "dark";
        if (stored != "none")
        {
            GivenTheBrowserStores(stored, key);
        }
    }

    [Given(@"^the browser stores ""([^""]+)"" under ""([^""]+)""$")]
    public void GivenTheBrowserStores(string stored, string key) => _storage[key] = stored;

    [When(@"^another tab stores ""([^""]+)"" under ""([^""]+)""$")]
    public void WhenAnotherTabStores(string value, string key) => _then.Add(new { store = new Dictionary<string, string> { [key] = value } });

    [When(@"^the system setting changes to (light|dark)$")]
    public void WhenTheSystemSettingChanges(string system) => _then.Add(new { dark = system == "dark" });

    [When(@"^the daisyUI theme of the dashboard is read$")]
    public void WhenTheDaisyUiThemeIsRead() => _daisyTheme = File.ReadAllText(Asset("daisyui-theme.css"));

    [Then(@"^each of its colours is a ""([^""]+)"" token, in light and in dark$")]
    public void ThenEachColourIsAToken(string prefix)
    {
        var rule = Rule().Matches(_daisyTheme).ShouldHaveSingleItem();
        rule.Groups["selector"].Value.Trim().ShouldBe(""":root, [data-theme="light"], [data-theme="dark"]""");
        var colours = Colour().Matches(rule.Groups["body"].Value).Select(m => m.Groups[1].Value).ToList();
        colours.Count.ShouldBe(14);
        colours.ShouldAllBe(c => c.StartsWith($"var({prefix}", StringComparison.Ordinal));
    }

    [Then(@"^the page links exactly these stylesheets, in this order:$")]
    public void ThenThePageLinks(DataTable table) => Stylesheets().ShouldBe(table.Rows.Select(r => r["href"]));

    [Then(@"^the theme script carries no host theme$")]
    public void ThenTheThemeScriptCarriesNoHostTheme() => ThemeScript().Attributes.Select(a => a.Name).ShouldBe(["src"]);

    [Then(@"^the page holds (the|no) theme toggle$")]
    public void ThenThePageHoldsTheToggle(string which) => Page().QuerySelectorAll("[data-theme-toggle]").Length.ShouldBe(which == "the" ? 1 : 0);

    [Then(@"^the page's base address is ""([^""]+)""$")]
    public void ThenTheBaseAddressIs(string href) => Page().QuerySelector("base")!.GetAttribute("href").ShouldBe(href);

    [Then(@"^the theme script runs in the head, before the body, and is neither deferred nor asynchronous$")]
    public void ThenTheThemeScriptRunsFirst()
    {
        var script = ThemeScript();
        script.ParentElement!.LocalName.ShouldBe("head");
        script.HasAttribute("defer").ShouldBeFalse();
        script.HasAttribute("async").ShouldBeFalse();
        script.HasAttribute("type").ShouldBeFalse(); // a module would be deferred
    }

    [Then(@"^the dashboard's theme is ""([^""]+)""$")]
    public async Task ThenTheThemeIs(string theme)
    {
        var script = ThemeScript();
        var start = new ProcessStartInfo("node") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Fixtures", "node", "host-theme.mjs"));
        start.ArgumentList.Add(JsonSerializer.Serialize(new
        {
            script = Asset("cronlyn.js"),
            attributes = new { hostThemeKey = script.GetAttribute("data-host-theme-key"), hostThemes = script.GetAttribute("data-host-themes") },
            storage = _storage,
            dark = _systemIsDark,
            then = _then,
        }));
        using var node = Process.Start(start)!;
        var error = node.StandardError.ReadToEndAsync();
        var applied = await node.StandardOutput.ReadToEndAsync();
        await node.WaitForExitAsync();
        node.ExitCode.ShouldBe(0, await error);
        applied.ShouldBe(theme);
    }

    [Then(@"^the page holds the same script elements as without options$")]
    public void ThenThePageHoldsTheSameScripts()
        => Page().QuerySelectorAll("script").Select(s => s.GetAttribute("src")).ShouldBe(
            ["_content/Cronlyn.Dashboard/cronlyn.js", "_content/Cronlyn.Dashboard/Components/App.razor.js", "_framework/blazor.web.js"]);

    [Then(@"^the stylesheet, the theme key and the theme name read back exactly as they were set$")]
    public void ThenTheValuesReadBack()
    {
        _hostile.ShouldContain("</script><script>");
        Stylesheets()[^1].ShouldBe(_hostile);
        var script = ThemeScript();
        script.GetAttribute("data-host-theme-key").ShouldBe(_hostile);
        JsonSerializer.Deserialize<Dictionary<string, string>>(script.GetAttribute("data-host-themes")!).ShouldNotBeNull()
            .ShouldBe(new Dictionary<string, string> { ["light"] = "light", ["dark"] = "dark", [_hostile] = "dark" }, ignoreOrder: true);
    }

    private IDocument Page() => new HtmlParser().ParseDocument(dashboard.Html!);

    private List<string?> Stylesheets() => [.. Page().QuerySelectorAll("link[rel='stylesheet']").Select(l => l.GetAttribute("href"))];

    private IElement ThemeScript() => Page().QuerySelectorAll("script[src='_content/Cronlyn.Dashboard/cronlyn.js']").ShouldHaveSingleItem();

    /// <summary>A file of the dashboard's wwwroot, as the package ships it.</summary>
    private static string Asset(string name, [CallerFilePath] string here = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "..", "..", "src", "Cronlyn.Dashboard", "wwwroot", name));

    [GeneratedRegex(@"(?<selector>[^{}/]+)\{(?<body>[^}]*)\}")]
    private static partial Regex Rule();

    [GeneratedRegex(@"--color-[\w-]+:\s*([^;]+);")]
    private static partial Regex Colour();
}
