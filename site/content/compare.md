---
title: Cronlyn compared with Hangfire, Quartz.NET and TickerQ
description: A sourced, dated feature matrix of Cronlyn, Hangfire, Quartz.NET and TickerQ, including where the others are at parity or ahead.
---
# Compared with Hangfire, Quartz.NET and TickerQ

State on **2026-12-04**. Every competitor verdict links to a dated source; Cronlyn cells link to its documentation. Quartz.NET shipped ten minor versions between September and December 2026, so check its docs again before you rely on a Quartz cell. Corrections are welcome as [GitHub issues](https://github.com/Atypical-Consulting/Cronlyn/issues).

<!-- MATRIX -->

<div class="sides">
<section>

## Where Cronlyn differs

- **LLM calls as jobs:** token budget per execution, tokens per minute per key, HTTP 429 handled without consuming retries, a daily cost limit per queue, and the stored output reused on retry so a call is never billed twice. We found no equivalent in the other three's documentation.
- **Redis as a full job store** and **EF Core that enqueues inside your application's transaction**, which Hangfire (Redis, paid) and TickerQ (both) also offer, but Quartz.NET does not, as far as we found.
- **MIT, everything free**, including per-key concurrency limits that Hangfire sells in a paid package.

</section>
<section>

## Where the others are at parity or ahead

- **Quartz.NET 4.x** ships, free, an MCP server with a cap on agent changes per minute; Cronlyn has no such cap. Its dashboard search and per-job health (`RequireSuccessWithin`) match what Cronlyn now ships.
- **Hangfire** has paid Redis Cluster, Sentinel and TLS support, batches, and rate limiting per time window for any job. Cronlyn's batches (fan-out/fan-in) are v2, and its rate limits cover LLM jobs only.
- **TickerQ** has per-job "promises", business calendars, EF Core, MongoDB and Redis storage with transactional scheduling, and a dashboard with an optional AI assistant. Cronlyn has no business calendars.

</section>
</div>

## Outside .NET, for reference

These run as separate services rather than inside your .NET app, so they are not direct alternatives. They set expectations for features Cronlyn does not have yet.

- **Temporal** schedules support backfill, overlap policies and jitter{{src:temporal-schedules}}.
- **Inngest** replays failed runs in bulk{{src:inngest-replay}}.

## Sources

<!-- SOURCES -->
