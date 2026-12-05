# Cronlyn benchmarks

Three tools in one project, `benchmarks/Cronlyn.Benchmarks`, which `dotnet test` builds but never runs (with `benchmarks/Cronlyn.Benchmarks.TickerQ`, the child process that measures TickerQ for **compare**):

- **micro**: BenchmarkDotNet micro-benchmarks of the hot paths, per storage provider.
- **load**: end-to-end throughput and latency with N real node processes on one storage, on the real clock.
- **compare**: Cronlyn against Hangfire, Quartz.NET and TickerQ on the same PostgreSQL, the numbers on the site's benchmarks page.

Both write under `benchmarks/results/`. Always run them in Release.

## Environment

- .NET SDK from `global.json`, Docker (OrbStack on macOS, Docker Engine on Linux) for the servers.
- Servers, started by Testcontainers on first use and removed when the process exits: `postgres:17`, `mcr.microsoft.com/mssql/server:2022-latest`, `mysql:8.4`, `redis:7.4-alpine` (the images and settings of the storage tests and the chaos suite). Every case or run gets a fresh database (or Redis logical database).
- The load harness sends SIGTERM to stop nodes, so it runs on macOS and Linux only.
- Results depend on the machine and on what else runs on it, other containers included. Record the machine with the results (the load harness writes it into `load.jsonl`; BenchmarkDotNet writes it at the top of each report) and compare runs made on the same machine.
- Measure on an idle machine: check that `uptime` shows a load average well under the core count before a run, and run the runs you compare one after another under the same conditions. Figures taken while builds, test runs or other containers compete for the CPU or the disk are not comparable and are not published.

## 0.2.0 against 0.1.0

On 2026-12-05 (UTC 09:57 to 10:50), the three tools measured the 0.2.0 candidate, commit `7b2eecc8131384538a007e0517c0f319e646532a`, against 0.1.0, tag `v0.1.0`, commit `3b011af92723e098ff3422632f79822a89b38313`. Both ran on the same machine in the same session: a Mac Studio (Apple M1 Max, 10 cores, 64 GB), macOS 27.0.1, .NET 11.0.0, OrbStack (Docker Engine 29.8.2, 10 CPUs and 16 GB for its VM). Each version was checked out in its own worktree and built in Release (`dotnet build -c Release benchmarks/Cronlyn.Benchmarks`). The 0.2.0 candidate was built with `-p:Version=0.2.0-candidate.7b2eecc`, so that its results do not read `0.1.0`, the version in `src/Directory.Build.props` until release-please bumps it.

- **micro**: each version ran its own `StorageBenchmarks` (the class is the same on both), three runs each, alternating.
- **load**: the 0.2.0 harness ran both versions: the 0.2.0 chaos worker (`label=0.2.0`) and the `v0.1.0` chaos worker (`label=0.1.0 worker=...`). There were three rounds of the four providers, and the order of each pair alternated every round.
- **compare**: Cronlyn 0.2.0, Hangfire, Quartz.NET and TickerQ ran from the 0.2.0 harness. Cronlyn 0.1.0 ran from the `v0.1.0` harness (`compare lib=Cronlyn`), whose scenario code is the same; it has only moved into `CompareScenarios.cs` since. That harness registers 0.1.0's DbContext with `AddDbContext`, as 0.1.0's documentation did. The 0.2.0 one uses `AddDbContextPool`, the registration 0.2.0's documentation shows. Its runs were appended to `compare.jsonl` and `compare.md` in time order.

The micro and load runs went through a driver script that waited before every run until the 1-minute load average was under 8, as the compare harness does. It logged the load at the start and sampled it every 5 seconds during the run. The micro and load runs are in `benchmarks/results/rounds-2026-12-05.log`, with the load at the start and the sampled range (`during=`) of every run; the compare runs are there too, with their load also recorded in `compare.jsonl`. Every figure is the median of the rounds with the lowest and highest run, never a single run.

## Micro-benchmarks

