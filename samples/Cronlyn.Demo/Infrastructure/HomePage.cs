using System.Globalization;
using System.Net;
using System.Security.Claims;
using System.Text;
using Cronlyn.Demo.Demos;
using Cronlyn.Storage;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Cronlyn.Demo;

/// <summary>
/// "/" explains what is running, offers four things to try, and shows every demo with its jobs' latest executions, all read from
/// <see cref="IJobStorage"/> on each request (the page's script refetches it every 5 seconds). "/demo/status" returns the same data as
/// JSON (used by the smoke test). The styles and script are in wwwroot/; the colours and type come from brand/tokens.css.
/// </summary>
public static class HomePage
{
    /// <summary>How many executions per job the page reads: the tallies count them, the strip shows the newest <see cref="Strip"/>.</summary>
    private const int Window = 40;

    private const int Strip = 12;

    public sealed record ExecutionStatus(
        string Id, string State, string? ErrorCode, int Attempt, DateTimeOffset CreatedAt, DateTimeOffset DueAt, DateTimeOffset? StartedAt, DateTimeOffset? FinishedAt);

    public sealed record JobStatus(string Name, IReadOnlyDictionary<string, int> Counts, DateTimeOffset? LastRun, IReadOnlyList<ExecutionStatus> Latest);

    public sealed record DemoStatus(
        string Area, string Title, string File, string Shows, string WhereToLook, IReadOnlyList<string> Facts, IReadOnlyList<JobStatus> Jobs);

    public sealed record AreaStatus(string Name, string Summary);

    public sealed record StateTotal(string State, long Count, string? LatestId);

    public sealed record ApprovalStatus(long Id, string Source, string Action, string? Target, string Link);

    public sealed record Status(
        bool RealModel, string Health, IReadOnlyList<StateTotal> Totals, IReadOnlyList<AreaStatus> Areas, IReadOnlyList<DemoStatus> Demos,
        IReadOnlyList<ApprovalStatus> PendingApprovals, int? WaitingOrder, DateTimeOffset At);

    private static readonly JobState[] StateOrder =
        [JobState.Running, JobState.Enqueued, JobState.Scheduled, JobState.Succeeded, JobState.DeadLettered, JobState.Expired, JobState.Skipped, JobState.Cancelled];

    public static void MapHomePage(this WebApplication app, IReadOnlyList<DemoArea> areas)
    {
        app.MapGet("/demo/status", async (IServiceProvider services, CancellationToken cancellationToken)
            => Results.Json(await StatusAsync(areas, services, cancellationToken)));

        app.MapGet("/", async (HttpContext http, IServiceProvider services, IConfiguration configuration, int? paid, CancellationToken cancellationToken)
            => Results.Content(
                Render(await StatusAsync(areas, services, cancellationToken), http, configuration, paid),
                "text/html; charset=utf-8"));

        // brand/tokens.css, embedded at build time (see the .csproj): the one source of the brand's colours, type and spacing.
        app.MapGet("/demo/tokens.css", () => Results.Stream(
            typeof(HomePage).Assembly.GetManifestResourceStream("tokens.css")!, "text/css; charset=utf-8"));
    }

