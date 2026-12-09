---
title: Cronlyn compared with Hangfire, Quartz.NET and TickerQ
description: A sourced, dated feature matrix of Cronlyn, Hangfire, Quartz.NET and TickerQ, including where the others are at parity or ahead.
---
# Compared with Hangfire, Quartz.NET and TickerQ

State on **2026-12-05**. Every competitor verdict links to a dated source; Cronlyn cells link to its documentation. Quartz.NET shipped ten minor versions between September and December 2026, so check its docs again before you rely on a Quartz cell. Corrections are welcome as [GitHub issues](https://github.com/Atypical-Consulting/Cronlyn/issues).

<!-- MATRIX -->

<div class="sides">
<section>

## Where Cronlyn differs

- **LLM calls as jobs:** token budget per execution, tokens per minute per key, HTTP 429 handled without consuming retries, a daily cost limit per queue, and the stored output reused on retry so a call is never billed twice. We found no equivalent in the other three's documentation.
- **A durable audit log of every change**, with the actor's identity, whether it came from code, the dashboard or an agent. Quartz.NET's dashboard keeps the last 250 of its own actions in memory; Hangfire needs a community package that records only its own actions; TickerQ documents none.
- **An MCP server with permissions, dry runs and human approval** of destructive calls. Quartz.NET ships one too, with a cap on changes per minute like Cronlyn's; Hangfire has a community package; TickerQ has none, its dashboard assistant asks a human to confirm each change instead.
- **Tags on every job**, found from code, the dashboard, the HTTP API and agents ("the job for order 981"). Hangfire needs a community package with no search from code; Quartz.NET has one group per job; TickerQ has none.
- **Alerts in the box**: Slack, Microsoft Teams and signed webhooks, when a job fails, runs too long, misses its deadline or has not succeeded lately, with one message when it starts and one when it recovers. TickerQ has alerts too, in its `TickerQ.Integrations` package; Hangfire and Quartz.NET have none built in.
- **Calendars that postpone**: an occurrence, a one-off job or a retry that falls on a holiday or outside business hours can wait for the next allowed time instead of being skipped. Quartz.NET skips; TickerQ moves one-time jobs but skips cron occurrences; Hangfire has no calendars.
- **Redis as a full job store**, which Hangfire (Cluster, Sentinel and TLS in a paid package) and TickerQ also offer; Quartz.NET's official Redis package is a lock only.
- **Python and Node.js scripts as jobs**, one process per execution with `uv run --script` or `node`, so a pandas report or a script that calls an npm SDK gets retries, timeouts, calendars and alerts like any job. TickerQ has Python and Node.js worker SDKs instead; Hangfire and Quartz.NET run .NET code (Hangfire has a community extension for PowerShell scripts).
- **MIT, everything free**, including the per-key concurrency limits that Hangfire sells in a paid package. TickerQ's dashboard is free only under its Community licence.

</section>
<section>

## Where the others are at parity or ahead

- **Quartz.NET 4.x** matches Cronlyn on dashboard search, per-job health (`RequireSuccessWithin`), scheduling inside your EF Core transaction, a Roslyn analyzer, NativeAOT, built-in OpenTelemetry, cluster-wide concurrency limits, run reports with a summary and metrics (`JobRunReport`), waiting for a job (`TriggerJobAndWait`) and an HTTP API with a remote client. It also has the scheduling Cronlyn added in 0.2.0: several triggers per job, intervals measured from the end of a run, start and end dates with a repeat count, `L`, `W`, `#` and `H` in cron, the four overlap policies, and six calendar kinds. Cronlyn's calendars add holiday providers and postponing to the next allowed time, where Quartz.NET skips.
- **Hangfire** has paid Redis Cluster, Sentinel and TLS support, paid batches, paid rate limiting for any job, and a free bulk requeue of failed jobs in its dashboard. It adds recurring jobs at runtime, one per id, and reads `L`, `W` and `#` in cron. Its free job filters run before a job is created and on every state change, as Cronlyn's enqueue filters and events do, and it runs on .NET Framework, where Cronlyn needs .NET 10 or 11.
- **TickerQ** has per-job "promises", business calendars (weekdays, time windows, yearly dates, a holiday provider), cron schedules added at runtime, MongoDB storage (Cronlyn has none), fan-out and fan-in (`ThenMany`), daily success deadlines, alerts to Slack, Teams and webhooks, waiting for a job (`WaitForCompletionAsync`), Native AOT, packages for .NET 8 and 9, an AI assistant in its dashboard, and worker SDKs for Python and Node.js: a worker process you run registers its functions over gRPC, where Cronlyn starts one script process per execution.

</section>
</div>

## Outside .NET, for reference

These run as separate services rather than inside your .NET app, so they are not direct alternatives. They set the bar for some features.

- **Temporal** schedules support backfill, overlap policies and jitter{{src:temporal-schedules}}. Cronlyn has backfill and overlap policies, not jitter on schedules.
- **Inngest** replays failed runs in bulk{{src:inngest-replay}}, as Cronlyn's **Retry all** does.

## Performance

Enqueue throughput and start latency, measured against Hangfire, Quartz.NET and TickerQ on the same machine, are on the [benchmarks](../benchmarks/index.html) page.

## Sources

<!-- SOURCES -->