```sh
dotnet run -c Release --project benchmarks/Cronlyn.Benchmarks -- micro --filter '*'
CRONLYN_BENCH_PROVIDERS=PostgreSQL,Redis dotnet run -c Release --project benchmarks/Cronlyn.Benchmarks -- micro --filter '*StorageBenchmarks*'
```

`--filter` and every other BenchmarkDotNet option work after `micro`. `CRONLYN_BENCH_PROVIDERS` (comma-separated: `InMemory`, `SQLite`, `PostgreSQL`, `SQL Server`, `MySQL`, `Redis`) restricts the storage providers. Benchmarks run in process, so one container per server serves every case.

| Class | Benchmarks |
| --- | --- |
| `StorageBenchmarks` | `Enqueue`, `Claim` (one job per call, `TryAcquireAsync`), `ClaimBatch` (20 jobs per call, `AcquireBatchAsync`, as a node with 20 free workers), `Complete`, `ClaimAndComplete`, `ClaimBatchTenants` (as `ClaimBatch`, in a second queue whose jobs belong to 10 tenants, claimed round-robin). Each invocation does 50 operations on a queue of about 1000 waiting jobs; times are per job. |
| `CoreBenchmarks` | cron parsing and next occurrences (UTC and a time zone), the scheduler loop's per-cycle occurrence check, and the client's `EnqueueAsync` with payload serialization on in-memory storage. |

Reports: `benchmarks/results/micro/results/*-report-github.md` (Markdown) and `*-report-full.json`. Only the Markdown report is committed: the JSON one (every iteration, about 600 KB) stays local.

