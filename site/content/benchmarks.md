---
title: Benchmarks
description: Measured results comparing Cronlyn with Hangfire, Quartz.NET and TickerQ on PostgreSQL, with the environment and the steps to reproduce them.
---
# Benchmarks

Cronlyn against Hangfire, Quartz.NET and TickerQ, on the same PostgreSQL server and the same machine. Each result names the library version, the storage, the machine and the commit it comes from. A number without those is not on this page.

## Results

<!-- RESULTS -->

## How to read them

- Every library runs with its documented defaults, on the same storage engine and the same machine, one library at a time. The only settings changed are the ones needed for parity (20 workers each) or setup (Quartz.NET creating its own tables); the [benchmark README](https://github.com/Atypical-Consulting/Cronlyn/blob/main/benchmarks/README.md#comparing-with-other-schedulers) lists them with their reasons.
- Throughput counts jobs stored per second by 8 concurrent callers, with no worker running. Latency is the time from the enqueue call to the start of a no-op job, one job at a time, with the client and a node of 20 workers in the same process. All three measured libraries wake their workers in-process when a job is enqueued, so none of them waits for its polling interval here; a client in another process would.
- The three latency medians are within half a millisecond of each other, and their spreads overlap: on this test they are not told apart. At the 95th percentile (median of the runs), Cronlyn is slower: 21.6 ms, against 16.8 ms for Hangfire and 19.3 ms for Quartz.NET.
- A benchmark measures one scenario. Pick the scenario closest to your workload before drawing conclusions.

## How to reproduce

You need the .NET SDK from `global.json` and Docker; Testcontainers starts `postgres:17` on its own. Check that `uptime` shows a load average well under the core count first.

```bash
git clone https://github.com/Atypical-Consulting/Cronlyn.git
cd Cronlyn
dotnet build -c Release benchmarks/Cronlyn.Benchmarks
B=benchmarks/Cronlyn.Benchmarks/bin/Release/net11.0/Cronlyn.Benchmarks
for lib in Cronlyn Hangfire Quartz.NET; do
  $B compare lib=$lib scenario=enqueue
  $B compare lib=$lib scenario=latency
done
```

Each run appends one line to `benchmarks/results/compare.jsonl` and one row to `compare.md`, with the load average it ran under. The site reads `site/data/benchmarks.json`, one row per library and scenario: the median of the runs, their lowest and highest values, the environment and the commit.
