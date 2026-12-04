---
title: Cronlyn compared with Hangfire, Quartz.NET and TickerQ
description: A sourced, dated feature comparison of Cronlyn, Hangfire, Quartz.NET and TickerQ, including where the others are at parity or ahead.
---
# Compared with Hangfire, Quartz.NET and TickerQ

State on **2026-12-04**. Quartz.NET data was checked on 2026-12-02; Quartz shipped ten minor versions between September and December 2026, so check its docs again before you rely on a Quartz cell. Every competitor cell links to its source. Cronlyn cells link to its documentation.

<div class="callout"><p><strong>How to read it.</strong> <span class="v v--yes">Yes</span> documented and available. <span class="v v--partial">Partial</span> or paid. <span class="v v--no">No</span> documented as absent. <span class="v v--v2">v2</span> designed, not in v1. <em>Not verified</em>: we found no primary source by the date above. <em>Reported</em>: from our review of 2026-12-04, primary link still to add. Corrections are welcome as GitHub issues.</p></div>

<div class="callout callout--warn"><p><strong>In progress in Cronlyn.</strong> Per-job health checks, dashboard search and filters, and bulk replay are being added. This table shows them as missing until they ship.</p></div>

## Where Cronlyn differs

- **LLM calls as jobs:** token budget per execution, tokens per minute per key, HTTP 429 handled without consuming retries, a daily cost limit per queue, and the stored output reused on retry so a call is never billed twice. We found no equivalent in the other three's documentation.
- **Redis as a full job store** and **EF Core that enqueues inside your application's transaction**, which Hangfire (Redis, paid) and TickerQ (both) also offer, but Quartz.NET does not, as far as we found.
- **MIT, everything free**, including per-key concurrency limits that Hangfire sells in a paid package.

## Where the others are at parity or ahead

- **Quartz.NET 4.x** now ships, free, a dashboard with search, an MCP server with a cap on changes per minute, and per-job health (`RequireSuccessWithin`). Cronlyn has none of the last two yet, and no dashboard search.
- **Hangfire** has paid Redis Cluster, Sentinel and TLS support, batches and time-window rate limiting. Cronlyn's batches (fan-out/fan-in) are v2.
- **TickerQ** has per-job "promises", business calendars, EF Core, MongoDB and Redis storage with transactional scheduling, and a dashboard with an optional AI assistant.

## Feature table

<div class="table"><table class="compare">
<thead><tr><th scope="col">Feature</th><th scope="col">Cronlyn 0.1</th><th scope="col">Hangfire</th><th scope="col">Quartz.NET 4.x</th><th scope="col">TickerQ 5.x</th></tr></thead>
<tbody>
<tr><td>Licence</td>
<td class="us"><span class="v v--yes">MIT</span> every feature free, the dashboard included (<a href="../docs/index.html">overview</a>)</td>
<td>LGPL v3 core (multi-licensed) <sup><a href="#s12">12</a></sup>; paid Pro and Ace packages <sup><a href="#s9">9</a></sup></td>
<td>Apache 2.0 <sup><a href="#s13">13</a></sup></td>
<td>Source-available since 2026-10-13, commercial subscription for 5.x and later <sup><a href="#s5">5</a></sup></td></tr>

<tr><td>LLM calls as jobs: budgets, tokens per minute, 429, cost limit</td>
<td class="us"><span class="v v--yes">Yes</span> (<a href="../docs/llm-jobs.html">LLM jobs</a>)</td>
<td>None found</td><td>None found</td><td>None found; the dashboard has an optional AI assistant <sup><a href="#s4">4</a></sup></td></tr>

<tr><td>MCP server for agents</td>
<td class="us"><span class="v v--yes">Yes</span> permissions, dry runs, audit log, secret redaction; human approval is <span class="v v--v2">v2</span> (<a href="../docs/mcp.html">MCP server</a>)</td>
<td><em>Not verified</em></td>
<td><span class="v v--yes">Yes</span> free, Quartz.Mcp, with a cap on changes per minute <sup><a href="#s3">3</a></sup></td>
<td><em>Not verified</em></td></tr>

<tr><td>Cap on agent changes per minute</td>
<td class="us"><span class="v v--no">No</span></td>
<td><em>Not verified</em></td>
<td><span class="v v--yes">Yes</span> <code>MaxChangesPerMinute</code> <sup><a href="#s3">3</a></sup></td>
<td><em>Not verified</em></td></tr>

