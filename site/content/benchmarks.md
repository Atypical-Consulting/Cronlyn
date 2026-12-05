---
title: Benchmarks
description: Measured results comparing Cronlyn with Hangfire, Quartz.NET and TickerQ on PostgreSQL, with the environment and the steps to reproduce them.
---
# Benchmarks

Cronlyn against Hangfire, Quartz.NET and TickerQ, on the same PostgreSQL server and the same machine. Each result names the library version, the storage, the machine and the commit it comes from. A number without those is not on this page.

## Results

<!-- RESULTS -->

## How to read them

- Every library runs with its documented defaults, on the same storage engine and the same machine, one library at a time. The only settings changed are the ones needed for parity (20 workers each) or setup (Quartz.NET and TickerQ creating their own tables). Cronlyn 0.2.0 registers its DbContext with `AddDbContextPool`, as its documentation shows; 0.1.0 uses `AddDbContext`, as its documentation did. The [benchmark README](https://github.com/Atypical-Consulting/Cronlyn/blob/main/benchmarks/README.md#comparing-with-other-schedulers) lists every setting with its reason.
- TickerQ is measured at 10.4.0, its last release under MIT or Apache 2.0. Its later releases are under a commercial license that requires a license certificate to build with or use them, which the benchmark does not accept on the project's behalf. 10.4.0 needs EF Core 10, so it runs in its own process on .NET 10; the others run on .NET 11.
- Throughput counts jobs stored per second by 8 concurrent callers, with no worker running. Latency is the time from the enqueue call to the start of a no-op job, one job at a time, with the client and a node of 20 workers in the same process. Every measured library wakes its workers in-process when a job is enqueued, so none of them waits for its polling interval here; a client in another process would.
- Cronlyn 0.2.0 enqueues 2.4 times as fast as 0.1.0. TickerQ's median is 7% higher than Cronlyn 0.2.0's (9,959 against 9,271 jobs/s), and their spreads overlap.
- Cronlyn 0.2.0 has the lowest latency: a median of 5.44 ms and a 95th percentile of 17.1 ms (median of the runs). At the 95th percentile, 0.1.0 measured 21.8 ms, Hangfire 21.4 ms, Quartz.NET 23.6 ms and TickerQ 22.2 ms. Its slowest run beat the fastest run of every other library on both figures.
- All the numbers in a table come from one session. The earlier 0.1.0 session, taken at night, measured Hangfire and Quartz.NET faster than this one did, so compare the numbers within a table, not with older ones.
- A benchmark measures one scenario. Pick the scenario closest to your workload before drawing conclusions.

## How to reproduce

You need the .NET SDK from `global.json`, the .NET 10 runtime (for TickerQ's process) and Docker; Testcontainers starts `postgres:17` on its own. Check that `uptime` shows a load average well under the core count first.

```bash
git clone https://github.com/Atypical-Consulting/Cronlyn.git
cd Cronlyn
dotnet build -c Release benchmarks/Cronlyn.Benchmarks
B=benchmarks/Cronlyn.Benchmarks/bin/Release/net11.0/Cronlyn.Benchmarks
for lib in Cronlyn Hangfire Quartz.NET TickerQ; do
  $B compare lib=$lib scenario=enqueue
  $B compare lib=$lib scenario=latency
done
```

Each run appends one line to `benchmarks/results/compare.jsonl` and one row to `compare.md`, with the load average it ran under. The site reads `site/data/benchmarks.json`, one row per library and scenario: the median of the runs, their lowest and highest values, the environment and the commit.
