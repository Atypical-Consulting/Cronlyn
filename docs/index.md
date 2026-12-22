# Cronlyn

Cronlyn is an open-source job scheduler for .NET. It does what TickerQ, Hangfire and Quartz.NET do, with two differences:

- **LLM calls are first-class jobs**, with token budgets, rate limits, cost limits and no double billing after a crash.
- **AI agents can operate it**, through a built-in MCP server with permissions, dry runs and an audit log.

Cronlyn is MIT-licensed. Every feature, the dashboard included, is free.

## What "modern" means here

- **No reflection to find jobs.** Jobs are registered by a source generator. The `Cronlyn` package is compatible with NativeAOT and trimming.
- **No extra server.** Jobs live in the database your application already uses (through EF Core), or in Redis.
- **Observability built in.** Traces, metrics, structured logs and health checks with no extra package, ready for OpenTelemetry.
- **A real-time dashboard** ships with the open-source package.

## What "AI-first" means here

1. **Reliable LLM jobs** through `Microsoft.Extensions.AI` (`IChatClient`): typed structured output, token budgets, HTTP 429 handling, cost limits, model fallback. See [LLM jobs](llm-jobs.md).
2. **Operable by agents** through an MCP server: list, schedule, retry, diagnose, with permissions and dry runs. See [MCP server](mcp.md).
3. **Readable by coding assistants**: [`llms.txt`](llms.txt), an `AGENTS.md` inside the NuGet package, Roslyn analyzers with code fixes, and errors that carry a stable code and a fix. See [Reference](reference.md).

## Documentation

### Start

| Page | Covers |
| --- | --- |
| [Getting started](getting-started.md) | Install, first job, first recurring job, dashboard |
| [Guides by task](guides.md) | From what you want to do to the section that shows how |
| [Coming from Hangfire](from-hangfire.md) | Hangfire's concepts in Cronlyn, code side by side, behaviour differences, switching over |
| [Coming from Quartz.NET](from-quartz.md) | Quartz.NET's jobs, triggers and calendars in Cronlyn, code side by side, switching over |
| [Coming from TickerQ](from-tickerq.md) | TickerQ's functions, time and cron tickers in Cronlyn, code side by side, switching over |

### Build jobs

| Page | Covers |
| --- | --- |
| [Jobs](jobs.md) | Defining jobs, delegate jobs, payloads, results, DI, tags, run reports, payload versioning, NativeAOT |
| [Scheduling](scheduling.md) | Enqueue, delay, cron and intervals, several recurring jobs per job, time zones and DST, misfires, overlaps, calendars, backfill, runtime changes, configuration, natural language |
| [Execution and reliability](execution.md) | Job states, retries, dead letter, idempotency and debounce, timeouts, cancellation, concurrency and rate limits, queues, why a job did not run, middleware, enqueue filters, job events |
| [Chaining and workflows](workflows.md) | Continuations, compensation, fan-out/fan-in, durable workflows |
| [Python jobs](python-jobs.md) | Python scripts as jobs: uv and PEP 723 dependencies, payload on standard input, output in the logs, exit code, run report, stopping |
| [Node.js jobs](node-jobs.md) | Node.js scripts as jobs: the `node` command, `node_modules` installed at deploy, TypeScript, errors and exit codes |
| [Testing](testing.md) | Fake clock, in-memory storage |

### Run in production

| Page | Covers |
| --- | --- |
| [Storage and clustering](storage-and-clustering.md) | Providers, migrations, transactions, retention, multi-node, roles, client mode |
| [Dashboard](dashboard.md) | Mapping, authorization, live activity, logs and progress |
| [Security](security.md) | One permission model for the dashboard, the MCP server and the HTTP API: roles, scopes, claims, API keys, OIDC sign-in, rules per job, exposed job types, approvals |
| [Observability](observability.md) | Traces, metrics, scheduling lag, storage spans, logs, health checks |
| [Alerts](alerts.md) | Slack, Teams and webhook messages when a job fails, misses its deadline or runs too long, and when it recovers |
| [Integrations](integrations.md) | Triggering a job from a signed webhook (Standard Webhooks, HMAC, API keys, your own rule) once per delivery; polling a source with a durable cursor, one job per new item; one job per file that lands in a folder; sending a job's result to another system's HTTP endpoint: named `HttpClient`, idempotency key, retries and `Retry-After`, Standard Webhooks signatures, replay |
| [Aspire](aspire.md) | Dashboard link in the AppHost, Cronlyn telemetry in the Aspire dashboard |
| [Production checklist](production.md) | The storage, node, job, security and monitoring settings to review before going live |
| [Troubleshooting](troubleshooting.md) | A job that does not run, runs twice or stays running, build and startup errors, refused calls, missing alerts |