<tr><td>Free web dashboard</td>
<td class="us"><span class="v v--yes">Yes</span> real-time, Blazor (<a href="../docs/dashboard.html">Dashboard</a>)</td>
<td><span class="v v--yes">Yes</span> in the core package <sup><a href="#s16">16</a></sup></td>
<td><span class="v v--yes">Yes</span> free in 4.x <sup><a href="#s1">1</a></sup></td>
<td><span class="v v--yes">Yes</span> under its licence terms <sup><a href="#s4">4</a></sup></td></tr>

<tr><td>Dashboard search and filters</td>
<td class="us"><span class="v v--no">No</span> (in progress)</td>
<td><span class="v v--no">No</span> issue #717 open since 2016 <sup><a href="#s6">6</a></sup></td>
<td><span class="v v--yes">Yes</span> since 4.3 <sup><a href="#s1">1</a></sup></td>
<td><em>Not verified</em></td></tr>

<tr><td>Per-job health: alert when a recurring job has not succeeded in time</td>
<td class="us"><span class="v v--no">No</span> storage health check only (<a href="../docs/observability.html#health-checks">health checks</a>); in progress</td>
<td><em>Not verified</em></td>
<td><span class="v v--yes">Yes</span> <code>RequireSuccessWithin</code>, 4.10 <sup><a href="#s2">2</a></sup></td>
<td><span class="v v--yes">Yes</span> "promises" <sup><a href="#s4">4</a></sup></td></tr>

<tr><td>Replay many dead-lettered jobs at once</td>
<td class="us"><span class="v v--partial">Partial</span> one job at a time (<a href="../docs/execution.html#dead-letter-and-replay">replay</a>); in progress</td>
<td><em>Reported</em></td>
<td><em>Reported</em></td>
<td><em>Not verified</em></td></tr>

<tr><td>Concurrency limit per key (mutex, semaphore)</td>
<td class="us"><span class="v v--yes">Yes</span> free (<a href="../docs/execution.html#concurrency-limits">concurrency limits</a>)</td>
<td><span class="v v--partial">Paid</span> Ace / Business <sup><a href="#s8">8</a></sup></td>
<td><em>Not verified</em></td>
<td><em>Not verified</em></td></tr>

<tr><td>Rate limit per time window, any job</td>
<td class="us"><span class="v v--partial">Partial</span> LLM jobs only, tokens per minute per key (<a href="../docs/llm-jobs.html#tokens-per-minute">tokens per minute</a>)</td>
<td><span class="v v--partial">Paid</span> rate limiters in Ace <sup><a href="#s8">8</a></sup> <sup><a href="#s9">9</a></sup></td>
<td><em>Not verified</em></td>
<td><em>Not verified</em></td></tr>

<tr><td>Pause a whole queue</td>
<td class="us"><span class="v v--no">No</span> recurring jobs only (<a href="../docs/scheduling.html#manage-recurring-jobs-at-runtime">runtime changes</a>)</td>
<td><span class="v v--no">No</span> issue #225 open since 2014 <sup><a href="#s7">7</a></sup></td>
<td><em>Not verified</em></td>
<td><em>Not verified</em></td></tr>

<tr><td>Redis as a job store</td>
<td class="us"><span class="v v--yes">Yes</span> <code>Cronlyn.Redis</code> (<a href="../docs/storage-and-clustering.html#storage-providers">storage</a>); Cluster, Sentinel and TLS not documented yet</td>
<td><span class="v v--partial">Paid</span> Hangfire.Pro.Redis, with Cluster, Sentinel, TLS <sup><a href="#s11">11</a></sup></td>
<td><em>Reported</em>: Redis for the distributed lock only</td>
<td><span class="v v--yes">Yes</span> <sup><a href="#s4">4</a></sup></td></tr>

<tr><td>Enqueue in your EF Core transaction</td>
<td class="us"><span class="v v--yes">Yes</span> (<a href="../docs/storage-and-clustering.html#enqueue-in-the-same-transaction-as-your-data">same transaction</a>)</td>
<td><em>Not verified</em></td>
<td><em>Reported</em>: Quartz.EntityFrameworkCore maps the tables only</td>
<td><span class="v v--yes">Yes</span> transactional scheduling <sup><a href="#s4">4</a></sup></td></tr>

