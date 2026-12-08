using System.Text.Json;
using Cronlyn.Specs.Steps.Docs;
using Microsoft.Playwright;
using static Cronlyn.E2E.TestHelpers;
using static Microsoft.Playwright.Assertions;

namespace Cronlyn.E2E;

/// <summary>
/// Regenerates the dashboard screenshots of <c>docs/images</c> from the running demo, in the installed Google Chrome. Each page's state is
/// asserted before it is captured, so a screenshot of an empty or broken page fails the run instead of being published. Opt-in:
/// <c>CRONLYN_SCREENSHOTS=1</c>, so an ordinary E2E run never dirties the tree.
/// </summary>
[Trait("Category", "slow")]
public sealed class ScreenshotTests(DemoApp demo, Chrome chrome) : IClassFixture<DemoApp>, IClassFixture<Chrome>
{
    private const int Width = 1600;
    private const int Height = 900;

    private readonly List<string> _consoleErrors = [];

    [Fact]
    public async Task Docs_screenshots_show_the_states_the_pages_describe()
    {
        if (Environment.GetEnvironmentVariable("CRONLYN_SCREENSHOTS") != "1")
        {
            throw SkipException.ForSkip("Set CRONLYN_SCREENSHOTS=1 to regenerate the screenshots in docs/images.");
        }

        if (chrome.Browser is null)
        {
            throw SkipException.ForSkip($"Google Chrome could not be started: {chrome.Unavailable}");
        }

        // The startup round (see DemoTests): wait for the states the captures show.
        await EventuallyAsync(async () =>
        {
            var status = await demo.Http.GetFromJsonAsync<JsonElement>("/demo/status", Cancellation);
            return Has(status, "charge-legacy-gateway", "DeadLettered")
                && Has(status, "summarize-ticket", "Succeeded")
                && status.GetProperty("pendingApprovals").EnumerateArray().Any(a => a.GetProperty("source").GetString() == "workflow");
        }, "the startup round of the demo", TimeSpan.FromSeconds(90));

        var output = Path.Combine(Dotnet.RepositoryRoot, "docs", "images");
        await using var context = await chrome.Browser.NewContextAsync(new()
        {
            BaseURL = demo.Url,
            ViewportSize = new() { Width = Width, Height = Height },
            DeviceScaleFactor = 1,
            ColorScheme = ColorScheme.Dark,
        });
        var page = await context.NewPageAsync();
        Watch(page);
        var cdp = await context.NewCDPSessionAsync(page);

        // Overview
        await GotoAsync(page, "/cronlyn");
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Overview", Level = 1, Exact = true })).ToBeVisibleAsync();
        await HideVersionFooterAsync(page);
        await CaptureAsync(cdp, Path.Combine(output, "dashboard-overview.webp"), scale: 1);
        await CaptureAsync(cdp, Path.Combine(output, "dashboard-overview-800.webp"), scale: 0.5);

        // Schedules
        await GotoAsync(page, "/cronlyn/schedules");
        await Expect(page.GetByRole(AriaRole.Table, new() { Name = "Recurring jobs", Exact = true })).ToBeVisibleAsync();
        await HideVersionFooterAsync(page);
        await CaptureAsync(cdp, Path.Combine(output, "dashboard-schedules.webp"), scale: 1);

        // Dead letters
        await GotoAsync(page, "/cronlyn/dead-letters");
        var gateway = page.GetByRole(AriaRole.Link, new() { Name = "charge-legacy-gateway" }).First;
        await Expect(gateway).ToBeVisibleAsync();
        await HideVersionFooterAsync(page);
        await CaptureAsync(cdp, Path.Combine(output, "dashboard-dead-letters.webp"), scale: 1);

        // The execution sheet, after Explain
        var status = await demo.Http.GetFromJsonAsync<JsonElement>("/demo/status", Cancellation);
        var executionLink = page.Locator("tr", new() { Has = gateway }).Locator("a[href*='dead-letters?run=']").First;
        await Expect(executionLink).ToBeVisibleAsync();
        await GotoAsync(page, await executionLink.GetAttributeAsync("href") ?? throw new InvalidOperationException("No execution link."));
        var sheet = page.Locator("[data-execution-sheet]");
        await Expect(sheet.Locator("[data-state]").First).ToHaveAttributeAsync("data-state", "DeadLettered");
        await ClickUntilAsync(page, sheet, "Explain", async () => await sheet.Locator("[data-explanation]").CountAsync() > 0);
        await Expect(sheet.Locator("[data-explanation-summary]")).Not.ToBeEmptyAsync();
        await HideVersionFooterAsync(page);
        await CaptureAsync(cdp, Path.Combine(output, "dashboard-explain.webp"), scale: 1);

        // LLM usage
        await GotoAsync(page, "/cronlyn/llm");
        await Expect(page.GetByRole(AriaRole.Table, new() { Name = "By job today" }).GetByText("summarize-ticket").First).ToBeVisibleAsync();
        await HideVersionFooterAsync(page);
        await CaptureAsync(cdp, Path.Combine(output, "dashboard-llm-usage.webp"), scale: 1);

        // The workflow's approval request, as the demo approver
        var link = status.GetProperty("pendingApprovals").EnumerateArray()
            .First(a => a.GetProperty("source").GetString() == "workflow").GetProperty("link").GetString()!;
        await using var signIn = await context.APIRequest.PostAsync("/demo/sign-in", new() { Form = context.APIRequest.CreateFormData().Set("returnUrl", link) });
        signIn.Ok.ShouldBeTrue("Signing in as the demo approver failed.");
        await GotoAsync(page, link);
        await Expect(page.GetByRole(AriaRole.Button, new() { Name = "Approve", Exact = true })).ToBeVisibleAsync();
        await HideVersionFooterAsync(page);
        await CaptureAsync(cdp, Path.Combine(output, "dashboard-approval.webp"), scale: 1);

        AssertNoConsoleErrors();
    }

