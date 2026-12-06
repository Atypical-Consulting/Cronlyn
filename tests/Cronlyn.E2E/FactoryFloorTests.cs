using System.Text.RegularExpressions;
using Microsoft.Playwright;
using static Cronlyn.E2E.TestHelpers;
using static Microsoft.Playwright.Assertions;

namespace Cronlyn.E2E;

/// <summary>
/// Two installed Google Chromes for the factory floor: one that may draw WebGL (software rendering allowed, for machines without a GPU),
/// one launched with WebGL and the 3D APIs off, as a browser without WebGL.
/// </summary>
public sealed class FloorChromes : IAsyncLifetime
{
    private IPlaywright? _playwright;

    public IBrowser? Gl { get; private set; }

    public IBrowser? NoGl { get; private set; }

    /// <summary>Why a browser could not start, when one could not.</summary>
    public string? Unavailable { get; private set; }

    public async ValueTask InitializeAsync()
    {
        try
        {
            _playwright = await Playwright.CreateAsync();
            Gl = await _playwright.Chromium.LaunchAsync(new() { Channel = "chrome", Headless = true, Args = ["--enable-unsafe-swiftshader"] });
            NoGl = await _playwright.Chromium.LaunchAsync(new() { Channel = "chrome", Headless = true, Args = ["--disable-webgl", "--disable-3d-apis"] });
        }
        catch (PlaywrightException e)
        {
            Unavailable = e.Message;
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var browser in new[] { Gl, NoGl })
        {
            if (browser is not null)
            {
                await browser.DisposeAsync();
            }
        }

        _playwright?.Dispose();
    }
}

/// <summary>
/// The factory floor (/cronlyn/floor) of the generated app in a real Chrome: what bUnit cannot see (DashboardFactoryFloor.feature's header
/// lists it). The 3D scene and its labels, the 2D plan without WebGL, the still frame under reduced motion, a drag that opens no sheet, and a
/// crate shipped for a real job; no console error or warning and no request outside the app's origin on any of these pages.
/// </summary>
[Collection(WorkerAppCollection.Name)]
[Trait("Category", "slow")]
public sealed partial class FactoryFloorTests(WorkerApp app, FloorChromes chromes) : IClassFixture<FloorChromes>, IAsyncLifetime
{
    private readonly List<IBrowserContext> _contexts = [];
    private readonly List<string> _problems = [];