### AI and APIs

| Page | Covers |
| --- | --- |
| [LLM jobs](llm-jobs.md) | `LlmJob`, budgets, rate limits, costs, fallback, jobs as LLM tools |
| [MCP server](mcp.md) | Tools, permissions, dry runs, approvals, health, failure diagnosis, secret redaction |
| [HTTP API](api.md) | REST routes, OpenAPI, ProblemDetails errors, the remote client for client-mode apps |

### Reference

| Page | Covers |
| --- | --- |
| [Upgrading](upgrading.md) | What to change from one version to the next, starting with 0.1 to 0.2 |
| [Reference](reference.md) | Error codes, analyzers, metrics, defaults, docs for coding assistants, project and item templates |

## Packages

| Package | Contains |
| --- | --- |
| `Cronlyn` | Core scheduler, source generator, Roslyn analyzers, rule-based natural-language schedules, OpenTelemetry instrumentation, health checks, alerts to Slack, Teams and webhooks, result delivery to HTTP endpoints |
| `Cronlyn.EntityFrameworkCore` | Storage in your DbContext: PostgreSQL, SQL Server, SQLite, MySQL |
| `Cronlyn.Redis` | Storage in Redis: one server, Sentinel or Cluster, TLS |
| `Cronlyn.Dashboard` | Real-time Blazor dashboard |
| `Cronlyn.AI` | LLM jobs, LLM fallback for natural-language schedules and failure diagnosis |
| `Cronlyn.Api` | HTTP API (REST, OpenAPI) and the API key scheme |
| `Cronlyn.Mcp` | MCP server for agents |
| `Cronlyn.Workflows` | Durable workflows, human approval, external events |
| `Cronlyn.Scripts` | Python and Node.js scripts as jobs, one supervised process per execution |
| `Cronlyn.Aspire.Hosting` | Aspire AppHost integration: a link to the Cronlyn dashboard |
| `Cronlyn.Templates` | `dotnet new cronlyn-worker`, `cronlyn-job` and `cronlyn-llm-job` templates |

In-memory storage ships in `Cronlyn` for tests and single-process apps.

## Out of scope

- Orchestrating containers, or jobs written in languages other than .NET, Python and JavaScript ([Python jobs](python-jobs.md) and [Node.js jobs](node-jobs.md) run scripts fixed in code).
- Running arbitrary scripts sent by an agent.
- Managed hosting. A Cronlyn Cloud would be a separate project.
- Migration tools from TickerQ or Hangfire.

## Technical decisions

- **Target frameworks:** .NET 10 (the LTS release) and .NET 11. Every package ships for both, with the same API and behaviour; on .NET 10 it depends on EF Core 10, ASP.NET Core 10 and Microsoft.Extensions 10, on .NET 11 on their 11 versions. An app builds with the .NET 10 SDK or the .NET 11 SDK. NativeAOT and trimming are verified on both.
- **Dashboard:** Blazor Server, styled with the brand's design tokens (`brand/tokens.css`) and its self-hosted fonts, without a component library.
- **License:** MIT.

## How this documentation relates to the specs

The executable specs in `tests/Cronlyn.Specs/Features` are the source of truth. When this documentation and a `.feature` file disagree, the `.feature` file wins and the page gets fixed. The architecture diagram, [`architecture/cronlyn.html`](architecture/cronlyn.html), is rendered from `architecture/cronlyn.architecture.json` and follows these pages.