The 0.2.0 figures below compare 0.2.0 with 0.1.0 on the same machine in one session (see [0.2.0 against 0.1.0](#020-against-010) for the method). `StorageBenchmarks` ran three times on each version, alternating (0.1.0, 0.2.0; 0.2.0, 0.1.0; 0.1.0, 0.2.0), every provider in one run of about 5 minutes, from UTC 09:57 to 10:28. The six reports are in `benchmarks/results/micro/2026-12-05/` (`StorageBenchmarks-v0.1.0-r1.md` and so on). The report at the usual path, `results/Cronlyn.Benchmarks.StorageBenchmarks-report-github.md`, is the last 0.2.0 run. Per job, the median of the three runs' means, with the lowest and highest in brackets:

| Provider | `Claim` 0.1.0 | `Claim` 0.2.0 | `ClaimBatch` 0.1.0 | `ClaimBatch` 0.2.0 | `ClaimBatchTenants` 0.1.0 | `ClaimBatchTenants` 0.2.0 |
| --- | --- | --- | --- | --- | --- | --- |
| InMemory | 224 µs (216-278) | 250 µs (247-397) | 140 µs (138-141) | 177 µs (173-178) | 225 µs (219-233) | 274 µs (273-275) |
| SQLite | 451 µs (431-499) | 431 µs (426-459) | 135 µs (132-150) | 134 µs (129-142) | 289 µs (289-317) | 237 µs (230-238) |
| PostgreSQL | 1,793 µs (1,454-1,920) | 1,074 µs (1,007-1,156) | 174 µs (151-175) | 136 µs (121-137) | 1,490 µs (1,433-1,761) | 325 µs (316-337) |
| SQL Server | 7,730 µs (7,098-7,796) | 6,141 µs (5,254-6,421) | 759 µs (753-794) | 934 µs (652-944) | 3,663 µs (3,404-4,053) | 1,416 µs (1,275-1,600) |
| MySQL | 4,571 µs (4,393-4,604) | 4,463 µs (4,151-5,014) | 392 µs (369-418) | 414 µs (401-474) | 1,576 µs (1,567-2,276) | 540 µs (522-552) |
| Redis | 233 µs (231-239) | 244 µs (241-272) | 53 µs (49-60) | 51 µs (51-53) | 79 µs (73-80) | 76 µs (76-81) |

The biggest change is round-robin between tenants. It costs 2.6 to 4.6 times less in 0.2.0 on PostgreSQL, SQL Server and MySQL. On PostgreSQL it was 8.6 times the cost of a plain batch and is now 2.4 times. With 0.2.0, a tenant batch costs 1.3 to 2.4 times a plain batch on every provider. Single claims are faster on PostgreSQL (40%) and SQL Server (21%).

0.2.0 is slower in memory. Every in-memory operation went up: `ClaimBatch` by 26%, `ClaimBatchTenants` by 22%, `Claim` by 12%, and `Enqueue` (1.0 to 1.4 µs) and `Complete` (0.59 to 0.80 µs) too. The spreads do not overlap, except for `Claim` (wide on both versions) and `Complete`. `Claim` on Redis is 5% slower (spreads do not overlap). `ClaimBatch` on SQL Server (759 to 934 µs) and on MySQL (392 to 414 µs) has a higher median, but the spreads overlap. The other operations of the reports (`Enqueue`, `Complete`, `ClaimAndComplete`) are in the reports themselves. Before each run, the 1-minute load average was under 8 (between 3.6 and 7.1). During the runs it went from 3.1 to 11.5, raised mostly by the run itself: four database containers and the benchmark process. `benchmarks/results/rounds-2026-12-05.log` gives the load at the start and the range sampled during every run.

After these measurements, two causes of the in-memory slowdown were found:

- **A closure allocated per candidate.** The 0.2.0 overlap check in the in-memory claim allocated a closure for every candidate on each claim (about 25 KB per claim). This was fixed in `perf(core): stop allocating a closure per candidate in the in-memory claim`.
- **The `InstrumentedJobStorage` wrapper.** `AddCronlyn` now wraps every storage in it, and the benchmark resolves its storage from the container. 0.1.0 had no wrapper, so the benchmark measures about 0.3 µs more per call. This accounts for `Enqueue`: 1,005 ns with the wrapper bypassed, against 948 ns for 0.1.0. It also accounts for most of the `Complete` gap.

Measured in memory after the fix: 6 interleaved rounds per version, each started below a 1-minute load of 7; median of the run medians, lowest to highest run.

| Benchmark | 0.1.0 | 0.2.0 before the fix | 0.2.0 after the fix |
| --- | --- | --- | --- |
| `ClaimBatch` | 141 µs (132-146) | 180 µs (175-183) | 157 µs (152-160) |
| `ClaimBatchTenants` | 228 µs (220-237) | 269 µs (265-276) | 242 µs (235-248) |

The remaining gap, about 11% on `ClaimBatch` and 6% on `ClaimBatchTenants`, is the cost of the overlap check itself: one lookup of the stored job per candidate. Removing the check, as an experiment, brings `ClaimBatch` back to the cost measured on 0.1.0. The table above (`StorageBenchmarks`) shows 0.2.0 before this fix.

The 0.1.0 report published before (one run, the night before, from commit `33caa6f`) gave `ClaimBatchTenants` on PostgreSQL 8.5 times a plain batch. These runs measured 8.6 times for 0.1.0.

## Load harness

```sh
dotnet run -c Release --project benchmarks/Cronlyn.Benchmarks -- load provider=PostgreSQL nodes=4 jobs=3000 ms=10
```

| Option | Default | Meaning |
| --- | --- | --- |
| `provider` | `PostgreSQL` | `PostgreSQL`, `SQL Server`, `MySQL` or `Redis` |
| `nodes` | 4 | node processes |
| `workers` | 20 | workers per node (`Node.Workers`) |
| `jobs` | 3000 | jobs to run |
| `ms` | 10 | duration of each job |
| `job` | `short` | `short` (no limit), `limited` (`MaxConcurrency = limit`), `keyed` (one at a time per key) |
| `keys`, `limit` | | keys for `keyed` jobs; the limit of `limited` jobs (3) |
| `mode` | `backlog` | `backlog`: enqueue every job, then start the nodes (throughput of a full queue). `live`: start the nodes, then enqueue (latency under load). |
| `rcsi` | 0 | `1` turns on read committed snapshot isolation on the SQL Server database (the label gets `+rcsi`) |
| `label` | `cronlyn` | name of the run in the results, for comparisons |
| `worker` | the chaos worker | path of the worker executable or `.dll`; the chaos worker registers its DbContext with `AddDbContextPool`, as Cronlyn's docs show |
| `timeout` | 600 | seconds to wait for every job to finish |

It measures from the nodes' ledgers (what really ran), not from the storage:

- **jobs/s**: jobs divided by the time from the first start to the last end.
- **latency**: from a job's creation (the timestamp in its Guid v7 id) to the start of its first execution; meaningful in `live` mode.
- **claim calls**, **claim avg/p99**: the nodes' successful claim calls and their duration (lock waits included).
- **duplicates**: jobs started more than once (0 without faults).

Each run appends one JSON line to `benchmarks/results/load.jsonl` and one row to `benchmarks/results/load.md`.

The committed `load.md` holds one run per row: three rounds of the four pairs, taken one after another on 2026-12-05 (UTC 2026-12-04 23:56 to 2026-12-05 00:02) on the machine of the comparison below (Mac Studio, Apple M1 Max, 10 cores, macOS 27.0.1, .NET 11.0.0, OrbStack), from the code of commit `33caa6f`. Each pair puts `before` (commit `980b4b1`, the parent of the first batch-claiming commit, its chaos worker built in Release and run as `worker=`) next to `after`. Before each run the 1-minute load average was under 8; it stayed between 2.5 and 6.4 during these runs. Medians of the three rounds, jobs/s (lowest-highest):

| Provider | before | after |
| --- | --- | --- |
| PostgreSQL | 214.9 (211.8-225.7) | 1,614.6 (1,306.6-1,994.7) |
| SQL Server | 72.5 (71.3-73.3) | 659.1 (651.3-852.3) |
| MySQL | 104.5 (93.7-118.5) | 775.2 (756.8-941) |
| Redis | 3,876 (3,488.4-4,491) | 3,432.5 (3,080.1-3,588.5) |

On Redis, `before` was faster in each of the three rounds, but each run lasts under half a second, so the difference rests on very short runs. No run started a job twice.

The rows labelled `0.1.0` and `0.2.0` (UTC 2026-12-05 10:28 to 10:35) compare 0.2.0 with 0.1.0 (see [0.2.0 against 0.1.0](#020-against-010)). The settings are the same as above (`nodes=4 workers=20 jobs=1500 ms=10`, backlog mode) and so is the harness, the 0.2.0 one. `0.2.0` runs the chaos worker of the 0.2.0 candidate, which registers its DbContext with `AddDbContextPool`. `0.1.0` runs the chaos worker of tag `v0.1.0`, built in Release and passed as `worker=`, which registers it with `AddDbContext`, as 0.1.0's documentation did. There are three rounds of the four providers, and the order of each pair alternates every round. Before each run the 1-minute load average was under 8 (between 2.9 and 7.3). During the runs it went from 2.9 to 9.8; `benchmarks/results/rounds-2026-12-05.log` gives it for every run. Medians of the three rounds, jobs/s (lowest-highest):

| Provider | 0.1.0 | 0.2.0 |
| --- | --- | --- |
| PostgreSQL | 1,535.3 (1,509.1-1,536.9) | 2,196.2 (1,549.6-2,199.4) |
| SQL Server | 808.2 (635.6-853.7) | 809.9 (792.4-871.6) |
| MySQL | 791.6 (647.1-870.1) | 951.2 (860.6-1,165.5) |
| Redis | 3,488.4 (3,260.9-3,778.3) | 5,281.7 (4,573.2-5,434.8) |

0.2.0 was faster on PostgreSQL and Redis in each round. In the third round on PostgreSQL the gap was small (1,549.6 against 1,535.3). On MySQL, 0.2.0 was faster in two rounds of three. On SQL Server the medians are the same, and 0.1.0 was faster in two rounds of three (808.2 against 792.4, and 853.7 against 809.9): on SQL Server, 0.2.0 does not process a backlog faster. 0.2.0 makes two to four times as many claim calls as 0.1.0 for the same 1,500 jobs (PostgreSQL: 296 to 397 against 110 to 168), so it claims smaller batches more often. The runs remain very short (0.3 to 2.4 s), as in the earlier rounds. No run started a job twice.

### Measuring another scheduler

The harness drives any worker that speaks the chaos worker's protocol (`tests/Cronlyn.Chaos.Worker/Program.cs`). Every option is `key=value`, and `provider` and `conn` (the connection string) are always given:

- `init [rcsi=1]`: create the tables (or empty the Redis database); print `INIT`.
- `enqueue count= ms= job= keys= parallel=`: enqueue `count` jobs as a client; print `ENQUEUED <count> <elapsed ms> <errors>`.
- `run node= workers= ledger= [limit=]`: run a node until SIGTERM; print `READY` once started. For every execution, append to `<ledger>/<node>.log` one line per event, `S|E|C <jobId> <attempt> <node> <unix ms> <jobName> <key|->` (start, end, cancelled), flushed per line. The job id's first 12 hex digits must be its creation time in Unix milliseconds (a Guid v7 in `N` format) for the latency figures. Optionally print `STATS acquire hit=<n> avg=<ms> p50=<ms> p99=<ms> max=<ms> ...` before exiting.

Then pass `worker=/path/to/worker.dll label=other-scheduler`.

## Comparing with other schedulers

```sh
dotnet build -c Release benchmarks/Cronlyn.Benchmarks
benchmarks/Cronlyn.Benchmarks/bin/Release/net11.0/Cronlyn.Benchmarks compare lib=Hangfire scenario=latency
```

`lib` is `Cronlyn`, `Hangfire`, `Quartz.NET` or `TickerQ`; `scenario` is `enqueue` or `latency`. One run per process: Testcontainers starts a `postgres:17` container (the chaos suite's, `max_connections=500`), the run creates a fresh database on it, and the container goes away with the process. Before it starts, a run waits until the 1-minute load average is under 8; it samples the load average every second and records the lowest and highest value with its result, in `benchmarks/results/compare.jsonl` and `compare.md`.

- **enqueue**: 10,000 no-op jobs stored by 8 concurrent callers, one job per call, no worker running (Cronlyn's client, Hangfire's `BackgroundJobClient`, a Quartz.NET scheduler that is not started, TickerQ's queue-only mode). 500 jobs are enqueued first, untimed, to warm the connections. Result: jobs per second.
- **latency**: the client and one node with 20 workers in the same process. One job at a time: the time from the enqueue call to the first line of the job, then 50 ms for the node to go idle, 200 times after 20 untimed ones. Result: the median (and the 95th percentile) of the 200.

The job is the same everywhere: it records that it started and returns. Every library runs as its documentation shows, with its default polling and these settings only:

| Library | Setting | Default | Why |
| --- | --- | --- | --- |
| Cronlyn | `Node.Workers = 20` | 5 per processor, at most 20 (20 here) | the same worker count for all, set explicitly |
| Cronlyn | `AddDbContextPool<CronlynTestDbContext>` | none: the application registers its DbContext | as Cronlyn's docs show ([Register the DbContext](../docs/storage-and-clustering.md#register-the-dbcontext)); TickerQ's store pools its DbContext too |
| Hangfire | `BackgroundJobServerOptions.WorkerCount = 20` | 5 per processor, at most 20 (20 here) | the same worker count for all, set explicitly |
| Quartz.NET | `UseDefaultThreadPool(20)` | 10 | the same worker count for all |
| Quartz.NET | `ProvisionSchema()` | off: the tables must exist | creates its tables, as Hangfire (`PrepareSchemaIfNecessary`, on by default) and Cronlyn (`EnsureCreated` in the harness) do |
| TickerQ | `ConfigureScheduler(s => s.MaxConcurrency = 20)` | `Environment.ProcessorCount` (10 here) | the same worker count for all |
| TickerQ | `TickerQDbContext.Database.EnsureCreatedAsync()` before the host starts | none: its documentation creates the tables with an EF Core migration (`dotnet ef migrations add --context TickerQDbContext`) | the same tables from the same EF Core model without a migrations assembly in the harness, as Cronlyn (`EnsureCreated`) does |
| TickerQ | `DisableBackgroundServices()`, enqueue scenario only | background services on | its documented queue-only mode, which stores jobs without processing them: the client the others have |

Everything else is the default: Hangfire's `QueuePollInterval` (15 s) and native transactions, Quartz.NET's non-clustered ADO.NET store and `IdleWaitTime` (30 s), Cronlyn's 1-second poll, TickerQ's EF Core operational store (`UseTickerQDbContext<TickerQDbContext>`, schema `ticker`, DbContext pool of 1,024) with its `MinPollingInterval` (1 s) and `FallbackIntervalChecker` (30 s). Each of the four wakes its workers in-process when a job is enqueued in the same process (TickerQ's `ITimeTickerManager.AddAsync` acquires a job that is due now and hands it to its workers), so the latency scenario measures that path, not the polling interval; a client in another process would wait for the poll. TickerQ's job is a `[TickerFunction]` that receives the job number as its request (`TickerHelper.CreateTickerRequest`, `TickerFunctionContext<int>`), as the others receive it as an argument.

Versions (in `Directory.Packages.props`, referenced by the benchmark projects only): Hangfire.Core 1.8.25 with Hangfire.PostgreSql 1.21.1 and Quartz 4.9.2, the latest stable on nuget.org on 2026-12-05; TickerQ 10.4.0 with TickerQ.EntityFrameworkCore 10.4.0, Npgsql.EntityFrameworkCore.PostgreSQL 10.0.4 (EF Core 10.0.15) and Microsoft.Extensions.Hosting 10.0.15. Hangfire.Core asks for Newtonsoft.Json 11.0.1, which has a known vulnerability (NU1903, an error here), so the project pins Newtonsoft.Json 13.0.4.

**TickerQ is measured at 10.4.0, its last MIT release** (source commit `c6ed1e7`). Since 10.5.0 its releases are under the TickerQ Software License Agreement, source-available and commercial: building with or using 11.6.0, the latest stable, needs a license certificate (Community, Evaluation or a paid subscription), obtained by accepting that agreement. Not accepting it is the project owner's decision, not the benchmark's. 10.4.0 targets .NET 10 and requires EF Core 10 (`[10.0.0, 11.0.0)`), which cannot share a process with the EF Core 11 that Cronlyn's storage uses, so it runs in its own project, `benchmarks/Cronlyn.Benchmarks.TickerQ` (net10.0, the EF Core 10 versions set for it alone in `Directory.Packages.props`). `compare lib=TickerQ` does everything it does for the others (the load wait, the fresh database, the load sampling, the recording) and runs that program as a child process for the measurement only: it passes the connection string (`CRONLYN_COMPARE_CONNECTION`) and the scenario, and reads back the result, one JSON line. Both projects compile the same scenario code (`CompareScenarios.cs`: the loops, the probe, the constants), so TickerQ is measured exactly as the others are. Its results record .NET 10 as the runtime, the others .NET 11.

### Results

`compare.md` holds every run. The latest, taken on 2026-12-05 (UTC 10:35 to 10:50), compare Cronlyn 0.2.0 (commit `7b2eecc`), Cronlyn 0.1.0 (tag `v0.1.0`, commit `3b011af`), Hangfire, Quartz.NET and TickerQ 10.4.0. The machine is the one described below. There were five rounds of the five libraries, enqueue then latency, the order rotated every round, one run after another. See [0.2.0 against 0.1.0](#020-against-010) for how 0.1.0 was run. Before each run the 1-minute load average was under 8 (between 3.2 and 7.9). The harness's own sampling recorded 3.1 to 10.4 during the runs. In the raw files, the 0.2.0 candidate's version reads `0.2.0-candidate.7b2eecc`.

| Scenario | Cronlyn 0.2.0 | Cronlyn 0.1.0 | Hangfire | Quartz.NET | TickerQ 10.4.0 |
| --- | --- | --- | --- | --- | --- |
| Enqueue 10,000 jobs, jobs/s, median (lowest-highest) | 9,271 (9,020-11,141) | 3,933 (3,597-4,634) | 2,339 (2,225-2,483) | 370 (345-376) | 9,959 (9,596-10,071) |
| Enqueue to start, median latency in ms, median of runs (lowest-highest) | 5.44 (5.05-6.11) | 8.96 (8.34-9.33) | 10.41 (10.10-12.33) | 9.82 (8.46-13.73) | 9.41 (8.74-10.57) |
| Enqueue to start, p95 latency in ms, median of runs (lowest-highest) | 17.1 (15.2-17.9) | 21.8 (19.3-26.2) | 21.4 (20.1-25.4) | 23.6 (21.3-28.9) | 22.2 (20.8-24.2) |

Cronlyn 0.2.0 enqueues 2.4 times as fast as 0.1.0 in this session. TickerQ 10.4.0 enqueues faster than Cronlyn 0.2.0 by median (9,959 against 9,271 jobs/s, 7% more). Cronlyn's spread is wider and its best run is the highest of all (11,141), so the two overlap. Cronlyn 0.2.0 has the lowest median latency and the lowest 95th percentile. Its slowest run (6.11 ms median, 17.9 ms p95) is faster than the fastest run of every other library, 0.1.0 included. In the 0.1.0 session below, Cronlyn's 95th percentile was the highest of the three libraries measured.

These runs were made in daytime, with the owner's other containers running. Hangfire and Quartz.NET measure slower than in the night session below on both scenarios (Hangfire's p95 latency, for example, is 21.4 ms against 16.8 ms), and Cronlyn 0.1.0 enqueues slower (3,933 against 4,978 jobs/s). Compare figures within one session, not across sessions. The harness does not profile the libraries, so it does not say why one is faster than another.

During a few runs the load went over 8: Quartz.NET enqueue in rounds 3 and 4, Cronlyn 0.2.0 enqueue in round 3 and Hangfire latency in round 5. The process samples, taken every 5 seconds, show the harness and the OrbStack VM at work. The per-container samples, one per run, show the run's own PostgreSQL container and none of the other containers above 3% CPU. A run is excluded only when something other than the benchmark and its containers uses significant CPU during it, and the same rule applies to every library. No run was excluded.

#### 0.1.0, the night before

These runs were taken on 2026-12-05 (UTC 2026-12-04 23:40 to 23:49) from commit `33caa6f`, on a Mac Studio (Apple M1 Max, 10 cores, 64 GB), macOS 27.0.1, .NET 11.0.0, OrbStack (Docker Engine 29.8.2, 10 CPUs and 16 GB for its VM), PostgreSQL 17.12. Five rounds, the libraries in a different order each round, one after another. The 1-minute load average stayed between 2.7 and 6.8 during the published runs. One Hangfire latency run reached 8.21 (something else ran for a moment); it is marked excluded in the raw files and was replaced by a sixth run.

| Scenario | Cronlyn | Hangfire | Quartz.NET |
| --- | --- | --- | --- |
| Enqueue 10,000 jobs, jobs/s, median (lowest-highest) | 4,978 (4,793-5,201) | 2,437 (2,294-2,517) | 389 (314-395) |
| Enqueue to start, median latency in ms, median of runs (lowest-highest) | 9.39 (8.59-9.47) | 9.61 (8.66-11.45) | 9.30 (8.12-9.57) |
| Enqueue to start, p95 latency in ms, median of runs | 21.6 | 16.8 | 19.3 |

The median latencies are within half a millisecond of each other and their spreads overlap; this test does not tell them apart. Cronlyn's 95th percentile is the highest of the three. The harness does not profile the libraries, so it does not say why one enqueues faster than another.

`site/data/benchmarks.json` carries the medians and spreads of the latest session to the site.
