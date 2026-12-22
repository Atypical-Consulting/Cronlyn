<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="brand/logo/cronlyn-lockup-dark.svg">
    <img alt="Cronlyn" src="brand/logo/cronlyn-lockup-light.svg" height="48">
  </picture>
</p>

<p align="center"><strong>The AI-first job scheduler for .NET.</strong></p>

<p align="center">
  <a href="https://github.com/Atypical-Consulting/Cronlyn/actions/workflows/ci.yml"><img alt="CI" src="https://github.com/Atypical-Consulting/Cronlyn/actions/workflows/ci.yml/badge.svg"></a>
  <a href="https://www.nuget.org/packages/Cronlyn"><img alt="NuGet" src="https://img.shields.io/nuget/vpre/Cronlyn?label=nuget"></a>
  <a href="LICENSE"><img alt="License: MIT" src="https://img.shields.io/badge/license-MIT-blue"></a>
  <a href="https://dotnet.microsoft.com/download"><img alt=".NET 10 and 11" src="https://img.shields.io/badge/.NET-10%20%7C%2011-512BD4"></a>
</p>

<p align="center">
  <a href="https://atypical-consulting.github.io/Cronlyn/docs/">Docs</a> ·
  <a href="https://atypical-consulting.github.io/Cronlyn/tutorial/">Tutorial</a> ·
  <a href="https://atypical-consulting.github.io/Cronlyn/compare/">Compare</a> ·
  <a href="https://atypical-consulting.github.io/Cronlyn/benchmarks/">Benchmarks</a>
</p>

Cronlyn is an open-source job scheduler for .NET 10 and .NET 11.

- **LLM calls are first-class jobs**: typed structured output, token budgets, tokens-per-minute limits, HTTP 429 handling, daily cost limits, model fallback, and no double billing after a crash.
- **AI agents can operate it** through a built-in MCP server, with permissions, dry runs and an audit log.
- **Everything else a modern scheduler needs**: cron with time zones, retries, a dead letter queue, a real-time dashboard, OpenTelemetry, clustering on the database you already have. MIT, every feature free.

