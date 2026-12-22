using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Microsoft.Playwright;
using static Cronlyn.E2E.TestHelpers;
using static Microsoft.Playwright.Assertions;

namespace Cronlyn.E2E;

/// <summary>The dashboard of the generated app, in the installed Google Chrome.</summary>
[Collection(WorkerAppCollection.Name)]
[Trait("Category", "slow")]
public sealed class DashboardTests(WorkerApp app, Chrome chrome) : IClassFixture<Chrome>, IAsyncLifetime
{
    private readonly List<IBrowserContext> _contexts = [];
    private readonly List<string> _consoleErrors = [];

    public ValueTask InitializeAsync()
    {
        if (chrome.Browser is null)
        {
            throw SkipException.ForSkip($"Google Chrome could not be started: {chrome.Unavailable}");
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
    public async Task The_dashboard_loads_with_its_stylesheet_and_a_Blazor_circuit()
    {
        var page = await PageAsync("ada");
        var stylesheet = page.WaitForResponseAsync(r => r.Url.EndsWith("/cronlyn.css", StringComparison.Ordinal));
        var daisy = page.WaitForResponseAsync(r => r.Url.EndsWith("/css/daisy.css", StringComparison.Ordinal));

        await GotoAsync(page, "/cronlyn/schedules");

        var css = await stylesheet;
        css.Status.ShouldBe(200);
        css.Headers["content-type"].ShouldContain("text/css");
        (await css.BodyAsync()).Length.ShouldBeGreaterThan(10_000, "cronlyn.css is (nearly) empty");
        (await daisy).Status.ShouldBe(200, "The daisyUI stylesheet compiled into the package is not served.");

        // daisyUI's light theme gives the body a background colour: the stylesheet is applied, not only downloaded.
        (await page.EvaluateAsync<string>("getComputedStyle(document.body).backgroundColor")).ShouldNotBe("rgba(0, 0, 0, 0)");
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Schedules", Level = 1, Exact = true })).ToBeVisibleAsync();
        await Expect(page.GetByRole(AriaRole.Table, new() { Name = "Recurring jobs", Exact = true })).ToBeVisibleAsync();
        foreach (var job in new[] { "heartbeat", "slow-progress", "always-fails" })
        {
            await Expect(page.GetByRole(AriaRole.Link, new() { Name = job, Exact = true }).First).ToBeVisibleAsync();
        }

        AssertNoConsoleErrors();
    }

    [Fact]
    public async Task The_command_palette_opens_a_job_with_the_keyboard_only()
    {
        var page = await PageAsync("ada");
        await GotoAsync(page, "/cronlyn");

        // A key pressed between the prerender and the circuit's start is lost, like a click (ClickUntilAsync): press until it opens.
        var input = page.Locator(".palette input[name=q]");
        await PressUntilAsync(page, "Control+K", async () => await input.CountAsync() == 1);
        await Expect(input).ToBeFocusedAsync();
        await input.PressSequentiallyAsync("slow");
        await Expect(page.Locator(".palette [role=option][aria-selected=true]")).ToContainTextAsync("slow-progress");
        await page.Keyboard.PressAsync("Enter");
        await Expect(page).ToHaveURLAsync(app.Url + "/cronlyn/jobs/slow-progress");

        await Expect(page.Locator(".palette")).ToHaveCountAsync(0); // the URL changes before the palette closes: the next one would not be told from it
        await PressUntilAsync(page, "Control+K", async () => await input.CountAsync() == 1); // on the job's page, the circuit may not listen yet
        await Expect(input).ToBeFocusedAsync(); // once its dialog is open: an Escape before that closes nothing
        await page.Keyboard.PressAsync("Escape");
        await Expect(page.Locator(".palette")).ToHaveCountAsync(0);
        await Expect(page.Locator("button[data-command-palette]")).ToBeFocusedAsync();

        await GotoAsync(page, "/cronlyn/runs");
        await page.Locator("main h1").ClickAsync(); // the focus on the page, not in a field
        await page.Keyboard.PressAsync("/");
        await Expect(page.Locator("input[name=name]")).ToBeFocusedAsync();
        AssertNoConsoleErrors();
    }

    [Fact]
    public async Task A_queue_sheet_takes_the_focus_and_closes_with_Escape()
    {
        var page = await PageAsync("ada");
        await GotoAsync(page, "/cronlyn/queues");

        var queue = page.Locator("tr[data-queue='default'] button.rb");
        await queue.FocusAsync();
        await page.Keyboard.PressAsync("Enter");
        await Expect(page.Locator("dialog[open] .modal-box.sheet")).ToBeFocusedAsync();

        await page.Keyboard.PressAsync("Escape");
        await Expect(page.Locator("dialog[open]")).ToHaveCountAsync(0);
        await Expect(queue).ToBeFocusedAsync();
        AssertNoConsoleErrors();
    }

    [Fact]
    public async Task A_job_state_change_appears_without_a_reload()
    {
        var page = await PageAsync("ada");
        await GotoAsync(page, "/cronlyn/runs");
        await page.EvaluateAsync("window.__notReloaded = true");

        var id = await app.EnqueueAsync("heartbeat");

        await Expect(page.Locator($"tr[data-job-id='{id}'] [data-state='Succeeded']")).ToBeVisibleAsync(new() { Timeout = 30_000 });
        (await page.EvaluateAsync<bool>("window.__notReloaded === true")).ShouldBeTrue("The page was reloaded.");
        AssertNoConsoleErrors();
    }

    [Fact]
    public async Task The_logs_and_progress_of_a_running_job_update_live()
    {
        var page = await PageAsync("ada");
        await GotoAsync(page, "/cronlyn/jobs/slow-progress");
        var before = await page.Locator("tr[data-job-id]").CountAsync();

        await ClickUntilAsync(page, "Trigger now", async () => await page.Locator("tr[data-job-id]").CountAsync() > before);
        var id = await page.Locator("tr[data-job-id]").First.GetAttributeAsync("data-job-id");
        await page.Locator($"[data-recent-runs] tr[data-job-id='{id}'] a.id").ClickAsync();
        var sheet = page.Locator("[data-execution-sheet]");
        await Expect(sheet.GetByRole(AriaRole.Heading, new() { Name = "Logs" })).ToBeVisibleAsync();
        await page.EvaluateAsync("window.__notReloaded = true");

        // Sample the page while the job runs (about 8 seconds): progress and log lines must move without a reload.
        var progress = new HashSet<string>();
        var logCounts = new HashSet<int>();
        var state = sheet.Locator("[data-state]").First;
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (await state.GetAttributeAsync("data-state") is var s && s != "Succeeded")
        {
            DateTime.UtcNow.ShouldBeLessThan(deadline, $"The job is still {s}.");
            if (s == "Running")
            {
                if (await sheet.Locator("[data-progress]").CountAsync() > 0)
                {
                    progress.Add((await sheet.Locator("[data-progress]").GetAttributeAsync("data-progress"))!);
                }

                logCounts.Add(await sheet.Locator("[data-logs] li").CountAsync());
            }

            await Task.Delay(250, Cancellation);
        }

        progress.Count.ShouldBeGreaterThanOrEqualTo(3, $"Progress seen while running: {string.Join(", ", progress)}");
        logCounts.Count.ShouldBeGreaterThanOrEqualTo(3, $"Log line counts seen while running: {string.Join(", ", logCounts)}");
        await Expect(sheet.Locator("[data-logs]")).ToContainTextAsync("Step 8 of 8");
        (await page.EvaluateAsync<bool>("window.__notReloaded === true")).ShouldBeTrue("The page was reloaded.");
        AssertNoConsoleErrors();
    }

    [Fact]
    public async Task Retry_trigger_pause_resume_and_change_schedule_work_and_are_audited_with_the_user()
    {
        var id = await app.DeadLetteredJobAsync();
        var page = await PageAsync("ada");

        // Retry: the replay is attempt 2, which fails again.
        await GotoAsync(page, $"/cronlyn/executions/{id}");
        var sheet = page.Locator("[data-execution-sheet]");
        await Expect(sheet.Locator("[data-state]").First).ToHaveAttributeAsync("data-state", "DeadLettered");
        await ClickUntilAsync(page, "Retry", async () => await sheet.GetByText("Attempt 2").CountAsync() > 0, sheet);
        await Expect(sheet.Locator("[data-state]").First).ToHaveAttributeAsync("data-state", "DeadLettered", new() { Timeout = 30_000 });

        // Trigger, pause, resume and change the schedule of the recurring job.
        await GotoAsync(page, "/cronlyn/jobs/always-fails");
        var schedule = page.Locator("[data-recurring-job] dl").First;
        var paused = page.Locator("[data-recurring-job] .panel-head .chip", new() { HasText = "Paused" });
        var before = await page.Locator("tr[data-job-id]").CountAsync();
        await ClickUntilAsync(page, "Trigger now", async () => await page.Locator("tr[data-job-id]").CountAsync() > before);
        await page.GetByRole(AriaRole.Button, new() { Name = "Pause…", Exact = true }).ClickAsync();
        await ClickUntilAsync(page, "Pause job", async () => await paused.CountAsync() == 1);
        await ClickUntilAsync(page, "Resume", async () => await paused.CountAsync() == 0);
        await page.GetByRole(AriaRole.Button, new() { Name = "Change schedule…", Exact = true }).ClickAsync();
        await page.GetByLabel("Cron expression").FillAsync("30 4 1 1 *");
        await page.GetByLabel("Time zone").FillAsync("Europe/Brussels");
        await ClickUntilAsync(page, "Save", async () => await schedule.Locator("code").TextContentAsync() == "30 4 1 1 *");
        await Expect(schedule).ToContainTextAsync("Europe/Brussels");
        await Expect(page.GetByRole(AriaRole.Alert)).ToHaveCountAsync(0);

        var audit = await app.AuditAsync();
        audit.ShouldContain(("ada", "dashboard", "retry", (string?)id));
        foreach (var action in new[] { "trigger", "pause", "resume", "update-schedule" })
        {
            audit.ShouldContain(("ada", "dashboard", action, (string?)"always-fails"));
        }

        AssertNoConsoleErrors();
    }

    [Fact]
    public async Task A_viewer_sees_no_action_buttons_but_can_explain_a_failure()
    {
        var id = await app.DeadLetteredJobAsync();
        var page = await PageAsync("vic");

        await GotoAsync(page, "/cronlyn/jobs/always-fails");
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Recent runs" })).ToBeVisibleAsync();
        foreach (var action in new[] { "Trigger now", "Pause…", "Resume", "Change schedule…", "Backfill…", "Run now", "Retry", "Cancel", "Delete" })
        {
            await Expect(page.GetByRole(AriaRole.Button, new() { Name = action, Exact = true })).ToHaveCountAsync(0);
        }

        await Expect(page.GetByLabel("Cron")).ToHaveCountAsync(0);

        await GotoAsync(page, $"/cronlyn/executions/{id}");
        var sheet = page.Locator("[data-execution-sheet]");
        await Expect(sheet.Locator("[data-state]").First).ToHaveAttributeAsync("data-state", "DeadLettered");
        foreach (var action in new[] { "Retry", "Cancel", "Delete" })
        {
            await Expect(sheet.GetByRole(AriaRole.Button, new() { Name = action, Exact = true })).ToHaveCountAsync(0);
        }

        await ClickUntilAsync(page, "Explain", async () => await sheet.Locator("[data-explanation]").CountAsync() > 0, sheet);
        await Expect(sheet.Locator("[data-explanation-summary]")).Not.ToBeEmptyAsync();
        AssertNoConsoleErrors();
    }

    [Fact]
    public async Task Explain_shows_why_a_job_failed_without_its_secrets()
    {
        var id = await app.DeadLetteredJobAsync();
        var page = await PageAsync("ada");
        await GotoAsync(page, $"/cronlyn/executions/{id}");

        var sheet = page.Locator("[data-execution-sheet]");
        await ClickUntilAsync(page, "Explain", async () => await sheet.Locator("[data-explanation]").CountAsync() > 0, sheet);

        var explanation = sheet.Locator("[data-explanation]");
        await Expect(sheet.Locator("[data-explanation-summary]")).Not.ToBeEmptyAsync();
        await Expect(sheet.Locator("[data-explanation-cause]")).Not.ToBeEmptyAsync();
        await Expect(sheet.Locator("[data-explanation-fixes] li").First).ToBeVisibleAsync();
        await Expect(explanation).ToContainTextAsync("TimeoutException");
        await Expect(explanation).Not.ToContainTextAsync("hunter2");
        AssertNoConsoleErrors();
    }

    [Fact]
    public async Task The_approver_approves_an_agent_request_on_the_approvals_page()
    {
        var id = await app.DeadLetteredJobAsync();
        await using var agent = await app.McpAsync("otto");
        var request = await agent.CallAsync("delete_job", new() { ["jobId"] = id });
        request.IsError.ShouldNotBe(true, request.Text());
        var approvalId = request.Structured().GetProperty("approvalRequestId").GetInt64();

        // A viewer sees the request but cannot decide.
        var viewer = await PageAsync("vic");
        await GotoAsync(viewer, $"/cronlyn/approvals/{approvalId}");
        await Expect(viewer.GetByText("Only a user with the permission")).ToBeVisibleAsync();
        await Expect(viewer.GetByRole(AriaRole.Button, new() { Name = "Approve" })).ToHaveCountAsync(0);

        var page = await PageAsync("ada");
        await GotoAsync(page, "/cronlyn/approvals");
        var row = page.Locator($"tr[data-approval-id='{approvalId}']");
        await Expect(row).ToContainTextAsync("delete_job");
        await Expect(row).ToContainTextAsync("otto");
        await row.GetByRole(AriaRole.Link).ClickAsync();

        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = $"Approval request {approvalId}" })).ToBeVisibleAsync();
        await page.GetByLabel("Comment").FillAsync("Checked with the invoice team");
        var state = page.Locator("[data-approval-state]");
        await ClickUntilAsync(page, "Approve", async () => await state.GetAttributeAsync("data-approval-state") == "Approved");
        await Expect(page.GetByText("Decided by ada")).ToContainTextAsync("Checked with the invoice team");