<tr><td>Batches, fan-out/fan-in</td>
<td class="us"><span class="v v--v2">v2</span> designed (<a href="../docs/workflows.html#fan-out-and-fan-in-v2">fan-out</a>)</td>
<td><span class="v v--partial">Paid</span> Pro Batches <sup><a href="#s10">10</a></sup></td>
<td><em>Not verified</em></td>
<td><em>Not verified</em></td></tr>

<tr><td>Business or holiday calendars</td>
<td class="us"><span class="v v--no">No</span></td>
<td><em>Not verified</em></td>
<td><em>Reported</em>: <code>ICalendar</code></td>
<td><span class="v v--yes">Yes</span> <sup><a href="#s4">4</a></sup></td></tr>

<tr><td>Roslyn analyzers, NativeAOT, OpenTelemetry</td>
<td class="us"><span class="v v--yes">Yes</span> (<a href="../docs/reference.html#analyzers">analyzers</a>, <a href="../docs/jobs.html#nativeaot">NativeAOT</a>, <a href="../docs/observability.html">observability</a>)</td>
<td><em>Not verified</em></td>
<td><em>Reported</em>: free in 4.x</td>
<td><em>Not verified</em></td></tr>
</tbody></table></div>

## Outside .NET, for reference

These run as separate services rather than inside your .NET app, so they are not direct alternatives. They set expectations for features Cronlyn does not have yet.

- **Temporal** schedules support backfill, overlap policies and jitter <sup><a href="#s15">15</a></sup>.
- **Inngest** replays failed runs in bulk <sup><a href="#s14">14</a></sup>.

## Sources

Retrieved or checked on 2026-12-04 unless stated.

1. <a id="s1"></a>[Quartz.NET 4.x: Dashboard](https://www.quartz-scheduler.net/documentation/quartz-4.x/packages/dashboard.html) (checked 2026-12-02)
2. <a id="s2"></a>[Quartz.NET 4.x: migration guide, GetJobHealth and RequireSuccessWithin](https://www.quartz-scheduler.net/documentation/quartz-4.x/migration-guide.html) (checked 2026-12-02)
3. <a id="s3"></a>[Quartz.NET 4.x: Quartz.Mcp](https://www.quartz-scheduler.net/documentation/quartz-4.x/packages/mcp.html) (checked 2026-12-02)
4. <a id="s4"></a>[TickerQ 5.x documentation: promises, business calendars, storage, dashboard](https://tickerq.net/docs/5.x)
5. <a id="s5"></a>[TickerQ licence](https://github.com/Arcenox-co/TickerQ/blob/main/LICENSE.md) (effective 2026-10-13) and [releases](https://github.com/Arcenox-co/TickerQ/releases)
6. <a id="s6"></a>[Hangfire issue #717: search and filter jobs](https://github.com/HangfireIO/Hangfire/issues/717)
7. <a id="s7"></a>[Hangfire issue #225: pause a queue](https://github.com/HangfireIO/Hangfire/issues/225)
8. <a id="s8"></a>[Hangfire: throttling (mutexes, semaphores, rate limiters)](https://docs.hangfire.io/en/latest/background-processing/throttling.html)
9. <a id="s9"></a>[Hangfire: pricing](https://www.hangfire.io/pricing/)
10. <a id="s10"></a>[Hangfire Pro: batches](https://docs.hangfire.io/en/latest/background-methods/using-batches.html)
11. <a id="s11"></a>[Hangfire.Pro.Redis: Cluster, Sentinel, TLS](https://docs.hangfire.io/en/latest/configuration/using-redis.html)
12. <a id="s12"></a>[Hangfire licence](https://github.com/HangfireIO/Hangfire/blob/main/LICENSE.md)
13. <a id="s13"></a>[Quartz.NET repository, licence Apache-2.0](https://github.com/quartznet/quartznet)
14. <a id="s14"></a>[Inngest: replay](https://www.inngest.com/docs/platform/replay)
15. <a id="s15"></a>[Temporal: schedules](https://docs.temporal.io/schedule)
16. <a id="s16"></a>[Hangfire: using the dashboard](https://docs.hangfire.io/en/latest/configuration/using-dashboard.html)