> **Before 1.0.** The API can still change between 0.x releases. See [Status](#status) before you depend on it.

<p align="center">
  <a href="https://atypical-consulting.github.io/Cronlyn/"><img alt="The Cronlyn dashboard Overview: running, succeeded and dead-lettered jobs, LLM spend today, the queues and the jobs that need attention" src="docs/images/dashboard-overview.webp" width="800"></a>
</p>

## Contents

[Quick start](#quick-start) · [Packages](#packages) · [Features](#features) · [How it compares](#how-it-compares) · [Try the demo](#try-the-demo) · [Architecture](#architecture) · [Tech stack](#tech-stack) · [Contributing](#contributing) · [Status](#status) · [Roadmap](#roadmap) · [License](#license)

## Quick start

From [Getting started](https://atypical-consulting.github.io/Cronlyn/docs/getting-started.html): an ASP.NET Core app on .NET 10 or .NET 11 with PostgreSQL storage.

**1. Install.**

```bash
dotnet add package Cronlyn
dotnet add package Cronlyn.EntityFrameworkCore
dotnet add package Cronlyn.Dashboard
dotnet add package Npgsql.EntityFrameworkCore.PostgreSQL
dotnet add package Microsoft.EntityFrameworkCore.Design
```

**2. Add the Cronlyn tables to your DbContext**, then run `dotnet ef migrations add AddCronlyn` and `dotnet ef database update`.

```csharp
public sealed class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyCronlynConfiguration();
    }
}
```

**3. Write a job.** The name is its stable identity in storage, the dashboard and the MCP server. The source generator creates `AddSendWelcomeEmailJob()` at compile time: nothing is discovered by reflection.

```csharp
public sealed record WelcomeEmailPayload(int UserId);

[CronlynJob("send-welcome-email")]
public sealed class SendWelcomeEmail(IEmailSender email) : IJob<WelcomeEmailPayload>
{
    public Task ExecuteAsync(WelcomeEmailPayload payload, JobContext context, CancellationToken cancellationToken)
        => email.SendWelcomeAsync(payload.UserId, cancellationToken);
}
```

**4. Register Cronlyn, map the dashboard and enqueue.**

```csharp
var builder = WebApplication.CreateBuilder(args);

builder.Services.AddDbContextPool<AppDbContext>(o =>
    o.UseNpgsql(builder.Configuration.GetConnectionString("app")));
builder.Services.AddScoped<IEmailSender, SmtpEmailSender>();

builder.Services.AddCronlyn(cronlyn =>
{
    cronlyn.UseEntityFrameworkCore<AppDbContext>();
    cronlyn.AddSendWelcomeEmailJob();
    cronlyn.AddDashboard();
});

var app = builder.Build();

app.MapCronlynDashboard();

app.MapPost("/users/{id:int}/welcome", async (int id, IJobScheduler jobs) =>
{
    JobId jobId = await jobs.EnqueueAsync<SendWelcomeEmail>(new WelcomeEmailPayload(id));
    return Results.Accepted(value: jobId);
});

app.Run();
```

**5. Add a recurring job.** It runs every night at 02:00 Brussels time, once per occurrence even with several nodes, across daylight saving changes.

```csharp
[CronlynJob("nightly-report")]
public sealed class NightlyReport(ReportService reports) : IJob
{
    public Task ExecuteAsync(JobContext context, CancellationToken cancellationToken)
        => reports.BuildAsync(cancellationToken);
}
```

```csharp
cronlyn.AddNightlyReportJob(job => job.RunOn("0 2 * * *", timeZone: "Europe/Brussels"));
```

**6. Open the dashboard** at `/cronlyn`. Until you configure `cronlyn.AddSecurity` it only answers requests from the local machine; [protect it](https://atypical-consulting.github.io/Cronlyn/docs/security.html) before you deploy.

Prefer a ready-made project? The template creates a worker with a sample job, SQLite storage, the dashboard and the MCP server (`--storage postgres|sqlserver|mysql|redis|inmemory`, `--no-dashboard`, `--no-mcp` and `--ai` change that), and two item templates add jobs:

<!-- x-release-please-start-version -->
```bash
dotnet new install Cronlyn.Templates::0.5.0
dotnet new cronlyn-worker -n Acme.Jobs
cd Acme.Jobs
dotnet new cronlyn-job -n SendReport
```
<!-- x-release-please-end -->

## Packages

| Package | Contains |
| --- | --- |
| [`Cronlyn`](src/Cronlyn) | Core scheduler, source generator, Roslyn analyzers, in-memory storage, natural-language schedules, OpenTelemetry instrumentation, health checks, alerts to Slack, Teams and webhooks, result delivery to HTTP endpoints |
| [`Cronlyn.EntityFrameworkCore`](src/Cronlyn.EntityFrameworkCore) | Storage in your DbContext: PostgreSQL, SQL Server, SQLite, MySQL |
| [`Cronlyn.Redis`](src/Cronlyn.Redis) | Storage in Redis: one server, Sentinel or Cluster, TLS |
| [`Cronlyn.Dashboard`](src/Cronlyn.Dashboard) | Real-time Blazor dashboard |
| [`Cronlyn.AI`](src/Cronlyn.AI) | LLM jobs on `Microsoft.Extensions.AI`, LLM fallback for schedules and failure diagnosis |
| [`Cronlyn.Mcp`](src/Cronlyn.Mcp) | MCP server for agents |
| [`Cronlyn.Api`](src/Cronlyn.Api) | HTTP API with OpenAPI and ProblemDetails, API keys, and the remote client's server side |
| [`Cronlyn.Workflows`](src/Cronlyn.Workflows) | Durable workflows, human approval, external events |
| [`Cronlyn.Scripts`](src/Cronlyn.Scripts) | Python and Node.js scripts as jobs, one supervised process per execution, with `uv run --script` or `node` |
| [`Cronlyn.Aspire.Hosting`](src/Cronlyn.Aspire.Hosting) | Aspire AppHost integration: a link to the Cronlyn dashboard |
| [`Cronlyn.Templates`](src/Cronlyn.Templates) | `dotnet new cronlyn-worker`, `cronlyn-job` and `cronlyn-llm-job` templates |

## Features

| Area | What you get | Docs |
| --- | --- | --- |
| Jobs | Attribute plus interface, typed payloads and results, DI, payload versioning, NativeAOT and trimming in the core package | [Jobs](https://atypical-consulting.github.io/Cronlyn/docs/jobs.html) |
| Scheduling | Enqueue, delay, cron with time zones and DST, misfire policies, runtime pause/resume/update, plain-English schedules | [Scheduling](https://atypical-consulting.github.io/Cronlyn/docs/scheduling.html) |
| Reliability | Retries with back-off, dead letter and replay, idempotency keys, timeouts, cancellation, concurrency limits, queues, middleware | [Execution](https://atypical-consulting.github.io/Cronlyn/docs/execution.html) |
| Chaining | Typed continuations and compensation, fan-out/fan-in, durable workflows with human approval and external events | [Workflows](https://atypical-consulting.github.io/Cronlyn/docs/workflows.html) |
| Integrations | Trigger a job from a signed webhook (Standard Webhooks, HMAC, API key or your own rule), once per delivery; poll a system that cannot call you, with a durable cursor and one job per new item; run a job once per file that lands in a folder, across nodes; send a job's result to another system's HTTP endpoint through a durable delivery job: retries, replay, alerts, `Idempotency-Key`, Standard Webhooks signatures | [Integrations](https://atypical-consulting.github.io/Cronlyn/docs/integrations.html) |
| Storage | EF Core (PostgreSQL, SQL Server, SQLite, MySQL) inside your transaction, Redis (Cluster, Sentinel, TLS), in-memory; multi-node with no extra server | [Storage and clustering](https://atypical-consulting.github.io/Cronlyn/docs/storage-and-clustering.html) |
| Python jobs | A Python script as a job, one process per execution: `uv run --script` with inline dependencies, payload on standard input, output in the logs, exit code as the outcome, SIGTERM then kill on timeout or cancel | [Python jobs](https://atypical-consulting.github.io/Cronlyn/docs/python-jobs.html) |
| Node.js jobs | A JavaScript or TypeScript script as a job, through the same runner: `node <script>` with no flag, packages from the `node_modules` installed at deploy | [Node.js jobs](https://atypical-consulting.github.io/Cronlyn/docs/node-jobs.html) |
| LLM jobs | `LlmJob<TPayload, TOutput>`, token budget per execution, tokens per minute, HTTP 429, daily cost limit, model fallback | [LLM jobs](https://atypical-consulting.github.io/Cronlyn/docs/llm-jobs.html) |
| MCP server | List, schedule, retry and diagnose jobs from an agent, with permissions, dry runs, audit log and secret redaction | [MCP server](https://atypical-consulting.github.io/Cronlyn/docs/mcp.html) |
| Alerts | Slack, Microsoft Teams and signed webhook messages when a job fails, misses its deadline, runs too long or has not succeeded lately, and when it recovers; deduplicated across nodes | [Alerts](https://atypical-consulting.github.io/Cronlyn/docs/alerts.html) |
| Security | One permission model for the dashboard, the MCP server and the HTTP API: roles, scopes, API keys, OIDC sign-in, rules per job, four-eyes approvals | [Security](https://atypical-consulting.github.io/Cronlyn/docs/security.html) |
| HTTP API | REST with OpenAPI and ProblemDetails, batch enqueue, a live event stream over Server-Sent Events, dry runs, and a remote client that enqueues with no storage credentials | [HTTP API](https://atypical-consulting.github.io/Cronlyn/docs/api.html) |
| Dashboard | Live activity, logs and progress, retry and cancel, one permission model shared with the MCP server | [Dashboard](https://atypical-consulting.github.io/Cronlyn/docs/dashboard.html) |
| Observability | `ActivitySource` and `Meter` named `Cronlyn`, structured logs, health checks | [Observability](https://atypical-consulting.github.io/Cronlyn/docs/observability.html) |
| Aspire | A "Cronlyn dashboard" link on the AppHost resource, telemetry in the Aspire dashboard | [Aspire](https://atypical-consulting.github.io/Cronlyn/docs/aspire.html) |
| Testing | `FakeTimeProvider` drives cron, delays and DST in tests; `WaitUntilIdleAsync` | [Testing](https://atypical-consulting.github.io/Cronlyn/docs/testing.html) |

Error codes, analyzers, telemetry names and defaults are in the [Reference](https://atypical-consulting.github.io/Cronlyn/docs/reference.html). For coding assistants: [`llms.txt`](https://atypical-consulting.github.io/Cronlyn/llms.txt), and an `AGENTS.md` inside the `Cronlyn` package.

## How it compares

The [comparison page](https://atypical-consulting.github.io/Cronlyn/compare/) sets Cronlyn against Hangfire, Quartz.NET and TickerQ, feature by feature. Every competitor cell links to its source and the page is dated; it also lists where the others are at parity or ahead. Corrections are welcome as issues. [Benchmarks](https://atypical-consulting.github.io/Cronlyn/benchmarks/) name the storage, machine and commit behind each number.

## Try the demo

[`samples/Cronlyn.Demo`](samples/Cronlyn.Demo) runs every feature at once, with the dashboard and the MCP server: SQLite, a scripted LLM, no API key. Pick one:

- **Docker**, nothing else to install: `docker run --rm -p 127.0.0.1:8080:8080 ghcr.io/atypical-consulting/cronlyn-demo`, then open `http://localhost:8080/`. Or build the image from source: `docker build -f samples/Cronlyn.Demo/Dockerfile -t cronlyn-demo .`
- **GitHub Codespaces**: [![Open in GitHub Codespaces](https://github.com/codespaces/badge.svg)](https://codespaces.new/Atypical-Consulting/Cronlyn), then `dotnet run --project samples/Cronlyn.Demo --urls http://localhost:8080`.
- **The .NET 11 SDK**: `dotnet run --project samples/Cronlyn.Demo`.

The container and the codespace sign every visitor in as the demo operator, who can delete jobs: for your own machine only, never on a host others can reach ([details](samples/Cronlyn.Demo/README.md#run-it-in-a-container)). The [tutorial](https://atypical-consulting.github.io/Cronlyn/tutorial/) builds the same kind of app step by step.

## Architecture

Packages, components, storage and trust boundaries: [architecture diagram](https://atypical-consulting.github.io/Cronlyn/architecture/) (source: [`docs/architecture/cronlyn.architecture.json`](docs/architecture/cronlyn.architecture.json)).

## Tech stack

| Part | Built with |
| --- | --- |
| Packages | C# on .NET 10 and .NET 11; a Roslyn source generator and analyzers; [Cronos](https://github.com/HangfireIO/Cronos) for cron expressions |
| Storage | EF Core (PostgreSQL, SQL Server, SQLite, MySQL), StackExchange.Redis |
| Dashboard | Blazor Server, Tailwind CSS and daisyUI through DaisyBlazor |
| AI and MCP | `Microsoft.Extensions.AI`, the official MCP C# SDK |
| Tests | Reqnroll, xUnit v3, Shouldly, bUnit, Testcontainers, Playwright, CsCheck, Stryker.NET |
| Build | [Isotope](https://github.com/Atypical-Consulting/Isotope) ([`build.cs`](build.cs)), GitHub Actions, release-please |

## Contributing

Cronlyn is built BDD first: a behaviour is specified in Gherkin, in [`tests/Cronlyn.Specs/Features`](tests/Cronlyn.Specs/Features), before any code is written for it, and run with [Reqnroll](https://reqnroll.net). The `.feature` files are the specification, then [`docs/`](docs), then the architecture; a change updates all three.

```bash
dotnet run build.cs            # lists the build's targets
dotnet run build.cs -- test    # builds, then runs the tests that need no Docker, as CI does
```

Commits follow [Conventional Commits](https://www.conventionalcommits.org) (`feat(mcp): add dry runs to schedule_job`). Read [CONTRIBUTING.md](CONTRIBUTING.md) before you open a pull request, and [SECURITY.md](SECURITY.md) to report a vulnerability.

## Status

Cronlyn is before 1.0:

- The API can change between 0.x releases without a deprecation period. A breaking change is called out in the changelog (`!` in the commit type).
- Known limits: delivery is at least once, so make jobs idempotent; the dashboard (Blazor Server) is not NativeAOT-compatible, the `Cronlyn` core package is.
- Out of scope: jobs written outside .NET, Python and JavaScript, running scripts sent by an agent, managed hosting, migration tools from other schedulers.

## Roadmap

- **Next:** the [open enhancements](https://github.com/Atypical-Consulting/Cronlyn/issues?q=is%3Aissue%20state%3Aopen%20label%3Aenhancement). To propose one, open an issue with the feature form.
- **Shipped:** the [changelog](CHANGELOG.md), version by version.
- **Not planned:** what [Status](#status) lists as out of scope.

## License

[MIT](LICENSE). Every feature, the dashboard included, is free.

If Cronlyn is useful to you, a star on GitHub helps other .NET developers find it.
