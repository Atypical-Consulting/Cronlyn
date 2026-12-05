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
- **Redis as a full job store**, which Hangfire (Cluster, Sentinel and TLS in a paid package) and TickerQ also offer; Quartz.NET's official Redis package is a lock only.
- **MIT, everything free**, including the per-key concurrency limits that Hangfire sells in a paid package. TickerQ's dashboard is free only under its Community licence.

</section>
<section>

## Where the others are at parity or ahead

- **Quartz.NET 4.x** matches Cronlyn on dashboard search, per-job health (`RequireSuccessWithin`), scheduling inside your EF Core transaction, a Roslyn analyzer, NativeAOT, built-in OpenTelemetry and cluster-wide concurrency limits. Its calendars go further: six kinds (holiday, annual, cron, daily, weekly, monthly), where Cronlyn has holiday dates only.
- **Hangfire** has paid Redis Cluster, Sentinel and TLS support, paid batches, paid rate limiting for any job, and a free bulk requeue of failed jobs in its dashboard.
- **TickerQ** has per-job "promises", business calendars, MongoDB storage (Cronlyn has none), fan-out and fan-in (`ThenMany`), daily success deadlines, Native AOT, and an AI assistant in its dashboard.

</section>
</div>

## Outside .NET, for reference

These run as separate services rather than inside your .NET app, so they are not direct alternatives. They set the bar for some features.

- **Temporal** schedules support backfill, overlap policies and jitter{{src:temporal-schedules}}. Cronlyn has backfill and overlap policies, not jitter on schedules.
- **Inngest** replays failed runs in bulk{{src:inngest-replay}}, as Cronlyn's **Retry all** does.

## Sources

<!-- SOURCES -->
