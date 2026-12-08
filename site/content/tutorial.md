---
title: Tutorial
description: Build a Cronlyn app step by step: dotnet new cronlyn-worker, a recurring job, retries, an LLM job with a token budget, the dashboard and an MCP client.
---
# Tutorial: from an empty folder to an agent-operated scheduler

You will build `Acme.Jobs`, a small ASP.NET Core app on .NET 11 (add `-f net10.0` to `dotnet new cronlyn-worker` for .NET 10) with:

1. a recurring job,
2. a job that fails, backs off and dead-letters,
3. an LLM job with a token budget and a cost limit,
4. the dashboard, protected by Cronlyn's permissions,
5. an MCP client that can read every job and schedule one.

About 30 minutes. Every Cronlyn call below comes from the [documentation](docs/index.md); follow the links for the details.

<div class="callout"><p>Every feature of this tutorial also runs, ready to try, in <a href="https://github.com/Atypical-Consulting/Cronlyn/tree/main/samples/Cronlyn.Demo"><code>samples/Cronlyn.Demo</code></a>.</p></div>

## 1. Create the project

```bash
dotnet new install Cronlyn.Templates
dotnet new cronlyn-worker -n Acme.Jobs
cd Acme.Jobs
dotnet run
```

The template gives you SQLite storage, a sample recurring job, the dashboard and the MCP server, with the Cronlyn packages at the version of the template package. Open `http://localhost:5000/cronlyn`: the `heartbeat` job runs every minute. Until you configure security, the dashboard only answers requests from the local machine.