        // The agent repeats the call with the approved request: the job is deleted.
        var delete = await agent.CallAsync("delete_job", new() { ["jobId"] = id, ["approvalRequestId"] = approvalId });
        delete.IsError.ShouldNotBe(true, delete.Text());
        (await agent.CallAsync("get_job", new() { ["jobId"] = id })).IsError.ShouldBe(true);
        AssertNoConsoleErrors();
    }

    [Fact]
    public async Task Anonymous_access_is_refused()
    {
        var context = await chrome.Browser!.NewContextAsync(new() { BaseURL = app.Url });
        _contexts.Add(context);
        var page = await context.NewPageAsync();

        // Chrome turns an empty 401 page into a navigation error (net::ERR_HTTP_RESPONSE_CODE_FAILURE): the page shows nothing.
        var navigation = await Should.ThrowAsync<PlaywrightException>(() => page.GotoAsync("/cronlyn"));
        navigation.Message.ShouldContain("ERR_HTTP_RESPONSE_CODE_FAILURE");
        (await context.APIRequest.GetAsync(app.Url + "/cronlyn")).Status.ShouldBe(401);
        (await context.APIRequest.GetAsync(app.Url + "/cronlyn/approvals")).Status.ShouldBe(401);
        (await context.APIRequest.PostAsync(app.Url + "/cronlyn/_blazor/negotiate?negotiateVersion=1")).Status.ShouldBe(401);

        // An authenticated user without jobs:read is forbidden.
        var outsider = await context.APIRequest.GetAsync(
            app.Url + "/cronlyn",
            new() { Headers = new Dictionary<string, string> { ["Authorization"] = "Bearer " + await app.TokenAsync("nora") } });
        outsider.Status.ShouldBe(403);
    }

    [Fact]
    public async Task Without_a_policy_remote_requests_are_refused_and_local_ones_served()
    {
        // The second instance runs with the template defaults, on every interface.
        var remote = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Select(a => a.Address)
            .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a))
            ?? throw SkipException.ForSkip("This machine has no non-loopback IPv4 address to connect from.");

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        (await http.GetAsync(app.DefaultsUrl + "/cronlyn", Cancellation)).StatusCode.ShouldBe(HttpStatusCode.OK);
        try
        {
            (await http.GetAsync($"http://{remote}:{app.DefaultsPort}/cronlyn", Cancellation)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        }
        catch (TaskCanceledException timeout) when (!Cancellation.IsCancellationRequested)
        {
            // Seen on macOS, cause unknown (#216): tell a machine that drops the connection from a dashboard that does not answer.
            var connected = false;
            using var socket = new TcpClient();
            try
            {
                await socket.ConnectAsync(remote, app.DefaultsPort, Cancellation).AsTask().WaitAsync(TimeSpan.FromSeconds(5), Cancellation);
                connected = true;
            }
            catch (Exception exception) when (exception is SocketException or TimeoutException)
            {
                // Reported below.
            }

            throw new ShouldAssertException(
                $"The dashboard answers on loopback, but not on {remote}:{app.DefaultsPort} within 10 s. "
                + (connected ? "That address accepts connections: the app does not answer." : "That address accepts no connection: a firewall or a virtual network of this machine drops it."),
                timeout);
        }

        // Locally the page works in the browser too, with no credentials at all.
        var context = await chrome.Browser!.NewContextAsync(new() { BaseURL = app.DefaultsUrl });
        _contexts.Add(context);
        var page = await context.NewPageAsync();
        Watch(page);
        await GotoAsync(page, "/cronlyn/schedules");
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Schedules", Level = 1, Exact = true })).ToBeVisibleAsync();
        await Expect(page.GetByRole(AriaRole.Table, new() { Name = "Recurring jobs", Exact = true })).ToBeVisibleAsync();
        AssertNoConsoleErrors();
    }

    [Theory]
    [InlineData(null, ColorScheme.Light, "light", "rgb(109, 40, 217)", "rgb(255, 251, 235)")] // a first visit
    [InlineData(null, ColorScheme.Dark, "dark", "rgb(196, 181, 253)", "rgb(46, 16, 101)")]
    [InlineData("acme", ColorScheme.Dark, "light", "rgb(109, 40, 217)", "rgb(255, 251, 235)")]
    [InlineData("acme-dark", ColorScheme.Light, "dark", "rgb(196, 181, 253)", "rgb(46, 16, 101)")]
    public async Task The_dashboard_opens_in_the_hosts_theme_and_palette(string? stored, ColorScheme system, string theme, string primary, string raised)
    {
        var context = await chrome.Browser!.NewContextAsync(new() { BaseURL = app.HostThemeUrl, ColorScheme = system });
        _contexts.Add(context);
        var page = await context.NewPageAsync();
        Watch(page, warnings: true);
        // The theme at the moment the parser adds <body>, so before the first paint.
        await page.AddInitScriptAsync(
            """
            new MutationObserver((_, observer) => {
              if (!document.body) return;
              window.themeAtBody = document.documentElement.dataset.theme;
              observer.disconnect();
            }).observe(document, { childList: true, subtree: true });
            """);
        if (stored is not null)
        {
            await page.GotoAsync("/css/host.css"); // a page of the host: the same origin, so the same localStorage
            await page.EvaluateAsync("name => { localStorage.setItem('daisy-theme', name); localStorage.setItem('cronlyn-theme', name === 'acme' ? 'dark' : 'light'); }", stored);
        }

        foreach (var path in new[] { "/cronlyn", "/cronlyn/schedules", "/cronlyn/queues", "/cronlyn/runs" })
        {
            await GotoAsync(page, path);

            (await page.EvaluateAsync<string>("window.themeAtBody")).ShouldBe(theme, path);
            (await page.EvaluateAsync<string>("document.documentElement.dataset.theme")).ShouldBe(theme, path);
            // A primary button, then a colour of the daisyUI theme, which DaisyBlazor's components use.
            (await BackgroundAsync(page, "btn btn-primary", "")).ShouldBe(primary, path);
            (await BackgroundAsync(page, "", "var(--color-base-100)")).ShouldBe(raised, path);
            await Expect(page.Locator("[data-theme-toggle]")).ToHaveCountAsync(0);
            if (path == "/cronlyn")
            {
                // The factory floor draws with the tokens too, one of them in a notation (oklch(), hex with alpha) that three.js alone answers with a console warning.
                await Expect(page.Locator(".scene canvas").First).ToBeVisibleAsync();
            }
        }

        // The host's theme picker, in another tab.
        var host = await context.NewPageAsync();
        await host.GotoAsync("/css/host.css");
        var other = theme == "dark" ? "light" : "dark";
        await host.EvaluateAsync("name => localStorage.setItem('daisy-theme', name)", other == "dark" ? "acme-dark" : "acme");
        await Expect(page.Locator("html")).ToHaveAttributeAsync("data-theme", other);
        AssertNoConsoleErrors();
    }

    /// <summary>The background colour an element with these classes and this inline background gets on the page.</summary>
    private static Task<string> BackgroundAsync(IPage page, string classes, string background)
        => page.EvaluateAsync<string>(
            """
            ([classes, background]) => {
              const element = document.body.appendChild(document.createElement('div'));
              element.className = classes;
              element.style.transition = 'none';
              element.style.backgroundColor = background;
              const colour = getComputedStyle(element).backgroundColor;
              element.remove();
              return colour;
            }
            """, new[] { classes, background });

    /// <summary>A page signed in as <paramref name="user"/> (its bearer token on every request, the circuit's included).</summary>
    private async Task<IPage> PageAsync(string user)
    {
        var context = await chrome.Browser!.NewContextAsync(new()
        {
            BaseURL = app.Url,
            ExtraHTTPHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + await app.TokenAsync(user) },
        });
        _contexts.Add(context);
        var page = await context.NewPageAsync();
        Watch(page);
        return page;
    }

    private void Watch(IPage page, bool warnings = false)
    {
        page.Console += (_, message) =>
        {
            if (message.Type == "error" || (warnings && message.Type == "warning" && !message.Text.Contains("GL Driver Message", StringComparison.Ordinal)))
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

    /// <summary>
    /// Opens <paramref name="path"/> and waits until the Blazor circuit has rendered it. Blazor then replaces the prerendered page, where a key
    /// or a click does nothing (#213), with elements of its own: the page is ready once its first <c>main</c> has left the document.
    /// </summary>
    private async Task GotoAsync(IPage page, string path)
    {
        var rendered = new TaskCompletionSource();
        var seen = new List<string>();
        void OnSocket(object? sender, IWebSocket socket)
        {
            lock (seen)
            {
                seen.Add("socket " + socket.Url);
            }

            socket.SocketError += (_, e) => { lock (seen) { seen.Add("error " + e); } };
            socket.Close += (_, _) => { lock (seen) { seen.Add("closed"); } };
            socket.FrameReceived += (_, frame) =>
            {
                lock (seen)
                {
                    seen.Add($"frame text={frame.Text?.Length} binary={frame.Binary?.Length}");
                }

                if (socket.Url.Contains("/_blazor", StringComparison.Ordinal) && frame.Binary is { Length: > 0 })
                {
                    rendered.TrySetResult();
                }
            };
        }

        await page.AddInitScriptAsync("new MutationObserver(() => { window.prerendered ??= document.querySelector('main') ?? undefined; }).observe(document, { childList: true, subtree: true })");
        page.WebSocket += OnSocket;
        try
        {
            (await page.GotoAsync(path))!.Status.ShouldBe(200);
            try
            {
                await rendered.Task.WaitAsync(TimeSpan.FromSeconds(30), Cancellation);
                await page.WaitForFunctionAsync("window.prerendered?.isConnected === false && document.querySelector('main') !== null", null, new() { Timeout = 30_000 });
            }
            catch (TimeoutException timeout)
            {
                lock (seen)
                {
                    throw new ShouldAssertException(
                        $"The Blazor circuit of {path} never rendered.\nWebSockets: {string.Join("\n", seen)}\nConsole: {string.Join("\n", _consoleErrors)}\nApp:\n{app.Output[^Math.Min(app.Output.Length, 4000)..]}", timeout);
                }
            }
        }
        finally
        {
            page.WebSocket -= OnSocket;
        }
    }

    /// <summary>Presses <paramref name="key"/> every 2 seconds until <paramref name="done"/> holds, as ClickUntilAsync clicks.</summary>
    private static async Task PressUntilAsync(IPage page, string key, Func<Task<bool>> done)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            await page.Keyboard.PressAsync(key);
            var wait = DateTime.UtcNow.AddSeconds(2);
            while (DateTime.UtcNow < wait)
            {
                if (await done())
                {
                    return;
                }

                await Task.Delay(100, Cancellation);
            }

            DateTime.UtcNow.ShouldBeLessThan(deadline, $"Pressing '{key}' had no effect.");
        }
    }

    /// <summary>
    /// Clicks a button until <paramref name="done"/> holds. A click that lands between the prerender and the circuit's start is lost,
    /// so the click is repeated (every 2 seconds) until it has an effect.
    /// </summary>
    /// <summary>Clicks <paramref name="button"/> (in <paramref name="within"/>, such as an open sheet, when given) until <paramref name="done"/>.</summary>
    private static async Task ClickUntilAsync(IPage page, string button, Func<Task<bool>> done, ILocator? within = null)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            var target = within is null
                ? page.GetByRole(AriaRole.Button, new() { Name = button, Exact = true })
                : within.GetByRole(AriaRole.Button, new() { Name = button, Exact = true });
            await target.First.ClickAsync();
            var wait = DateTime.UtcNow.AddSeconds(2);
            while (DateTime.UtcNow < wait)
            {
                if (await done())
                {
                    return;
                }

                await Task.Delay(100, Cancellation);
            }

            DateTime.UtcNow.ShouldBeLessThan(deadline, $"Clicking '{button}' had no effect.");
        }
    }

    private void AssertNoConsoleErrors()
    {
        lock (_consoleErrors)
        {
            // ponytail: the SDK's Hot Reload browser tools (Debug builds in Development only, never published) fetch a fixed root URL that
            // only `dotnet watch` serves; under `dotnet run` it answers 404. Not the dashboard's request, so it is left out, with its console line.
            var hotReload = _consoleErrors.Any(e => e.Contains("/_framework/dotnet-browser-tools/", StringComparison.Ordinal));
            var errors = _consoleErrors
                .Where(e => !e.Contains("/_framework/dotnet-browser-tools/", StringComparison.Ordinal))
                .Where(e => !(hotReload && e.EndsWith("Failed to load resource: the server responded with a status of 404 (Not Found)", StringComparison.Ordinal)))
                .ToList();
            errors.ShouldBeEmpty("Browser console errors:\n" + string.Join("\n", errors));
        }
    }
}
