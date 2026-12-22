---
title: Benchmarks
description: Measured results comparing Cronlyn with Hangfire, Quartz.NET and TickerQ on PostgreSQL, with the environment and the steps to reproduce them.
---
# Benchmarks

Cronlyn against Hangfire, Quartz.NET and TickerQ, on the same PostgreSQL server and the same machine. Each result names the library version, the storage, the machine and the commit it comes from. A number without those is not on this page.

## Results

<!-- RESULTS -->

## How to read them

- Every library runs with its documented defaults, on the same storage engine and the same machine, one library at a time. The only settings changed are the ones needed for parity (20 workers each) or setup (Quartz.NET and TickerQ creating their own tables). Cronlyn registers its DbContext with `AddDbContextPool`, as its documentation shows. The [benchmark README](https://github.com/Atypical-Consulting/Cronlyn/blob/main/benchmarks/README.md#comparing-with-other-schedulers) lists every setting with its reason.
- TickerQ is measured at 10.4.0, its last release under MIT or Apache 2.0. Its later releases are under a commercial license that requires a license certificate to build with or use them, which the benchmark does not accept on the project's behalf. 10.4.0 needs EF Core 10, so it runs in its own process. In these runs that process was on .NET 10 and the others on .NET 11; it has since moved to .NET 11.
- Throughput counts jobs stored per second by 8 concurrent callers, with no worker running. Latency is the time from the enqueue call to the start of a no-op job, one job at a time, with the client and a node of 20 workers in the same process. Every measured library wakes its workers in-process when a job is enqueued, so none of them waits for its polling interval here; a client in another process would.
- Cronlyn 0.4.0 has the highest enqueue median: 11,106 jobs/s, 20% more than TickerQ (9,233), 4.7 times Hangfire (2,348) and 31 times Quartz.NET (354). Its slowest run (10,721) is faster than TickerQ's fastest (9,678).
- Cronlyn 0.4.0 has the lowest median latency, 6.75 ms, less than half that of TickerQ (13.85 ms), Quartz.NET (14.01 ms) and Hangfire (14.17 ms). Its slowest run (8.27 ms) is faster than the fastest run of every other library. At the 95th percentile (median of the runs) Quartz.NET measured 22.4 ms, Cronlyn 22.7 ms, Hangfire 26.2 ms and TickerQ 36.8 ms; Cronlyn's spread there (15.7 to 28.4 ms) overlaps Quartz.NET's and Hangfire's.
- All the numbers come from one session, from 2026-12-08 19:09 to 2026-12-09 00:52 UTC. Every library's median latency is 2.0 to 2.3 times its figure in the 0.3.0 session (2026-12-06), Cronlyn's included. Results move between sessions with what else runs on the machine, so compare the numbers within this page, not with older ones.
- A benchmark measures one scenario. Pick the scenario closest to your workload before drawing conclusions.

## How to reproduce

You need the .NET SDK from `global.json` and Docker; Testcontainers starts `postgres:17` on its own. Check that `uptime` shows a load average well under the core count first.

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