    private static async Task<Status> StatusAsync(IReadOnlyList<DemoArea> areas, IServiceProvider services, CancellationToken cancellationToken)
    {
        var storage = services.GetRequiredService<IJobStorage>();
        var demos = new List<DemoStatus>();
        foreach (var area in areas)
        {
            foreach (var demo in area.Demos)
            {
                var jobs = new List<JobStatus>();
                foreach (var name in demo.Info.Jobs)
                {
                    var items = (await storage.QueryJobsAsync(new JobQuery { JobName = name, Limit = Window }, cancellationToken)).Items;
                    jobs.Add(new JobStatus(
                        name,
                        items.GroupBy(j => j.State.ToString()).ToDictionary(g => g.Key, g => g.Count()),
                        items.Where(j => j.StartedAt is not null).Select(j => j.FinishedAt ?? j.StartedAt).FirstOrDefault(),
                        [.. items.Select(j => new ExecutionStatus(
                            j.Id.ToString(), j.State.ToString(), j.ErrorCode, j.Attempt, j.CreatedAt, j.DueAt, j.StartedAt, j.FinishedAt))]));
                }

                demos.Add(new DemoStatus(area.Name, demo.Info.Title, FileOf(demo), demo.Info.Shows, demo.Info.WhereToLook, demo.Facts, jobs));
            }
        }

        var totals = new List<StateTotal>();
        foreach (var state in StateOrder)
        {
            var count = await storage.CountJobsAsync(new JobQuery { States = [state] }, cancellationToken);
            var page = count == 0 ? null : await storage.QueryJobsAsync(new JobQuery { States = [state], Limit = 1 }, cancellationToken);
            var latest = page?.Items.Count > 0 ? page.Items[0] : null;
            totals.Add(new StateTotal(state.ToString(), count, latest?.Id.ToString()));
        }

        var health = await services.GetRequiredService<HealthCheckService>().CheckHealthAsync(cancellationToken);
        var pending = (await services.GetRequiredService<ApprovalService>().QueryAsync(ApprovalState.Pending, cancellationToken: cancellationToken)).Items;
        return new Status(
            DemoChatClients.UsesRealModel(services.GetRequiredService<IConfiguration>()),
            health.Status.ToString(),
            totals,
            [.. areas.Select(a => new AreaStatus(a.Name, a.Summary))],
            demos,
            [.. pending.Select(r => new ApprovalStatus(r.Id, r.Source, r.Action, r.Target, $"/cronlyn/approvals/{r.Id}"))],
            areas.SelectMany(a => a.Demos).OfType<WorkflowsDemo>().FirstOrDefault()?.WaitingOrder,
            DateTimeOffset.Now);
    }

    /// <summary>TypedJobsDemo lives in Demos/TypedJobs.cs.</summary>
    private static string FileOf(IDemo demo) => demo.GetType().Name.Replace("Demo", "", StringComparison.Ordinal) + ".cs";

