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

## 0.4.0

From 2026-12-08 19:09 to 2026-12-09 04:15 UTC, the three tools measured the 0.4.0 candidate, commit `7f8c7a381f313772b0032e40f68c3d3faa5a89b8`, on the machine of the 0.3.0 measurements: a Mac Studio (Apple M1 Max, 10 cores, 64 GB), macOS 27.0.1, .NET 11.0.0, OrbStack (Docker Engine 29.8.2, 10 CPUs and 16 GB for its VM), with an idle Kubernetes cluster running in OrbStack (about 45 containers: the same constant load for every library and every run). It was built in Release with a candidate version, so that its results do not read `0.3.0`, the version in `src/Directory.Build.props` until release-please bumps it:

```sh
dotnet build -c Release benchmarks/Cronlyn.Benchmarks -p:Version=0.4.0-candidate.$(git rev-parse --short HEAD)
```

A driver script ran every run one after another, the compare, load and micro runs alike. A run started only after 30 seconds with the 1-minute load average under 8 and no other process at 80% CPU or more; the driver ignored the benchmark's own child processes (the TickerQ process of `compare lib=TickerQ`, the load harness's nodes). It logged the load at the start of each run, sampled it during the run, and excluded and repeated a run during which another process reached 80% CPU. The machine was busy for much of the session, so the gate held runs back for long stretches (the third load round waited from 01:00 to 02:43) and 132 runs were excluded and repeated: 111 compare runs, 1 load run and 20 micro runs. `benchmarks/results/rounds-2026-12-08.log` lists every run with the load at its start and the range sampled during it (`during=`), every exclusion with its reason, and the gate's waits. Only the kept runs are in `compare.jsonl`, `load.jsonl` and the micro reports. Every figure below is the median of the runs with the lowest and the highest run, never a single run.

## Micro-benchmarks

```sh
dotnet run -c Release --project benchmarks/Cronlyn.Benchmarks -- micro --filter '*'
CRONLYN_BENCH_PROVIDERS=PostgreSQL,Redis dotnet run -c Release --project benchmarks/Cronlyn.Benchmarks -- micro --filter '*StorageBenchmarks*'
```

`--filter` and every other BenchmarkDotNet option work after `micro`. `CRONLYN_BENCH_PROVIDERS` (comma-separated: `InMemory`, `SQLite`, `PostgreSQL`, `SQL Server`, `MySQL`, `Redis`) restricts the storage providers. Benchmarks run in process, so one container per server serves every case.

