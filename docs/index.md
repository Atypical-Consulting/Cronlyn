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

| Page | Covers |
| --- | --- |
| [Getting started](getting-started.md) | Install, first job, first recurring job, dashboard |
| [Jobs](jobs.md) | Defining jobs, payloads, results, DI, payload versioning, NativeAOT |
| [Scheduling](scheduling.md) | Enqueue, delay, cron, time zones and DST, misfires, holidays, backfill, runtime changes, natural language |
| [Execution and reliability](execution.md) | Job states, retries, dead letter, idempotency and debounce, timeouts, cancellation, concurrency and rate limits, queues, why a job did not run, middleware |
| [Chaining and workflows](workflows.md) | Continuations, compensation, fan-out/fan-in, durable workflows |
| [Storage and clustering](storage-and-clustering.md) | Providers, migrations, transactions, retention, multi-node, roles, client mode |
| [Observability](observability.md) | Traces, metrics, logs, health checks |
| [Aspire](aspire.md) | Dashboard link in the AppHost, Cronlyn telemetry in the Aspire dashboard |
| [Dashboard](dashboard.md) | Mapping, authorization, live activity, logs and progress |
| [Security](security.md) | One permission model for the dashboard and the MCP server: roles, scopes, claims, API keys, OIDC sign-in, rules per job |
| [LLM jobs](llm-jobs.md) | `LlmJob`, budgets, rate limits, costs, fallback, jobs as LLM tools |
| [MCP server](mcp.md) | Tools, permissions, dry runs, failure diagnosis, secret redaction |
| [Testing](testing.md) | Fake clock, in-memory storage |
| [Reference](reference.md) | Error codes, analyzers, metrics, defaults, docs for coding assistants, project and item templates |

## Packages

| Package | Contains | Version |
| --- | --- | --- |
| `Cronlyn` | Core scheduler, source generator, Roslyn analyzers, rule-based natural-language schedules, OpenTelemetry instrumentation, health checks | v1 |
| `Cronlyn.EntityFrameworkCore` | Storage in your DbContext: PostgreSQL, SQL Server, SQLite, MySQL | v1 |
| `Cronlyn.Redis` | Storage in Redis: one server, Sentinel or Cluster, TLS | v1 |
| `Cronlyn.Dashboard` | Real-time Blazor dashboard | v1 |
| `Cronlyn.AI` | LLM jobs, LLM fallback for natural-language schedules and failure diagnosis | v1 |
| `Cronlyn.Mcp` | MCP server for agents | v1 |
| `Cronlyn.Workflows` | Durable workflows, human approval, external events | v2 |
| `Cronlyn.Aspire.Hosting` | Aspire AppHost integration: a link to the Cronlyn dashboard | v1 |
| `Cronlyn.Templates` | `dotnet new cronlyn-worker`, `cronlyn-job` and `cronlyn-llm-job` templates | v1 |

In-memory storage ships in `Cronlyn` for tests and single-process apps.

## Roadmap

v1 is the job scheduler, with LLM jobs, the MCP server and the `dotnet new` templates. v2 adds:

- fan-out/fan-in (`Cronlyn`),
- durable workflows with human approval and external events (`Cronlyn.Workflows`),
- human approval for destructive MCP actions (`Cronlyn.Mcp`),
- batch LLM processing through provider batch APIs (`Cronlyn.AI`).

Pages describe v2 behaviour in sections marked **v2**. The APIs of fan-out/fan-in, durable workflows and MCP approvals are designed ([Chaining and workflows](workflows.md), [MCP server](mcp.md#human-approval-for-destructive-actions-v2)); the others are not designed yet.

## Out of scope

- Orchestrating containers or jobs written outside .NET.
- Running arbitrary scripts sent by an agent.
- Managed hosting. A Cronlyn Cloud would be a separate project.
- Migration tools from TickerQ or Hangfire.

## Technical decisions

- **Target framework:** .NET 11 only.
- **Dashboard:** Blazor Server, styled with the brand's design tokens (`brand/tokens.css`) and its self-hosted fonts, without a component library.
- **License:** MIT.

## How this documentation relates to the specs

The executable specs in `tests/Cronlyn.Specs/Features` are the source of truth. When this documentation and a `.feature` file disagree, the `.feature` file wins and the page gets fixed. The architecture diagram, [`architecture/cronlyn.html`](architecture/cronlyn.html), is rendered from `architecture/cronlyn.architecture.json` and follows these pages.