    private static string Render(Status status, HttpContext http, IConfiguration configuration, int? paid)
    {
        var origin = $"{http.Request.Scheme}://{http.Request.Host}";
        var user = http.User;
        var postgres = !string.IsNullOrWhiteSpace(configuration.GetConnectionString("postgres"));
        var storageName = postgres ? "PostgreSQL" : "SQLite";
        var rate = configuration.GetValue("Demo:ActivityPerMinute", 20);
        var now = status.At;
        var html = new StringBuilder();

        html.Append(CultureInfo.InvariantCulture, $"""
            <!DOCTYPE html>
            <html lang="en">
            <head>
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <meta name="color-scheme" content="light dark">
            <title>Cronlyn demo</title>
            <link rel="icon" href="/favicon.svg" type="image/svg+xml">
            <link rel="preload" href="/fonts/inter.woff2" as="font" type="font/woff2" crossorigin>
            <link rel="preload" href="/fonts/instrument-sans.woff2" as="font" type="font/woff2" crossorigin>
            <link rel="stylesheet" href="/demo/tokens.css">
            <link rel="stylesheet" href="/demo.css">
            <script src="/demo.js" defer></script>
            </head>
            <body>
            <a class="skip" href="#main">Skip to content</a>
            <header class="top">
              <div class="wrap top-in">
                <a class="brand" href="/">{Lockup}<span class="brand-tag">Demo</span></a>
                <nav class="top-nav" aria-label="Main">
                  <a class="hide-sm" href="#try">Try it</a>
                  <a class="hide-sm" href="#demos">Demos</a>
                  <a id="nav-approvals" data-live href="/cronlyn/approvals">Approvals{(status.PendingApprovals.Count > 0 ? $"""<span class="badge" aria-label="{status.PendingApprovals.Count} pending">{status.PendingApprovals.Count}</span>""" : "")}</a>
                  <a class="btn btn-primary btn-sm" href="/cronlyn">Dashboard{Icon("arrow-up-right")}</a>
                </nav>
              </div>
            </header>
            <main id="main">
            <section class="hero wrap" aria-labelledby="hero-title">
              <div class="hero-copy">
                <h1 id="hero-title">Every Cronlyn feature, running on this machine.</h1>
                <p class="lead">{status.Demos.Count} small demos enqueue real jobs into {storageName} as you watch: retries and dead letters, chains and
                  workflows, LLM jobs with budgets, an MCP server for agents. {(status.RealModel
                      ? $"LLM calls go to <code>{E(configuration["Llm:Model"])}</code> at your endpoint and cost real tokens."
                      : "The one stand-in is the LLM provider: a scripted model, so no API key is needed.")}</p>
                <div class="actions">
                  <a class="btn btn-primary btn-lg" href="/cronlyn">Open the dashboard{Icon("arrow-right")}</a>
                  <a class="btn btn-lg" href="#try">Try it yourself</a>
                </div>
                <dl class="specs">
                  <div><dt>Storage</dt><dd>{storageName}</dd></div>
                  <div><dt>Workers</dt><dd>{configuration.GetValue("Demo:Workers", 8)}</dd></div>
                  <div><dt>Activity</dt><dd>{(rate > 0 ? $"{rate} rounds a minute" : "Off")}</dd></div>
                  <div><dt>Model</dt><dd>{(status.RealModel ? E(configuration["Llm:Model"]) : "Scripted")}</dd></div>
                  <div><dt>Health</dt><dd><a class="health h-{status.Health.ToLowerInvariant()}" href="/health">{status.Health}</a></dd></div>
                </dl>
              </div>
            """);
        RenderLedger(html, status);
        html.Append("</section>\n");

        RenderTry(html, status, user, origin, configuration, paid);
        RenderDemos(html, status, now);

        html.Append($"""
            </main>
            <footer class="foot">
              <div class="wrap foot-in">
                <p>Everything on this page is read from Cronlyn's storage, refreshed every 5 seconds while the tab is open. The approver
                  sign-in, the MCP token and the dashboard's local <code>demo-operator</code> sign-in are for local development only: never deploy this sample.</p>
                <p class="foot-links"><a href="/health">/health</a><a href="/demo/status">/demo/status</a><span>samples/Cronlyn.Demo/README.md</span></p>
              </div>
            </footer>
            <p class="sr-only" role="status" id="announcer"></p>
            </body>
            </html>
            """);
        return html.ToString();
    }

    private static void RenderLedger(StringBuilder html, Status status)
    {
        var total = status.Totals.Sum(t => t.Count);
        html.Append(CultureInfo.InvariantCulture, $"""
            <figure class="ledger" id="ledger" data-live aria-labelledby="ledger-title">
              <figcaption class="ledger-head">
                <h2 id="ledger-title">In storage now</h2>
                <p><span class="num">{total:N0}</span> executions <span aria-hidden="true">·</span> as of <time datetime="{status.At:O}">{status.At:HH:mm:ss}</time></p>
              </figcaption>
              <div class="ledger-bar" aria-hidden="true">
            """);
        foreach (var t in status.Totals.Where(t => t.Count > 0))
        {
            html.Append(CultureInfo.InvariantCulture, $"""<span class="{Css(t.State)}" style="flex-grow:{t.Count}"></span>""");
        }

        html.Append("</div>\n<table class=\"ledger-table\"><thead class=\"sr-only\"><tr><th scope=\"col\">State</th><th scope=\"col\">Executions</th><th scope=\"col\">Latest</th></tr></thead><tbody>");
        foreach (var t in status.Totals)
        {
            var latest = t.LatestId is null
                ? "<span class=\"none\">none</span>"
                : $"""<a href="/cronlyn/executions/{t.LatestId}" aria-label="Open the latest {Words(t.State)} execution">Latest{Icon("arrow-right")}</a>""";
            html.Append(CultureInfo.InvariantCulture, $"""<tr class="{Css(t.State)}{(t.Count == 0 ? " zero" : "")}"><th scope="row">{Glyph(t.State)}{Words(t.State)}</th><td class="num">{t.Count:N0}</td><td>{latest}</td></tr>""");
        }

        html.Append("</tbody></table>\n</figure>\n");
    }