| Class | Benchmarks |
| --- | --- |
| `StorageBenchmarks` | `Enqueue`, `Claim` (one job per call, `TryAcquireAsync`), `ClaimBatch` (20 jobs per call, `AcquireBatchAsync`, as a node with 20 free workers), `Complete`, `ClaimAndComplete`, `ClaimBatchTenants` (as `ClaimBatch`, in a second queue whose jobs belong to 10 tenants, claimed round-robin). Each invocation does 50 operations on a queue of about 1000 waiting jobs; times are per job. |
| `ThroughputBenchmarks` | `FirstRead` and `NextRead` of `GetThroughputAsync(ThroughputRange.LastHour)`: the first read of a process, then the one after it (see [Reading the throughput series](#reading-the-throughput-series)). |
| `CoreBenchmarks` | cron parsing and next occurrences (UTC and a time zone), the scheduler loop's per-cycle occurrence check, and the client's `EnqueueAsync` with payload serialization on in-memory storage. |

Reports: `benchmarks/results/micro/results/*-report-github.md` (Markdown) and `*-report-full.json`. Only the Markdown report is committed: the JSON one (every iteration, about 600 KB) stays local.

### Storage results

`StorageBenchmarks` ran three times per provider, one provider per run, on 2026-12-09 from UTC 02:48 to 04:00 (see [0.4.0](#040) for the method). The 18 reports are in `benchmarks/results/micro/2026-12-08/` (`StorageBenchmarks-PostgreSQL-r1.md` and so on). Before each run the 1-minute load average was between 3.06 and 6.91; during the runs it went from 3.06 to 8.05. Per job, the median of the three runs' means, with the lowest and highest in brackets:

| Provider | `Enqueue` | `Claim` | `ClaimBatch` | `ClaimBatchTenants` | `Complete` | `ClaimAndComplete` |
| --- | --- | --- | --- | --- | --- | --- |
| InMemory | 1.5 µs (1.4-1.5) | 130 µs (126-395) | 116 µs (115-116) | 271 µs (267-274) | 0.6 µs (0.6-0.9) | 118 µs (115-120) |
| SQLite | 224 µs (214-288) | 852 µs (840-921) | 175 µs (172-182) | 256 µs (252-269) | 244 µs (242-249) | 740 µs (727-775) |
| PostgreSQL | 447 µs (403-457) | 1,137 µs (1,103-1,194) | 117 µs (116-118) | 320 µs (317-321) | 755 µs (739-813) | 1,791 µs (1,773-1,807) |
| SQL Server | 3,256 µs (3,148-3,376) | 6,315 µs (6,172-6,508) | 916 µs (725-926) | 1,513 µs (1,436-1,550) | 5,730 µs (5,582-5,823) | 12,420 µs (12,355-12,529) |
| MySQL | 5,764 µs (3,128-5,998) | 8,743 µs (8,171-8,768) | 566 µs (464-687) | 665 µs (599-739) | 6,228 µs (4,721-6,651) | 13,886 µs (13,348-14,717) |
| Redis | 218 µs (217-259) | 322 µs (304-435) | 81 µs (77-87) | 91 µs (79-102) | 198 µs (187-234) | 427 µs (423-438) |

Claiming in batches of 20 costs less per job than claiming one at a time on every provider: 15.4 times less on MySQL, 9.7 on PostgreSQL, 6.9 on SQL Server, 4.9 on SQLite, 4.0 on Redis, and 1.1 in memory. Round-robin between 10 tenants costs 1.1 to 2.7 times a plain batch (Redis 1.1, MySQL 1.2, SQLite 1.5, SQL Server 1.7, InMemory 2.3, PostgreSQL 2.7).

### Reading the throughput series

`ThroughputBenchmarks` times `IJobScheduler.GetThroughputAsync(ThroughputRange.LastHour)`, the read behind the dashboard's throughput chart, on the real clock. `FirstRead` is the first read of a process: one counter read per series and minute, 360 in all. `NextRead` follows it, when the minutes that closed are kept in memory and only the last two are read again (12 counters). Each iteration starts a new service provider, so a new scheduler, after one warm-up round trip to the storage; the counters are empty, as on a new installation. Three runs per provider, one provider per run, on 2026-12-09 from UTC 04:00 to 04:15, the 1-minute load average between 2.37 and 6.39 at the start of the runs. The 15 reports are in `benchmarks/results/micro/2026-12-08/` (`ThroughputBenchmarks-PostgreSQL-r1.md` and so on). Median of the three runs' means (lowest-highest):

| Provider | `FirstRead` | `NextRead` |
| --- | --- | --- |
| SQLite | 29.6 ms (28.4-29.9) | 1.17 ms (1.13-1.19) |
| PostgreSQL | 120.1 ms (117.0-125.0) | 3.93 ms (3.80-4.38) |
| SQL Server | 253.7 ms (249.4-299.3) | 7.54 ms (7.34-8.62) |
| MySQL | 221.8 ms (216.6-227.6) | 6.26 ms (6.23-6.67) |
| Redis | 59.7 ms (58.0-61.2) | 2.06 ms (1.96-2.30) |

The first read costs 25 to 35 times the next one: it is one storage round trip per counter, against a server on the same machine here, so it grows with the network latency to a distant database.

## Load harness

```sh
dotnet run -c Release --project benchmarks/Cronlyn.Benchmarks -- load provider=PostgreSQL nodes=4 jobs=3000 ms=10
```

| Option | Default | Meaning |
| --- | --- | --- |
| `provider` | `PostgreSQL` | `PostgreSQL`, `SQL Server`, `MySQL`, `Redis` or `SQLite` (a new file in the temp folder, WAL mode) |
| `nodes` | 4 | node processes |
| `workers` | 20 | workers per node (`Node.Workers`) |
| `jobs` | 3000 | jobs to run |
| `ms` | 10 | duration of each job |
| `job` | `short` | `short` (no limit), `limited` (`MaxConcurrency = limit`), `keyed` (one at a time per key) |
| `keys`, `limit` | | keys for `keyed` jobs; the limit of `limited` jobs (3) |
| `mode` | `backlog` | `backlog`: enqueue every job, then start the nodes (throughput of a full queue). `live`: start the nodes, then enqueue (latency under load). `fanout`: one fan-out of `jobs` branches into a merge job that takes counts (`FanInOutputs.Counts`, `AllComplete`), then start the nodes, until the merge job runs. |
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

A `fanout` run prints one `FANOUT` line instead, and records nothing: `settled_s`, from the fan-out's enqueue to the start of its merge job; `enqueue_ms`, the time `EnqueueAsync` took to store the branches; `fanin_checks`, the executions of the fan-in check on every node; and `fanin_rows`, the job rows those executions read (the branches read once when the fan-out settles, when the merge job takes outputs or a branch failed). For example, 60,000 branches of 0 ms on SQLite with 2 nodes:

```sh
dotnet run -c Release --project benchmarks/Cronlyn.Benchmarks -- load provider=SQLite mode=fanout nodes=2 jobs=60000 ms=0 timeout=3000
```

### Load results

`load.md` holds one run per row: three rounds of the four providers on 2026-12-09 (UTC 00:53 to 01:01, the third round from 02:43 to 02:48), with `nodes=4 workers=20 jobs=1500 ms=10`, backlog mode, the chaos worker of the 0.4.0 candidate (label `0.4.0`), the order of the providers rotated every round. See [0.4.0](#040) for the run that was repeated. Before each run the 1-minute load average was between 4.44 and 6.79; during the runs it went from 4.44 to 7.03. Medians of the three rounds, jobs/s (lowest-highest):

| Provider | jobs/s | claim calls per run |
| --- | --- | --- |
| PostgreSQL | 2,255.6 (2,152.1-2,318.4) | 264 to 286 |
| SQL Server | 779.2 (742.9-806.9) | 205 to 211 |
| MySQL | 1,009.4 (1,002-1,019) | 204 to 212 |
| Redis | 5,660.4 (5,395.7-5,791.5) | 461 to 521 |

Each run is short (0.3 s on Redis, 0.7 to 2.0 s on the others); within a provider, the fastest run is at most 1.09 times the slowest. No run started a job twice. PostgreSQL's median is 52% above the 0.3.0 session's (1,480.8 jobs/s); SQL Server, MySQL and Redis are within 15% of theirs.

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

**TickerQ is measured at 10.4.0, its last MIT release** (source commit `c6ed1e7`). Since 10.5.0 its releases are under the TickerQ Software License Agreement, source-available and commercial: building with or using 11.6.0, the latest stable, needs a license certificate (Community, Evaluation or a paid subscription), obtained by accepting that agreement. Not accepting it is the project owner's decision, not the benchmark's. 10.4.0 targets .NET 10 and requires EF Core 10 (`[10.0.0, 11.0.0)`), which cannot share a process with the EF Core 11 that Cronlyn's storage uses, so it runs in its own project, `benchmarks/Cronlyn.Benchmarks.TickerQ` (net11.0 like the others, with the EF Core 10 versions set for it alone in `Directory.Packages.props`). `compare lib=TickerQ` does everything it does for the others (the load wait, the fresh database, the load sampling, the recording) and runs that program as a child process for the measurement only: it passes the connection string (`CRONLYN_COMPARE_CONNECTION`) and the scenario, and reads back the result, one JSON line. Both projects compile the same scenario code (`CompareScenarios.cs`: the loops, the probe, the constants), so TickerQ is measured exactly as the others are. The results below were taken when that project targeted net10.0: they record .NET 10 as TickerQ's runtime, the others .NET 11.

### Results

`compare.md` holds every run. They were taken from 2026-12-08 19:09 to 2026-12-09 00:52 UTC: Cronlyn 0.4.0 (commit `7f8c7a3`), Hangfire, Quartz.NET and TickerQ 10.4.0, five rounds of the four libraries, enqueue then latency, the order rotated every round, one run after another, on the machine described in [0.4.0](#040). Before each run the 1-minute load average was under 8 (between 2.71 and 7.44); the harness's own sampling recorded 2.55 to 8.17 during the runs. In the raw files, the candidate's version reads `0.4.0-candidate.7f8c7a3`.

| Scenario | Cronlyn 0.4.0 | Hangfire | Quartz.NET | TickerQ 10.4.0 |
| --- | --- | --- | --- | --- |
| Enqueue 10,000 jobs, jobs/s, median (lowest-highest) | 11,106 (10,721-12,189) | 2,348 (2,263-2,422) | 354 (342-366) | 9,233 (7,632-9,678) |
| Enqueue to start, median latency in ms, median of runs (lowest-highest) | 6.75 (6.29-8.27) | 14.17 (12.51-15.27) | 14.01 (10.44-15.45) | 13.85 (11.98-14.00) |
| Enqueue to start, p95 latency in ms, median of runs (lowest-highest) | 22.7 (15.7-28.4) | 26.2 (22.7-28.8) | 22.4 (21.7-28.0) | 36.8 (35.0-49.4) |

Cronlyn has the highest enqueue median, 20% more than TickerQ (11,106 against 9,233 jobs/s), 4.7 times Hangfire and 31 times Quartz.NET, and its slowest run (10,721) is faster than TickerQ's fastest (9,678). Cronlyn has the lowest median latency, less than half the others' (13.85 to 14.17 ms), and its slowest run (8.27 ms) is faster than the fastest run of every other library (10.44 ms, Quartz.NET). At the 95th percentile, Quartz.NET has the lowest median (22.4 ms) and Cronlyn the next (22.7 ms); Cronlyn's spread there (15.7 to 28.4 ms) overlaps Quartz.NET's and Hangfire's. Every library's median latency is 2.0 to 2.3 times its figure in the 0.3.0 session (2026-12-06), Cronlyn's included. The harness does not profile the libraries, so it does not say why one is faster than another. Results move between sessions with what else runs on the machine: compare figures within one session.

`site/data/benchmarks.json` carries the medians and spreads of this session to the site.
