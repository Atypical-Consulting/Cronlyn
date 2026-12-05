# Cronlyn demo

One command starts an app that uses every Cronlyn feature and keeps the dashboard busy with real activity: SQLite storage, a scripted LLM (no API key), no Docker.

```bash
dotnet run --project samples/Cronlyn.Demo
```

No .NET SDK? Run it [in a container](#run-it-in-a-container) or [in GitHub Codespaces](#github-codespaces).

The browser opens `http://localhost:5080/`, the demo's home page. It shows:

- the executions in storage per state, each linked to the latest execution in that state;
- four things to try: approve the pending workflow step, enqueue a job that fails and press **Explain**, send the external event a waiting workflow expects, and connect an MCP client with a command you can copy;
- every demo, grouped by feature, with its jobs' latest executions as state glyphs (each opens that execution in the dashboard at `/cronlyn`), a tally per state and the time of the last run.

The page reads everything from Cronlyn's storage and refreshes itself every 5 seconds. It follows the system's light or dark theme, uses the brand's tokens (`brand/tokens.css`, embedded at build time) and self-hosts its fonts (SIL Open Font License, in `wwwroot/fonts/`) so it works offline. The console prints the URLs and the MCP token.

Every job, state, attempt, log line and metric you see is produced by Cronlyn. The only simulated parts are named as such: the scripted model that stands in for an LLM, and the provider failures it can play (HTTP 429, HTTP 503, an answer that is not JSON).

## Run it in a container

The image is published to GitHub Container Registry with every release, for `linux/amd64` and `linux/arm64`:

```bash
docker run --rm -p 127.0.0.1:8080:8080 ghcr.io/atypical-consulting/cronlyn-demo
```

Open `http://localhost:8080/` (MCP clients: `http://localhost:8080/cronlyn/mcp`, same token). Or build it from this repository (the build context is the repository root):

```bash
docker build -f samples/Cronlyn.Demo/Dockerfile -t cronlyn-demo .
docker run --rm -p 127.0.0.1:8080:8080 cronlyn-demo
```

The image runs as a non-root user on the chiseled ASP.NET Core runtime (no shell), listens on port 8080 and keeps SQLite in `/tmp`: every run starts from scratch. It has no `HEALTHCHECK` (no tool to run one); probe `GET /health`, which answers `Healthy`. Every setting below works as an environment variable: `docker run --rm -p 127.0.0.1:8080:8080 -e Demo__ActivityPerMinute=60 cronlyn-demo`.

On PostgreSQL instead of SQLite, with Docker Compose:

```bash
docker compose -f samples/Cronlyn.Demo/compose.yaml up --build
```

**For your own machine only.** Through Docker's port publishing no request comes from loopback, so the demo's dev-only shortcuts ([the local operator](#approve-from-the-dashboard), the approver sign-in and [the MCP token](#connect-an-mcp-client)) would refuse every visitor. The image turns them on for any address with `Demo__TrustNonLocalVisitors=true`, and the demo logs a warning at startup: anyone who can reach the port can retry, trigger and delete jobs, and call the MCP tools. That is why the commands above publish the port on `127.0.0.1` only. Never run this image on a host others can reach. `-e Demo__TrustNonLocalVisitors=false` brings back the default: HTTP 401 for every visitor.

### GitHub Codespaces

[![Open in GitHub Codespaces](https://github.com/codespaces/badge.svg)](https://codespaces.new/Atypical-Consulting/Cronlyn)

The dev container (`.devcontainer/devcontainer.json`) has the .NET 11 SDK and Node.js, and forwards port 8080 as "Cronlyn demo". In the codespace's terminal:

```bash
dotnet run --project samples/Cronlyn.Demo --urls http://localhost:8080
```

It sets `Demo__TrustNonLocalVisitors=true` too, since forwarded requests may not come from loopback. Codespaces forwards ports privately, to your GitHub account only: leave the port private.

## What each demo shows

One file per demo in [`Demos/`](Demos/), each starting with a comment that says what it shows and where to look.

| Demo | File | What happens | Where to look |
| --- | --- | --- | --- |
| Typed jobs and DI scopes | `TypedJobs.cs` | `send-welcome-email` (an `IJob<TPayload>`) is enqueued; each execution gets its own instance of a scoped service | The execution logs: "scoped service instance #n" |
| Delayed jobs | `DelayedJobs.cs` | `ScheduleAsync(payload, 30 s)` | A `Scheduled` row that turns `Succeeded` 30 s later |
| Recurring jobs: cron, intervals, calendars | `CronJobs.cs` | `heartbeat` every 10 s (6-field cron) and `nightly-report` at 02:00, both in `Europe/Brussels`; `sync-tenant` with three recurring jobs: `sync-tenant` (cron, skips the `be-holidays` calendar) and `sync-tenant-us` (every 45 s) declared in code, `sync-tenant-42` (every minute, postponed by `outside-business-hours`) added at runtime with `AddOrUpdateRecurringAsync` | Recurring jobs table; on each job page, its recurring jobs with Trigger, Pause, Resume, Change schedule, and Remove for `sync-tenant-42` |
| Natural-language schedules | `NaturalLanguage.cs` | At startup, `IScheduleParser` parses three phrases: one by the local rules (applied to `weekday-digest`), one through the model fallback, one ambiguous (`CRN-SCHED-AMBIGUOUS`) | The home page |
| Retries, dead letter and replay | `Retries.cs` | `sync-invoices` succeeds on attempt 3; `import-bank-statement` is dead-lettered after 3 attempts, then replayed with `RetryAsync` on the next round (attempt 4 succeeds) | The Attempts table of an execution |
| Exceptions that are not retried | `DoNotRetry.cs` | `DoNotRetry<ValidationException>()`: an invalid order is dead-lettered after one attempt | `validate-order` |
| Idempotency keys | `Idempotency.cs` | The same `charge-order` enqueued twice with one key returns the same job id | The home page (both ids) |
| Timeouts | `Timeouts.cs` | `generate-pdf`, timeout 2 s: attempt 1 takes 5 s (`TimedOut`), attempt 2 succeeds | The Attempts table |
| Progress and cancellation | `Cancellation.cs` | `export-customers` reports progress for 2 minutes; each round cancels the previous one with `CancelAsync` | A running export's page (live progress and logs) |
| Concurrency limits | `Concurrency.cs` | `render-thumbnail` with `MaxConcurrency = 2`; `sync-customer` limited to 1 per customer | Running vs Enqueued right after a round |
| Queues and priority | `Priority.cs` | 12 `reindex-archive` jobs in `bulk`, then `page-on-call` in `critical`, which starts first | Started times |
| Time-to-live | `TimeToLive.cs` | 4 one-time passwords with a 3 s TTL, sent one at a time: the late ones end `Expired` | `send-otp` |
| Overlapping runs | `Overlap.cs` | `warehouse-sync` every 15 s, takes 20 s: the overlapping occurrence is `Skipped` | `warehouse-sync` |
| Misfire policies | `Misfire.cs` | `ledger-catch-up` (`RunAll`) and `metrics-snapshot` (`Skip`) run every minute. Stop the demo for 3+ minutes and restart it: one catch-up run per missed minute for the first, none for the second | Both jobs after a restart |
| Middleware | `Middleware.cs` | `TenantMiddleware` puts the tenant and a correlation id in a scoped service and the log scope; the suspended tenant is `Skipped` | `tenant-report` |
| Payload versioning | `PayloadVersioning.cs` | `PayloadVersion = 2` with a 1 → 2 migration; a version-1 payload left by an "older deployment" runs with `locale = "en"` | The logs of `send-newsletter` |
| Chaining and compensation | `Chaining.cs` | `import-catalog` → `rebuild-search-index`; `reserve-stock` → `charge-card`, compensated by `release-stock` when the card is declined | `rebuild-search-index`, `release-stock` |
| Fan-out and fan-in | `FanOut.cs` | 5 `process-batch` branches, then `merge-results` once with the 5 outputs | The logs of `merge-results` |
| Durable workflows | `Workflows.cs` | `publish-article` waits for a human approval; `fulfill-order` waits for the `payment-confirmed` event | Approvals; `POST /demo/orders/{id}/payment` |
| LLM jobs | `LlmJobs.cs` | `summarize-ticket` (`LlmJob<TicketPayload, TicketSummary>`): structured output, token usage in the attempt metadata, an invalid first answer fixed in the same execution, and a stored output reused after a failure (no second provider call) | An execution's Result and attempt metadata |
| LLM rate limits | `LlmRateLimits.cs` | `classify-feedback`: 1000 tokens per minute per tenant, and a simulated HTTP 429 | `Throttled` attempts |
| LLM budgets and cost limit | `LlmBudgets.cs` | `CRN-LLM-BUDGET-EXCEEDED`, `CRN-LLM-INVALID-OUTPUT`, and a daily cost limit of 0.001 EUR on the `ai-capped` queue (its jobs then wait for 00:00 UTC) | Error codes; `draft-marketing-copy`; the `CostLimitReached` warning in the console |
| LLM model fallback | `LlmFallback.cs` | `translate-release-notes` on a provider that is always down: attempt 4 runs on the fallback model | `llm.fallback` in the attempt metadata |
| Jobs as tools for an LLM | `LlmTools.cs` | `ask-assistant` gives `generate-report` to the model as an `AIFunction`; the model calls it | The logs of `ask-assistant` |
| Failure diagnosis | `FailureDiagnosis.cs` | `charge-legacy-gateway` always times out after logging a password | Its execution page: **Explain** (password shown as `[REDACTED]`) |
| MCP server | `Mcp.cs` | `/cronlyn/mcp`, with write and delete permissions and a human approval for `delete_job` | Your MCP client |
| Traces, metrics, health | `Observability.cs` | OpenTelemetry for the `Cronlyn` source and meter; `GET /health` | The console or your OTLP backend |

The infrastructure lives in [`Infrastructure/`](Infrastructure/): the activity generator, the home page (`HomePage.cs`, with its styles and script in [`wwwroot/`](wwwroot/)), the scripted model and the dev-only authentication. `Program.cs` groups the demos into the feature areas the home page shows.

## Approve from the dashboard

The demo configures `cronlyn.Security` (`DemoAuth.Permissions`): the role `operator` gets `jobs:read`, `jobs:write` and `audit:read`, `admin` gets `jobs:delete`, and `CronlynApprover` gets `approvals:decide`. With security configured, the dashboard no longer trusts local requests by itself, so the demo signs a request from the local machine in as **`demo-operator`** (roles `operator` and `admin`): you open `/cronlyn` without signing in and can retry, cancel, trigger or delete jobs, and the audit log names `demo-operator`. This shortcut is dev-only; remote requests get HTTP 401 (unless `Demo:TrustNonLocalVisitors` is on, see [Run it in a container](#run-it-in-a-container)).

Deciding an approval needs `approvals:decide`: on the home page, under **Try it yourself**, press **Sign in as the demo approver** (a dev-only cookie sign-in, accepted from the local machine only): it opens the pending request in the dashboard, where you approve or reject `publish-article`. The workflow resumes and publishes the article, or tells the author.

## Background activity

At startup every demo runs once. Then a background generator runs one demo at a time, in turn, at `Demo:ActivityPerMinute` (20 by default; `0` turns it off):

```bash
dotnet run --project samples/Cronlyn.Demo -- --Demo:ActivityPerMinute=60
```

Other settings, in `appsettings.json` or as environment variables (`Demo__Workers=4`):

| Setting | Default | Meaning |
| --- | --- | --- |
| `Demo:ActivityPerMinute` | `20` | Demo rounds per minute |
| `Demo:Workers` | `8` | `cronlyn.Node.Workers` |
| `Demo:Mcp:Token` | `cronlyn-demo-token` | The MCP bearer token; empty for a random one per run |
| `Demo:Mcp:Roles` | `operator`, `admin` | The token's roles: `operator` grants `jobs:read` and `jobs:write`, `admin` grants `jobs:delete` |
| `Demo:TrustNonLocalVisitors` | `false` | `true` gives every visitor, not only the local machine, the local operator, the approver sign-in and the MCP token. For [containers](#run-it-in-a-container) on your own machine only |
| `Telemetry:ConsoleMetrics` | `true` | Metrics to the console every 60 s when no OTLP endpoint is set |
| `Telemetry:ConsoleTraces` | `false` | Spans to the console too |

The SQLite database is `cronlyn-demo.db` in the project folder. Delete it to start from scratch.

## Connect an MCP client

The demo token is **for local development only**: it is in `appsettings.json`, it is accepted only from the local machine (or from any address in [a container](#run-it-in-a-container)), and it grants write and delete. Never reuse this authentication in a real app.

### MCP Inspector

```bash
npx @modelcontextprotocol/inspector
```

Choose the transport *Streamable HTTP*, URL `http://localhost:5080/cronlyn/mcp`, and add the header `Authorization: Bearer cronlyn-demo-token`. Try `list_jobs`, `explain_failure` on a dead-lettered `charge-legacy-gateway` job, `schedule_job` with `dryRun: true`, or `delete_job`: it returns an `approvalRequestId` and the request appears in the dashboard's Approvals.

### Claude Code

```bash
claude mcp add --transport http cronlyn-demo http://localhost:5080/cronlyn/mcp --header "Authorization: Bearer cronlyn-demo-token"
```

Then ask, for example, "Why did the last charge-legacy-gateway job fail?" or "Schedule a send-reminder in 10 minutes, dry run first."

Without the token the endpoint answers HTTP 401. Set `Demo:Mcp:Roles` to `["operator"]` to see `CRN-FORBIDDEN` on `delete_job`, or to an empty list to see it on every tool. In a real app, agents sign in with your own scheme or a Cronlyn API key (`s.AddApiKeys(...)`, see [Security](../../docs/security.md)).

## Use a real LLM

By default the `primary` chat client is a scripted model: it answers each schema from the prompt, reports token usage (about 4 characters per token) and cuts its answer at `MaxOutputTokens`, so budgets, rate limits, cost limits and fallback behave as they would with a provider. To use a real model, point the demo at any OpenAI-compatible endpoint, e.g. LM Studio or Ollama, with environment variables or the commented sample in `appsettings.Development.json`:

```bash
# LM Studio on this machine (load qwen2.5-7b-instruct and start its server)
Llm__Endpoint=http://localhost:1234/v1 Llm__Model=qwen2.5-7b-instruct dotnet run --project samples/Cronlyn.Demo

# Ollama on this machine
Llm__Endpoint=http://localhost:11434/v1 Llm__Model=qwen2.5:1.5b dotnet run --project samples/Cronlyn.Demo

# OpenAI
Llm__Endpoint=https://api.openai.com/v1 Llm__Model=gpt-4.1-mini Llm__Key=sk-... dotnet run --project samples/Cronlyn.Demo
```

Pass the key as an environment variable or with `dotnet user-secrets`; never commit it to `appsettings.json`. The demo turns off the SDK's own retries so Cronlyn handles HTTP 429 itself.

With a real model, the markers that trigger simulated failures (`[demo:429:…]`, `[demo:invalid-once]`, `[demo:always-invalid]`) still play their failure and are removed from the prompt before it reaches the provider; the `unstable` alias stays a provider that is always down. Every other call, including the Explain button and the natural-language fallback, goes to your model and costs real tokens: lower `Demo:ActivityPerMinute` if that matters.

## Use PostgreSQL

Set a PostgreSQL connection string and the demo uses it instead of SQLite (tables in the `cronlyn` schema):

```bash
docker run -d --name cronlyn-pg -e POSTGRES_PASSWORD=demo -p 5432:5432 postgres:17
ConnectionStrings__postgres="Host=localhost;Username=postgres;Password=demo;Database=cronlyn_demo" dotnet run --project samples/Cronlyn.Demo
```

## Traces and metrics in a real backend

Set `OTEL_EXPORTER_OTLP_ENDPOINT` and traces and metrics go there over OTLP instead of the console, for example to the .NET Aspire dashboard:

```bash
docker run -d --name aspire -p 18888:18888 -p 4317:18889 mcr.microsoft.com/dotnet/aspire-dashboard
OTEL_EXPORTER_OTLP_ENDPOINT=http://localhost:4317 dotnet run --project samples/Cronlyn.Demo
```

## Screenshots

[`screenshots/`](screenshots/) holds captures of the running demo, taken with headless Chrome: the home page (light, dark, mobile), the dashboard's Overview (its factory floor, the LLM spend of the day and what needs attention), an approval request signed in as the demo approver, and a failure explained by the model.

## Smoke test

`tests/Cronlyn.E2E/DemoTests.cs` (trait `Category=slow`) starts the demo with `dotnet run`, waits for `/cronlyn` and `/health`, and checks the startup round's states through `/demo/status`: a dead-lettered job, a succeeded chain and its compensation, a pending approval, the LLM error codes, the home page and its "Enqueue a failing job" button, and the MCP endpoint's authentication.

```bash
dotnet test --project tests/Cronlyn.E2E -- --filter-class "*DemoTests*"
```

`tests/Cronlyn.Tests/DemoVisitorsTests.cs` (fast) checks `Demo:TrustNonLocalVisitors`: off, only loopback gets the shortcuts; on, any address does. CI builds the container image for both platforms on every pull request.