    private static void RenderTry(StringBuilder html, Status status, ClaimsPrincipal user, string origin, IConfiguration configuration, int? paid)
    {
        html.Append("""
            <section class="try" id="try" aria-labelledby="try-title">
              <div class="wrap">
                <div class="section-head">
                  <h2 id="try-title">Try it yourself</h2>
                  <p>Four things to do in the next five minutes. Each one changes real state that you can follow in the dashboard.</p>
                </div>
            """);
        if (paid is { } order)
        {
            html.Append(CultureInfo.InvariantCulture, $"""<p class="notice" role="status">{Icon("check")}<span>Payment confirmed for order {order}. <a href="/cronlyn/jobs/fulfill-order">fulfill-order</a> resumes and ships it.</span></p>""");
        }

        // One panel, one row per action: what it shows on the left, the live state and the control on the right (the ledger's row language).
        html.Append("<ol class=\"try-list\">\n");

        // 1. Approve: the workflow's pending request, behind the dev-only approver sign-in.
        var approval = status.PendingApprovals.FirstOrDefault(a => a.Source == "workflow") ?? (status.PendingApprovals is [var first, ..] ? first : null);
        var signedIn = user.Identity?.IsAuthenticated == true;
        html.Append(CultureInfo.InvariantCulture, $"""
            <li class="try-row" id="try-approve" data-live>
              <div class="try-copy">
                <h3>Approve a workflow step</h3>
                <p><code>publish-article</code> stops and waits for someone with <code>approvals:decide</code> (the role <code>CronlynApprover</code> here). Approve it and the
                  workflow publishes; reject it and it tells the author.</p>
              </div>
              <div class="try-side">
                <p class="try-state">{(approval is null ? "No request pending. The next article arrives with the next round." : $"Request #{approval.Id} is pending: step <code>{E(approval.Action)}</code>.")}</p>
            """);
        if (signedIn)
        {
            html.Append(CultureInfo.InvariantCulture, $"""
                <div class="try-action">
                  {(approval is null ? "" : $"""<a class="btn btn-primary" href="{E(approval.Link)}">Review request #{approval.Id}{Icon("arrow-right")}</a>""")}
                  <form method="post" action="/demo/sign-out" class="signed">Signed in as <strong>{E(user.Identity!.Name)}</strong>. <button class="link">Sign out</button></form>
                </div>
                """);
        }
        else
        {
            html.Append(CultureInfo.InvariantCulture, $"""
                <form class="try-action" method="post" action="/demo/sign-in">
                  <input type="hidden" name="returnUrl" value="{E(approval?.Link ?? "/cronlyn/approvals")}">
                  <button class="btn btn-primary">Sign in as the demo approver</button>
                  <span class="hint">Dev-only cookie sign-in</span>
                </form>
                """);
        }

        html.Append("</div></li>\n");

        // 2. Fail: enqueue a job that always times out, then press Explain on its page.
        html.Append(CultureInfo.InvariantCulture, $"""
            <li class="try-row" id="try-fail">
              <div class="try-copy">
                <h3>Break a job, then ask why</h3>
                <p><code>charge-legacy-gateway</code> times out 3 times and is dead-lettered within seconds. On its page, press
                  <strong>Explain</strong>: a diagnosis written from its attempts and its logs, with the logged password redacted.</p>
              </div>
              <div class="try-side">
                <form class="try-action" method="post" action="/demo/try/failure">
                  <button class="btn btn-primary">Enqueue a failing job{Icon("arrow-right")}</button>
                  <span class="hint">Opens its execution page</span>
                </form>
              </div>
            </li>
            """);

        // 3. Event: confirm the waiting order's payment, as a payment provider's webhook would.
        html.Append("""
            <li class="try-row" id="try-event" data-live>
              <div class="try-copy">
                <h3>Send an external event</h3>
            """);
        if (status.WaitingOrder is { } waiting)
        {
            html.Append(CultureInfo.InvariantCulture, $"""
                    <p><code>fulfill-order</code> for order {waiting} is suspended until a <code>payment-confirmed</code> event arrives. Send it
                      the way a payment provider's webhook would.</p>
                  </div>
                  <div class="try-side">
                    <form class="try-action" method="post" action="/demo/orders/{waiting}/payment">
                      <button class="btn btn-primary">Confirm payment for order {waiting}</button>
                    </form>
                    <div class="cmd"><div class="cmd-head"><span>Or with curl</span></div><pre><code>curl -X POST {origin}/demo/orders/{waiting}/payment</code></pre></div>
                  </div>
                """);
        }
        else
        {
            html.Append("""
                    <p><code>fulfill-order</code> waits for a <code>payment-confirmed</code> event.</p>
                  </div>
                  <div class="try-side"><p class="try-state">No order is waiting yet: one starts with the next round.</p></div>
                """);
        }

        html.Append("</li>\n");

        // 4. MCP: the commands to connect Claude Code or the MCP Inspector.
        var mcp = $"{origin}/cronlyn/mcp";
        var token = DemoAuth.Token(configuration);
        html.Append(CultureInfo.InvariantCulture, $"""
            <li class="try-row" id="try-mcp">
              <div class="try-copy">
                <h3>Connect an agent over MCP</h3>
                <p>The MCP server at <code>{E(mcp)}</code> exposes <code>list_jobs</code>, <code>explain_failure</code>,
                  <code>schedule_job</code> and six more tools. Ask your agent why the last <code>charge-legacy-gateway</code> job failed,
                  or have it delete a job: that one waits for your approval.</p>
                <p class="hint dev-only">{Icon("shield")}The token is for local development only and is accepted from this machine only.</p>
              </div>
              <div class="try-side">
                <div class="cmd">
                  <div class="cmd-head"><span>Claude Code</span><button class="btn btn-sm copy" type="button" data-copy="cmd-claude">{Icon("copy")}<span>Copy</span></button></div>
                  <pre id="cmd-claude"><code>claude mcp add --transport http cronlyn-demo {E(mcp)} --header "Authorization: Bearer {E(token)}"</code></pre>
                </div>
                <div class="cmd">
                  <div class="cmd-head"><span>MCP Inspector</span><button class="btn btn-sm copy" type="button" data-copy="cmd-inspector">{Icon("copy")}<span>Copy</span></button></div>
                  <pre id="cmd-inspector"><code>npx @modelcontextprotocol/inspector</code></pre>
                  <p class="hint">Transport <em>Streamable HTTP</em>, URL <code>{E(mcp)}</code>, header <code>Authorization: Bearer {E(token)}</code>.</p>
                </div>
              </div>
            </li>
            </ol>
            </div>
            </section>
            """);
    }

    private static void RenderDemos(StringBuilder html, Status status, DateTimeOffset now)
    {
        html.Append(CultureInfo.InvariantCulture, $"""
            <section class="demos wrap" id="demos" aria-labelledby="demos-title">
              <div class="section-head">
                <h2 id="demos-title">{status.Demos.Count} demos, by feature</h2>
                <p>Each is one file in <code>samples/Cronlyn.Demo/Demos</code>. The glyphs are a job's latest executions, newest first: select one to
                  open it in the dashboard.</p>
              </div>
              <div class="demos-bar">
                <nav class="area-nav" aria-label="Feature areas">
            """);
        foreach (var area in status.Areas)
        {
            html.Append(CultureInfo.InvariantCulture, $"""<a href="#{Slug(area.Name)}">{E(area.Name)}<span class="num">{status.Demos.Count(d => d.Area == area.Name)}</span></a>""");
        }

        html.Append("</nav>\n<ul class=\"legend\" aria-label=\"Job states\">");
        foreach (var state in StateOrder)
        {
            html.Append(CultureInfo.InvariantCulture, $"""<li class="{Css(state.ToString())}">{Glyph(state.ToString())}{Words(state.ToString())}</li>""");
        }

        html.Append("</ul>\n</div>\n");

        foreach (var area in status.Areas)
        {
            var slug = Slug(area.Name);
            html.Append(CultureInfo.InvariantCulture, $"""
                <section class="area" id="{slug}" aria-labelledby="{slug}-title">
                  <header class="area-head"><h3 id="{slug}-title">{E(area.Name)}</h3><p>{E(area.Summary)}</p></header>
                  <div class="demo-grid">
                """);
            foreach (var demo in status.Demos.Where(d => d.Area == area.Name))
            {
                RenderDemo(html, demo, now);
            }

            html.Append("</div>\n</section>\n");
        }

        html.Append("</section>\n");
    }

    private static void RenderDemo(StringBuilder html, DemoStatus demo, DateTimeOffset now)
    {
        var id = "demo-" + Slug(demo.Title);
        html.Append(CultureInfo.InvariantCulture, $"""
            <article class="demo" id="{id}" data-live aria-labelledby="{id}-title">
              <header class="demo-head"><h4 id="{id}-title">{E(demo.Title)}</h4><code class="file">{E(demo.File)}</code></header>
              <p class="shows">{E(demo.Shows)}</p>
            """);
        if (demo.Facts.Count > 0)
        {
            html.Append("<ul class=\"facts\">");
            foreach (var fact in demo.Facts)
            {
                html.Append(CultureInfo.InvariantCulture, $"<li>{E(fact)}</li>");
            }

            html.Append("</ul>");
        }

        if (demo.Jobs.Count > 0)
        {
            html.Append("<ul class=\"jobs\">");
            foreach (var job in demo.Jobs)
            {
                RenderJob(html, job, now);
            }

            html.Append("</ul>");
        }

        html.Append(CultureInfo.InvariantCulture, $"""<p class="look"><span>Where to look</span>{E(demo.WhereToLook)}</p></article>""");
    }

    private static void RenderJob(StringBuilder html, JobStatus job, DateTimeOffset now)
    {
        var name = Uri.EscapeDataString(job.Name);
        var last = job.LastRun is { } run ? $"""last run <time datetime="{run:O}">{Ago(run, now)}</time>""" : "not run yet";
        html.Append(CultureInfo.InvariantCulture, $"""
            <li class="job">
              <div class="job-head"><a class="job-name" href="/cronlyn/jobs/{name}">{E(job.Name)}</a><span class="last">{last}</span></div>
            """);

        if (job.Latest.Count > 0)
        {
            html.Append(CultureInfo.InvariantCulture, $"""<ol class="strip" aria-label="Latest executions of {E(job.Name)}, newest first">""");
            foreach (var e in job.Latest.Take(Strip))
            {
                var label = Label(e, now);
                html.Append(CultureInfo.InvariantCulture, $"""<li><a class="cell {Css(e.State)}" href="/cronlyn/executions/{e.Id}" title="{E(label)}" aria-label="{E(label)}">{Glyph(e.State)}</a></li>""");
            }

            html.Append("</ol>\n<p class=\"tally\">");
            foreach (var state in StateOrder)
            {
                if (job.Counts.TryGetValue(state.ToString(), out var n))
                {
                    html.Append(CultureInfo.InvariantCulture, $"""<span class="t {Css(state.ToString())}" title="{n} {Words(state.ToString())}">{Glyph(state.ToString())}<span class="num">{n}</span><span class="sr-only"> {Words(state.ToString())}</span></span>""");
                }
            }

            html.Append(CultureInfo.InvariantCulture, $"""<span class="window">in the last {job.Latest.Count}</span>""");
            if (job.Latest.FirstOrDefault(e => e.ErrorCode is not null)?.ErrorCode is { } code)
            {
                html.Append(CultureInfo.InvariantCulture, $"""<code class="code">{E(code)}</code>""");
            }

            html.Append("</p>");
        }

        html.Append("</li>\n");
    }

    /// <summary>"Succeeded after 3 attempts, 12 s ago", "Scheduled, due in 30 s", "Running, attempt 2, started 4 s ago".</summary>
    private static string Label(ExecutionStatus e, DateTimeOffset now) => e.State switch
    {
        nameof(JobState.Scheduled) => $"Scheduled, due {Ago(e.DueAt, now)}",
        nameof(JobState.Enqueued) => $"Enqueued {Ago(e.DueAt, now)}",
        nameof(JobState.Running) => $"Running, attempt {e.Attempt}, started {Ago(e.StartedAt ?? e.CreatedAt, now)}",
        _ => $"{Words(e.State)}{(e.Attempt > 1 ? $" after {e.Attempt} attempts" : "")}{(e.ErrorCode is null ? "" : $" ({e.ErrorCode})")}, {Ago(e.FinishedAt ?? e.CreatedAt, now)}",
    };

    private static string Ago(DateTimeOffset at, DateTimeOffset now)
    {
        var seconds = (now - at).TotalSeconds;
        return seconds switch
        {
            < -1 => "in " + Span(-seconds),
            < 5 => "just now",
            _ => Span(seconds) + " ago",
        };

        static string Span(double s) => s switch
        {
            < 60 => $"{(int)s} s",
            < 3600 => $"{(int)(s / 60)} min",
            < 86400 => $"{(int)(s / 3600)} h",
            _ => $"{(int)(s / 86400)} d",
        };
    }

    /// <summary>"DeadLettered" is written "Dead-lettered" for people; the state name stays in the dashboard and the logs.</summary>
    private static string Words(string state) => state == nameof(JobState.DeadLettered) ? "Dead-lettered" : state;

    /// <summary>"DeadLettered" → "s-dead-lettered", matching --cr-state-dead-lettered in brand/tokens.css.</summary>
    private static string Css(string state) => "s-" + string.Concat(state.Select((c, i) => char.IsUpper(c) && i > 0 ? "-" + char.ToLowerInvariant(c) : char.ToLowerInvariant(c).ToString()));

    private static string Slug(string text) => string.Join('-', text.ToLowerInvariant().Split(Separators, StringSplitOptions.RemoveEmptyEntries));

    private static readonly char[] Separators = [' ', ',', ':', '-', '(', ')', '/'];

    private static string E(string? text) => WebUtility.HtmlEncode(text ?? "");

    /// <summary>The Lucide glyph of each job state (brand/BRAND.md, Job states): a state is never shown by colour alone.</summary>
    private static string Glyph(string state) => Icon(state switch
    {
        nameof(JobState.Scheduled) => "calendar-clock",
        nameof(JobState.Enqueued) => "list-ordered",
        nameof(JobState.Running) => "loader-circle",
        nameof(JobState.Succeeded) => "circle-check",
        nameof(JobState.Skipped) => "skip-forward",
        nameof(JobState.Expired) => "hourglass",
        nameof(JobState.Cancelled) => "ban",
        _ => "octagon-x",
    });

    private static string Icon(string name) => $"""<svg class="i i-{name}" viewBox="0 0 24 24" aria-hidden="true" focusable="false">{Icons[name]}</svg>""";

    // Lucide (ISC licence), https://lucide.dev: 24 px grid, stroke and caps set in demo.css.
    private static readonly Dictionary<string, string> Icons = new()
    {
        ["calendar-clock"] = """<path d="M21 7.5V6a2 2 0 0 0-2-2H5a2 2 0 0 0-2 2v14a2 2 0 0 0 2 2h3.5"/><path d="M16 2v4"/><path d="M8 2v4"/><path d="M3 10h5"/><path d="M17.5 17.5 16 16.3V14"/><circle cx="16" cy="16" r="6"/>""",
        ["list-ordered"] = """<path d="M10 12h11"/><path d="M10 18h11"/><path d="M10 6h11"/><path d="M4 10h2"/><path d="M4 6h1v4"/><path d="M6 18H4c0-1 2-2 2-3s-1-1.5-2-1"/>""",
        ["loader-circle"] = """<path d="M21 12a9 9 0 1 1-6.219-8.56"/>""",
        ["circle-check"] = """<circle cx="12" cy="12" r="10"/><path d="m9 12 2 2 4-4"/>""",
        ["skip-forward"] = """<polygon points="5 4 15 12 5 20 5 4"/><line x1="19" x2="19" y1="5" y2="19"/>""",
        ["hourglass"] = """<path d="M5 22h14"/><path d="M5 2h14"/><path d="M17 22v-4.172a2 2 0 0 0-.586-1.414L12 12l-4.414 4.414A2 2 0 0 0 7 17.828V22"/><path d="M7 2v4.172a2 2 0 0 0 .586 1.414L12 12l4.414-4.414A2 2 0 0 0 17 6.172V2"/>""",
        ["ban"] = """<circle cx="12" cy="12" r="10"/><path d="m4.9 4.9 14.2 14.2"/>""",
        ["octagon-x"] = """<path d="m15 9-6 6"/><path d="M2.586 16.726A2 2 0 0 1 2 15.312V8.688a2 2 0 0 1 .586-1.414l4.688-4.688A2 2 0 0 1 8.688 2h6.624a2 2 0 0 1 1.414.586l4.688 4.688A2 2 0 0 1 22 8.688v6.624a2 2 0 0 1-.586 1.414l-4.688 4.688a2 2 0 0 1-1.414.586H8.688a2 2 0 0 1-1.414-.586z"/><path d="m9 9 6 6"/>""",
        ["shield"] = """<path d="M20 13c0 5-3.5 7.5-7.66 8.95a1 1 0 0 1-.67-.01C7.5 20.5 4 18 4 13V6a1 1 0 0 1 1-1c2 0 4.5-1.2 6.24-2.72a1.17 1.17 0 0 1 1.52 0C14.51 3.81 17 5 19 5a1 1 0 0 1 1 1z"/>""",
        ["copy"] = """<rect width="14" height="14" x="8" y="8" rx="2" ry="2"/><path d="M4 16c-1.1 0-2-.9-2-2V4c0-1.1.9-2 2-2h10c1.1 0 2 .9 2 2"/>""",
        ["check"] = """<path d="M20 6 9 17l-5-5"/>""",
        ["arrow-right"] = """<path d="M5 12h14"/><path d="m12 5 7 7-7 7"/>""",
        ["arrow-up-right"] = """<path d="M7 7h10v10"/><path d="M7 17 17 7"/>""",
    };

    // brand/logo/cronlyn-lockup-light.svg with its fills moved to CSS (the light and dark lockups differ only in colour), so it follows the
    // theme; the cell slides out once on first paint (BRAND.md, Motion).
    private const string Lockup = """<svg class="lockup" xmlns="http://www.w3.org/2000/svg" viewBox="0 8 308 66" role="img" aria-label="Cronlyn"><g transform="matrix(1.1304 0 0 1.1304 -10.174 -2.174)"><path class="lg-mark" d="M34 9h-8A17 17 0 0 0 9 26v12a17 17 0 0 0 17 17h29V45H26a7 7 0 0 1-7-7V26a7 7 0 0 1 7-7h8z"/><path class="lg-cell" d="M43 9h9a3 3 0 0 1 3 3v4a3 3 0 0 1-3 3h-9a3 3 0 0 1-3-3v-4a3 3 0 0 1 3-3z"/></g><path class="lg-word" fill-rule="evenodd" transform="translate(72)" d="M28 24H14A14 14 0 0 0 0 38v8a14 14 0 0 0 14 14h14v-8H14a6 6 0 0 1-6-6v-8a6 6 0 0 1 6-6h14zM35 60V24h12a12 12 0 0 1 12 12h-8a4 4 0 0 0-4-4h-4v28zM78 24h4a14 14 0 0 1 14 14v8a14 14 0 0 1-14 14h-4a14 14 0 0 1-14-14v-8a14 14 0 0 1 14-14zm0 8a6 6 0 0 0-6 6v8a6 6 0 0 0 6 6h4a6 6 0 0 0 6-6v-8a6 6 0 0 0-6-6zM103 60V24h18a14 14 0 0 1 14 14v22h-8V38a6 6 0 0 0-6-6h-10v28zM142 8h8v38a6 6 0 0 0 6 6h4v8h-4a14 14 0 0 1-14-14zM165 24h8v22a6 6 0 0 0 6 6h10V24h8v36a14 14 0 0 1-14 14h-14v-8h14a6 6 0 0 0 6-6h-10a14 14 0 0 1-14-14zM204 60V24h18a14 14 0 0 1 14 14v22h-8V38a6 6 0 0 0-6-6h-10v28z"/></svg>""";
}