Options change the setup: `--storage postgres` (or `sqlserver`, `mysql`, `redis`, `inmemory`), `--no-dashboard`, `--no-mcp`, `--ai` for an LLM job ([all options](docs/reference.md#project-and-item-templates)). This tutorial keeps the defaults.

The job is a class with the `[CronlynJob]` attribute ([Jobs](docs/jobs.md)):

```csharp
[CronlynJob("heartbeat")]
public sealed class Heartbeat(ILogger<Heartbeat> logger) : IJob
{
    public Task ExecuteAsync(JobContext context, CancellationToken cancellationToken)
    {
        logger.LogInformation("Heartbeat, attempt {Attempt}", context.Attempt);
        return Task.CompletedTask;
    }
}
```

At compile time the source generator writes `AddHeartbeatJob()`, which `Program.cs` calls.

## 2. Add a recurring job

Create `Jobs/NightlyReport.cs`:

```csharp
using Cronlyn;

namespace Acme.Jobs.Jobs;

[CronlynJob("nightly-report")]
public sealed class NightlyReport(ILogger<NightlyReport> logger) : IJob
{
    public async Task ExecuteAsync(JobContext context, CancellationToken cancellationToken)
    {
        logger.LogInformation("Building the nightly report");
        await context.ReportProgressAsync(40);
        // ... build the report, passing cancellationToken to every async call
    }
}
```

Register it with a schedule in `Program.cs`, inside `AddCronlyn`:

```csharp
cronlyn.AddNightlyReportJob(job => job.RunOn("0 2 * * *", timeZone: "Europe/Brussels"));
```

It runs every night at 02:00 Brussels time, once per occurrence even with several nodes, and daylight saving time is handled ([Scheduling](docs/scheduling.md#time-zones-and-daylight-saving-time)). An invalid expression fails the build with `CRN010`.

To run it now without waiting for 02:00, use **Trigger** on its dashboard page, or `TriggerRecurringAsync("nightly-report")` ([runtime changes](docs/scheduling.md#manage-recurring-jobs-at-runtime)).

[![The Schedules page of the demo: the recurring jobs with their schedule in words, time zone and next run, among them nightly-report at 02:00 in Europe/Brussels.](../docs/images/dashboard-schedules.webp)](../docs/images/dashboard-schedules.webp)

*The Schedules page, captured from the demo app (`samples/Cronlyn.Demo`), whose job names differ from this tutorial's.*

## 3. A job that fails and backs off

Create `Jobs/SyncInvoices.cs`. It calls an API that is down, so every attempt throws:

```csharp
using Cronlyn;

namespace Acme.Jobs.Jobs;

public sealed record SyncInvoicesPayload(string Region);

[CronlynJob("sync-invoices")]
public sealed class SyncInvoices(IHttpClientFactory httpClients) : IJob<SyncInvoicesPayload>
{
    public async Task ExecuteAsync(SyncInvoicesPayload payload, JobContext context, CancellationToken cancellationToken)
    {
        using var http = httpClients.CreateClient();
        using var response = await http.GetAsync($"http://localhost:5999/invoices/{payload.Region}", cancellationToken);
        response.EnsureSuccessStatusCode();
    }
}
```

Register it with an explicit retry policy, and add an endpoint that enqueues it:

```csharp
builder.Services.AddHttpClient();

builder.Services.AddCronlyn(cronlyn =>
{
    // ...
    cronlyn.AddSyncInvoicesJob(job => job.Retry = RetryPolicy
        .Exponential(attempts: 5, initialDelay: TimeSpan.FromSeconds(2), jitter: 0.2)
        .DoNotRetry<ValidationException>());
});

// after builder.Build()
app.MapPost("/invoices/sync/{region}", async (string region, IJobScheduler jobs) =>
{
    JobId jobId = await jobs.EnqueueAsync<SyncInvoices>(new SyncInvoicesPayload(region));
    return Results.Accepted(value: jobId);
});
```

`ValidationException` comes from `System.ComponentModel.DataAnnotations`.

```bash
curl -X POST http://localhost:5000/invoices/sync/eu
```

Watch it in the dashboard: 5 attempts, with delays of about 2, 4, 8 and 16 seconds between them, then `DeadLettered`. Every attempt and its exception stay in storage. Click **Explain** for a summary, the probable cause and suggested fixes, then **Retry** once the API is back: the replay starts a fresh retry budget ([Execution and reliability](docs/execution.md#retries)).

[![The Dead letters page of the demo: the dead-lettered executions by job, among them charge-legacy-gateway, with their state, error code and attempts.](../docs/images/dashboard-dead-letters.webp)](../docs/images/dashboard-dead-letters.webp)

*Dead letters, captured from the demo app, where the failing job is `charge-legacy-gateway`.*

[![The execution sheet of a dead-lettered execution after Explain: the summary, the probable cause and the suggested fixes, above the timeline of its failed attempts.](../docs/images/dashboard-explain.webp)](../docs/images/dashboard-explain.webp)

*The execution sheet after **Explain**, captured from the demo app.*

Delivery is at least once, so make jobs idempotent, for example by using `context.JobId` as a deduplication key in your own writes.

## 4. An LLM job with a budget

```bash
dotnet add package Cronlyn.AI
dotnet add package OllamaSharp
```

Any `IChatClient` from `Microsoft.Extensions.AI` works: OpenAI, Anthropic, Azure, Ollama. This step uses a local model through OllamaSharp, so it costs nothing; the prices below show how cost limits work.

Register the chat client and a model alias, then the job, in `Program.cs`:

```csharp
using OllamaSharp;

IChatClient ollama = new OllamaApiClient(new Uri("http://localhost:11434"), "llama3.2");
builder.Services.AddKeyedChatClient("primary", ollama);

builder.Services.AddCronlyn(cronlyn =>
{
    // ...
    cronlyn.AddAI(ai =>
    {
        ai.AddModel("default", chatClientKey: "primary", model =>
        {
            model.TokensPerMinute = 100_000;
            model.Price = new ModelPrice(InputPerMillionTokens: 2.50m, OutputPerMillionTokens: 10m, Currency: "EUR");
        });

        ai.CostLimit(queue: "ai", perUtcDay: 50m, currency: "EUR");
    });

    cronlyn.AddSummarizeTicketJob(job =>
    {
        job.Queue = "ai";
        job.TokenBudget = 4_000;
    });
});
```

Create `Jobs/SummarizeTicket.cs`. An `LlmJob` builds a prompt and receives typed output:

```csharp
using Cronlyn;
using Microsoft.Extensions.AI;

namespace Acme.Jobs.Jobs;

public sealed record TicketPayload(string TenantId, int TicketId, string Text);
public sealed record TicketSummary(string Title, string Category, string[] ActionItems);

[CronlynJob("summarize-ticket")]
public sealed class SummarizeTicket(ILogger<SummarizeTicket> logger) : LlmJob<TicketPayload, TicketSummary>
{
    protected override IEnumerable<ChatMessage> BuildPrompt(TicketPayload payload) =>
    [
        new(ChatRole.System, "Summarize the support ticket. Use one of: billing, bug, question."),
        new(ChatRole.User, payload.Text),
    ];

    protected override Task HandleOutputAsync(TicketPayload payload, TicketSummary output, CancellationToken cancellationToken)
    {
        logger.LogInformation("Ticket {TicketId}: {Category}, {Title}", payload.TicketId, output.Category, output.Title);
        return Task.CompletedTask;
    }
}
```

Enqueue one from an endpoint:

```csharp
app.MapPost("/tickets", async (TicketPayload ticket, IJobScheduler jobs) =>
{
    JobId jobId = await jobs.EnqueueAsync<SummarizeTicket>(ticket);
    return Results.Accepted(value: jobId);
});
```

```bash
curl -X POST http://localhost:5000/tickets -H "Content-Type: application/json" \
  -d '{"tenantId":"acme","ticketId":982,"text":"I was charged twice for my November invoice."}'
```

What you get ([LLM jobs](docs/llm-jobs.md)):

- The model is asked for JSON matching `TicketSummary`. Invalid JSON is retried up to 2 times within the same execution, with the validation error added to the prompt.
- The execution stops calling the provider once its calls have used 4000 tokens, and the job moves to `DeadLettered` with `CRN-LLM-BUDGET-EXCEEDED`.
- An HTTP 429 reschedules the job after `Retry-After` without counting as a retry.
- The valid output is stored before `HandleOutputAsync` runs. If the handler throws and the job is retried, the stored output is reused and the provider is not called again.
- Each attempt records `llm.input_tokens`, `llm.output_tokens`, `llm.model` and `llm.alias` in its metadata, visible in the dashboard.

[![The LLM usage page of the demo: spend today, calls, tokens, spend per day, spend by model and the table of spend by job with summarize-ticket listed.](../docs/images/dashboard-llm-usage.webp)](../docs/images/dashboard-llm-usage.webp)

*The LLM usage page, captured from the demo app.*

## 5. Protect the dashboard

The dashboard and the MCP server share one permission model, fed by your app's authentication ([Security](docs/security.md)). Map your roles to permissions before you deploy, inside `AddCronlyn`:

```csharp
cronlyn.AddSecurity(s =>
{
    s.MapRole("CronlynAdmin", CronlynPermissions.All);
    s.MapRole("CronlynViewer", CronlynPermissions.JobsRead | CronlynPermissions.AuditRead);
    s.MapRole("CronlynOperator", CronlynPermissions.JobsRead | CronlynPermissions.JobsWrite);
});
```

Admins see and change everything; viewers read history, logs, failure explanations and the audit log; everyone else is denied. Behind a reverse proxy on the same machine every request looks local, which is why configuring security matters.

## 6. Connect an MCP client

The template already maps the MCP server at `/cronlyn/mcp` and exposes `heartbeat`, read-only. Add `ExposeJobs` to the `AddSecurity` block of step 5 so agents can also schedule `sync-invoices`; the `CronlynOperator` role mapped there gives them the write permission:

```csharp
cronlyn.AddSecurity(s =>
{
    // ... the MapRole lines of step 5
    s.ExposeJobs("heartbeat", "sync-invoices");
});
```

The endpoint always requires an authenticated caller ([MCP server](docs/mcp.md#authentication)). For local development, replace the template's bearer-token scheme with JWT bearer and let the .NET tooling issue a token:

```bash
dotnet add package Microsoft.AspNetCore.Authentication.JwtBearer
dotnet user-jwts create --role CronlynOperator
```

```csharp
// replaces AddAuthentication().AddBearerToken() from the template
builder.Services.AddAuthentication().AddJwtBearer();
```

`dotnet user-jwts` prints a token and configures the development issuer in `appsettings.Development.json`. Add the server to your MCP client with that token. With Claude Code, for example:

```bash
claude mcp add --transport http cronlyn http://localhost:5000/cronlyn/mcp \
  --header "Authorization: Bearer <token>"
```

Then ask your agent things like:

- "List the jobs that failed today." It calls `list_jobs` (`jobs:read`, which every authenticated caller has).
- "Why did sync-invoices fail?" It calls `explain_failure`, built from the attempts and logs, with secrets redacted.
- "Schedule sync-invoices for region eu every day at 06:00, dry run first." With `dryRun: true`, `schedule_job` changes nothing and returns the next 5 occurrences.
- "Delete the heartbeat job." Refused with `CRN-FORBIDDEN`: this caller has no `jobs:delete`.

Every call that changes something is in the audit log, with the caller's identity, visible in the dashboard.

## Next steps

- [Testing](docs/testing.md): drive schedules with a fake clock instead of waiting.
- [Storage and clustering](docs/storage-and-clustering.md): move from SQLite to PostgreSQL, SQL Server, MySQL or Redis, and enqueue inside your own transaction.
- [Observability](docs/observability.md): traces, metrics and health checks for OpenTelemetry.
- The finished app: [`samples/Cronlyn.Demo`](https://github.com/Atypical-Consulting/Cronlyn/tree/main/samples/Cronlyn.Demo) (coming soon).