    private static bool Has(JsonElement status, string job, string state)
        => status.GetProperty("demos").EnumerateArray()
            .SelectMany(d => d.GetProperty("jobs").EnumerateArray())
            .Where(j => j.GetProperty("name").GetString() == job)
            .SelectMany(j => j.GetProperty("latest").EnumerateArray())
            .Any(e => e.GetProperty("state").GetString() == state);

    /// <summary>Chrome's own WebP encoder, through the DevTools protocol: no package, no conversion step.</summary>
    private static async Task CaptureAsync(ICDPSession cdp, string path, double scale)
    {
        // Let the live regions settle (counters, relative times) before the picture is taken.
        await Task.Delay(500, Cancellation);
        var parameters = new Dictionary<string, object>
        {
            ["format"] = "webp",
            ["quality"] = 80,
            ["clip"] = new Dictionary<string, object> { ["x"] = 0, ["y"] = 0, ["width"] = Width, ["height"] = Height, ["scale"] = scale },
        };
        var result = await cdp.SendAsync("Page.captureScreenshot", parameters);
        await File.WriteAllBytesAsync(path, Convert.FromBase64String(result!.Value.GetProperty("data").GetString()!), Cancellation);
    }

    /// <summary>The sidebar's version footer reads as a development version on a source build.</summary>
    private static async Task HideVersionFooterAsync(IPage page)
        => await page.AddStyleTagAsync(new() { Content = "aside .foot > span:last-child { display: none !important; }" });

    private void Watch(IPage page)
    {
        page.Console += (_, message) =>
        {
            if (message.Type == "error")
            {
                lock (_consoleErrors)
                {
                    _consoleErrors.Add($"{page.Url}: {message.Text}");
                }
            }
        };
        page.Response += (_, response) =>
        {
            if (response.Status >= 400)
            {
                lock (_consoleErrors)
                {
                    _consoleErrors.Add($"{page.Url}: HTTP {response.Status} for {response.Url}");
                }
            }
        };
        page.PageError += (_, error) =>
        {
            lock (_consoleErrors)
            {
                _consoleErrors.Add($"{page.Url}: {error}");
            }
        };
    }

    /// <summary>Opens <paramref name="path"/> and waits until the Blazor circuit has rendered (its WebSocket carries a frame).</summary>
    private static async Task GotoAsync(IPage page, string path)
    {
        var rendered = new TaskCompletionSource();
        void OnSocket(object? sender, IWebSocket socket)
            => socket.FrameReceived += (_, frame) =>
            {
                if (socket.Url.Contains("/_blazor", StringComparison.Ordinal) && frame.Binary is { Length: > 0 })
                {
                    rendered.TrySetResult();
                }
            };

        page.WebSocket += OnSocket;
        try
        {
            (await page.GotoAsync(path))!.Status.ShouldBe(200);
            await rendered.Task.WaitAsync(TimeSpan.FromSeconds(30), Cancellation);
        }
        finally
        {
            page.WebSocket -= OnSocket;
        }
    }

    /// <summary>A click that lands between the prerender and the circuit's start is lost: repeat it every 2 seconds until it has an effect.</summary>
    private static async Task ClickUntilAsync(IPage page, ILocator within, string button, Func<Task<bool>> done)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            await within.GetByRole(AriaRole.Button, new() { Name = button, Exact = true }).First.ClickAsync();
            var wait = DateTime.UtcNow.AddSeconds(2);
            while (DateTime.UtcNow < wait)
            {
                if (await done())
                {
                    return;
                }

                await Task.Delay(100, Cancellation);
            }

            DateTime.UtcNow.ShouldBeLessThan(deadline, $"Clicking '{button}' on {page.Url} had no effect.");
        }
    }

    private void AssertNoConsoleErrors()
    {
        lock (_consoleErrors)
        {
            // ponytail: the SDK's Hot Reload browser tools (Debug builds only) fetch a root URL that only `dotnet watch` serves; see DashboardTests.
            var errors = _consoleErrors.Where(e => !e.Contains("/_framework/dotnet-browser-tools/", StringComparison.Ordinal)).ToList();
            var hotReload = _consoleErrors.Count != errors.Count;
            errors = [.. errors.Where(e => !(hotReload && e.EndsWith("Failed to load resource: the server responded with a status of 404 (Not Found)", StringComparison.Ordinal)))];
            errors.ShouldBeEmpty("Browser console errors:\n" + string.Join("\n", errors));
        }
    }
}