    public ValueTask InitializeAsync()
    {
        if (chromes.Gl is null || chromes.NoGl is null)
        {
            throw SkipException.ForSkip($"Google Chrome could not be started: {chromes.Unavailable}");
        }

        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var context in _contexts)
        {
            await context.DisposeAsync();
        }
    }

    [Fact]
    public async Task The_floor_draws_in_3D_with_every_label_inside_the_scene_at_1440_px()
    {
        var page = await FloorAsync(chromes.Gl!);

        await Expect(page.Locator(".scene[data-renderer='webgl'] .draw[aria-hidden='true'] > canvas")).ToHaveCountAsync(1);
        await Expect(page.Locator(".scene .fctl button")).ToHaveCountAsync(5);
        await Expect(page.Locator(".scene-panel .hint")).ToBeVisibleAsync();
        await EventuallyAsync(LabelsInsideAsync(page), "every placed label shown inside the scene");
        AssertNoProblems();
    }

    [Fact]
    public async Task Without_WebGL_the_floor_draws_its_2D_plan_with_the_same_labels_and_no_camera_controls()
    {
        var gl = await FloorAsync(chromes.Gl!);
        var plan = await FloorAsync(chromes.NoGl!);

        await Expect(plan.Locator(".scene[data-renderer='svg'] .draw > svg.plan")).ToHaveCountAsync(1);
        await Expect(plan.Locator(".scene canvas")).ToHaveCountAsync(0);
        await Expect(plan.Locator(".scene .fctl")).ToHaveCountAsync(0);
        await Expect(plan.Locator(".scene-panel .hint")).ToBeHiddenAsync();
        (await LabelKeysAsync(plan)).ShouldBe(await LabelKeysAsync(gl));
        await EventuallyAsync(LabelsInsideAsync(plan), "every placed label shown inside the plan");
        AssertNoProblems();
    }

    [Fact]
    public async Task Under_reduced_motion_the_floor_draws_a_still_frame()
    {
        var page = await FloorAsync(chromes.Gl!, reducedMotion: true);
        await Expect(page.Locator(".scene[data-renderer='webgl'] canvas")).ToHaveCountAsync(1);
        await Task.Delay(1000, Cancellation); // the first frame and the font refit settle

        // A moving floor asks for a frame about 60 times a second; a still one only when the server sends a frame (once a second).
        var before = await page.EvaluateAsync<int>("window.__frames");
        await Task.Delay(500, Cancellation);
        var after = await page.EvaluateAsync<int>("window.__frames");
        (after - before).ShouldBeLessThan(5, "The floor keeps an animation loop under reduced motion.");
        AssertNoProblems();
    }

    [Fact]
    public async Task A_drag_on_a_belt_opens_no_sheet_while_a_click_on_it_does()
    {
        var page = await FloorAsync(chromes.Gl!);
        await Expect(page.Locator(".scene[data-renderer='webgl'] canvas")).ToHaveCountAsync(1);
        var label = page.Locator("[data-scene-label='queue:0']");
        await Expect(label).ToBeVisibleAsync();
        var queue = await label.GetAttributeAsync("data-scene-queue");
        var (x, y) = await BeltPointAsync(page, label);

        await page.Mouse.ClickAsync(x, y);
        var sheet = page.Locator($"dialog[open] [data-sheet-queue='{queue}']");
        await Expect(sheet).ToBeVisibleAsync();
        await Expect(page.Locator("dialog[open] .modal-box.sheet")).ToBeFocusedAsync(); // the sheet takes the focus, then Escape closes it
        await page.Keyboard.PressAsync("Escape");
        await Expect(page.Locator("dialog[open]")).ToHaveCountAsync(0);

        await page.Mouse.MoveAsync(x, y);
        await page.Mouse.DownAsync();
        await page.Mouse.MoveAsync(x + 40, y, new() { Steps = 8 });
        await page.Mouse.UpAsync();
        await Task.Delay(1500, Cancellation);
        await Expect(page.Locator("dialog[open]")).ToHaveCountAsync(0);
        AssertNoProblems();
    }

    [Fact]
    public async Task A_job_that_succeeds_raises_the_shipping_count()
    {
        var page = await FloorAsync(chromes.Gl!);
        var shipped = page.Locator("[data-scene-label='ship:0'] [data-scene-count] > span");
        await Expect(shipped.First).ToBeVisibleAsync();
        var before = Count(await shipped.First.InnerTextAsync());

        var id = await app.EnqueueAsync("heartbeat");
        await EventuallyAsync(async () => await app.JobStateAsync(id) == "Succeeded", $"job {id} to succeed");

        await EventuallyAsync(async () => Count(await shipped.First.InnerTextAsync()) > before, "the shipping count to rise");
        AssertNoProblems();
    }

    /// <summary>Opens the floor at 1440 px for <c>ada</c> in <paramref name="browser"/> and waits for the scene to mount (its renderer is set).</summary>
    private async Task<IPage> FloorAsync(IBrowser browser, bool reducedMotion = false)
    {
        var context = await browser.NewContextAsync(new()
        {
            BaseURL = app.Url,
            ViewportSize = new() { Width = 1440, Height = 900 },
            ReducedMotion = reducedMotion ? ReducedMotion.Reduce : ReducedMotion.NoPreference,
            ExtraHTTPHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + await app.TokenAsync("ada") },
        });
        _contexts.Add(context);

        // Counts the animation frames the page asks for (the reduced motion test).
        await context.AddInitScriptAsync("""
            window.__frames = 0;
            const raf = window.requestAnimationFrame.bind(window);
            window.requestAnimationFrame = cb => { window.__frames++; return raf(cb); };
            """);
        var page = await context.NewPageAsync();
        Watch(page);
        (await page.GotoAsync("/cronlyn/floor"))!.Status.ShouldBe(200);
        await Expect(page.Locator(".scene[data-renderer]")).ToHaveCountAsync(1, new() { Timeout = 30_000 });
        await Expect(page.Locator("[data-scene-label][data-w]").First).ToBeAttachedAsync(new() { Timeout = 30_000 });
        return page;
    }

    /// <summary>Records console errors and warnings, uncaught errors, failed responses and every request that leaves the app's origin.</summary>
    private void Watch(IPage page)
    {
        var origin = new Uri(app.Url);
        void Add(string problem)
        {
            lock (_problems)
            {
                _problems.Add($"{page.Url}: {problem}");
            }
        }

        page.Console += (_, message) =>
        {
            if (message.Type is "error" or "warning")
            {
                Add($"console {message.Type}: {message.Text}");
            }
        };
        page.PageError += (_, error) => Add(error);
        page.Response += (_, response) =>
        {
            if (response.Status >= 400)
            {
                Add($"HTTP {response.Status} for {response.Url}");
            }
        };
        page.Request += (_, request) =>
        {
            if (Uri.TryCreate(request.Url, UriKind.Absolute, out var url) && url.Scheme is "http" or "https" or "ws" or "wss"
                && (url.Host != origin.Host || url.Port != origin.Port))
            {
                Add($"request outside the app's origin: {request.Url}");
            }
        };
    }

    private void AssertNoProblems()
    {
        lock (_problems)
        {
            // ponytail: the SDK's Hot Reload browser tools (Debug builds under `dotnet run`) fetch a URL only `dotnet watch` serves; its 404 and
            // the console line that reports it are not the dashboard's (as in DashboardTests).
            var hotReload = _problems.Any(p => p.Contains("/_framework/dotnet-browser-tools/", StringComparison.Ordinal));
            var problems = _problems
                .Where(p => !p.Contains("/_framework/dotnet-browser-tools/", StringComparison.Ordinal))
                .Where(p => !(hotReload && p.EndsWith("Failed to load resource: the server responded with a status of 404 (Not Found)", StringComparison.Ordinal)))
                // On a runner without a GPU, Chrome relays the software GL driver's performance notes ("GPU stall due to ReadPixels") as console
                // warnings: they come from the driver, not the page, which reads no pixels.
                .Where(p => !p.Contains("GL Driver Message (OpenGL, Performance,", StringComparison.Ordinal))
                .ToList();
            problems.ShouldBeEmpty("Problems on the floor pages:\n" + string.Join("\n", problems));
        }
    }

    /// <summary>The keys of the labels the scene shows (placed, not hidden).</summary>
    private static async Task<string[]> LabelKeysAsync(IPage page)
        => [.. (await page.EvaluateAsync<string[]>("[...document.querySelectorAll('.scene [data-scene-label][data-w]')].filter(e => !e.hidden).map(e => e.dataset.sceneLabel)")).Order(StringComparer.Ordinal)];

    /// <summary>
    /// Whether every label the scene places is shown and lies inside the scene's box: at the reset view (wider than 520 px) no label waits
    /// hidden, so a floor with no pallet yet still shows its tray and shipping labels.
    /// </summary>
    private static Func<Task<bool>> LabelsInsideAsync(IPage page) => () => page.EvaluateAsync<bool>("""
        (() => {
          const scene = document.querySelector('.scene').getBoundingClientRect();
          const placed = [...document.querySelectorAll('.scene [data-scene-label][data-w]')].filter(e => !e.hidden);
          return placed.length > 0 && placed.every(e => {
            if (e.style.display === 'none') return false;
            const r = e.getBoundingClientRect();
            return r.left >= scene.left && r.right <= scene.right && r.top >= scene.top && r.bottom <= scene.bottom;
          });
        })()
        """);

    /// <summary>
    /// A point of the canvas on the belt of <paramref name="label"/>: the belt starts where its label ends (the label sits left of its anchor),
    /// so the first point right of the label where the canvas, not a label, is under the pointer and the hover shows a pointer cursor.
    /// </summary>
    private static async Task<(float X, float Y)> BeltPointAsync(IPage page, ILocator label)
    {
        var box = (await label.BoundingBoxAsync()).ShouldNotBeNull();
        // Doubles, not the box's floats: a float argument reached the page as a non-finite value for elementFromPoint.
        var y = (double)box.Y + (box.Height / 2);
        for (var x = (double)box.X + box.Width + 4; x < box.X + box.Width + 300; x += 6)
        {
            await page.Mouse.MoveAsync((float)x, (float)y);
            var onBelt = await page.EvaluateAsync<bool>(
                "([x, y]) => { const e = document.elementFromPoint(x, y); return e instanceof HTMLCanvasElement && e.style.cursor === 'pointer'; }",
                new[] { x, y });
            if (onBelt)
            {
                return ((float)x, (float)y);
            }
        }

        throw new ShouldAssertException("No pickable belt right of the label 'queue:0'.");
    }

    /// <summary>A count as the label writes it ("12", "1.2k"), as a number.</summary>
    private static double Count(string text)
    {
        var match = MetricCount().Match(text);
        match.Success.ShouldBeTrue($"No count in '{text}'.");
        var value = double.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        return match.Groups[2].Value switch { "k" => value * 1_000, "M" => value * 1_000_000, _ => value };
    }

    [GeneratedRegex(@"(\d+(?:\.\d+)?)([kM]?)")]
    private static partial Regex MetricCount();
}
