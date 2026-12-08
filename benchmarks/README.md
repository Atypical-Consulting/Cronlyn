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

## 0.3.0

On 2026-12-06 (UTC 00:48 to 02:23), the three tools measured the 0.3.0 candidate, commit `1ad7d98d6626c348000c3fe96a9c3f53e37b0d21`, on a Mac Studio (Apple M1 Max, 10 cores, 64 GB), macOS 27.0.1, .NET 11.0.0, OrbStack (Docker Engine 29.8.2, 10 CPUs and 16 GB for its VM), with an idle Kubernetes cluster running in OrbStack (about 45 containers: the same constant load for every library and every run). It was built in Release with a candidate version, so that its results do not read `0.2.0`, the version in `src/Directory.Build.props` until release-please bumps it:

```sh
dotnet build -c Release benchmarks/Cronlyn.Benchmarks -p:Version=0.3.0-candidate.$(git rev-parse --short HEAD)
```

A driver script ran every run one after another. Before each run it waited until the 1-minute load average was under 8, as the compare harness does, then logged the load at the start and sampled it during the run. From the micro runs on, it also waited for 30 seconds without any other process (anything but the benchmark, `dotnet` and OrbStack) at 80% CPU or more, and excluded and repeated a run during which one reached it. `benchmarks/results/rounds-2026-12-06.log` lists every run with the load at its start and the range sampled during it (`during=`), and every exclusion with its reason:

- A Blender process, not part of the benchmark, started at 01:00:37 and ran in bursts of 150% to 300% CPU for about half an hour. The load runs it overlapped (round 3 on PostgreSQL and SQL Server, then the first repeat on SQL Server) were removed from `load.jsonl` and `load.md` and repeated after it stopped. It also excluded the first micro runs, which is why the micro runs measure one provider per run (about a minute each, instead of 5 for all six).
- Short bursts of other processes (a Node.js process, Time Machine) excluded 8 more micro runs, each repeated.

The compare runs and the kept load runs of the three rounds (UTC 00:48 to 01:00) came before Blender started and before the per-process check was added. Their load stayed between 2.7 and 6.9 and moved smoothly from run to run. Every figure below is the median of the runs with the lowest and the highest run, never a single run.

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

`StorageBenchmarks` ran three times per provider, one provider per run, from UTC 01:32 to 02:09 (see [0.3.0](#030) for the method). The 18 reports are in `benchmarks/results/micro/2026-12-06/` (`StorageBenchmarks-PostgreSQL-r1.md` and so on). Before each run the 1-minute load average was between 1.8 and 3.6; during the runs it went from 1.8 to 4.2. Per job, the median of the three runs' means, with the lowest and highest in brackets:

| Provider | `Enqueue` | `Claim` | `ClaimBatch` | `ClaimBatchTenants` | `Complete` | `ClaimAndComplete` |
| --- | --- | --- | --- | --- | --- | --- |
| InMemory | 1.4 µs (1.3-1.5) | 170 µs (166-254) | 156 µs (155-162) | 237 µs (234-237) | 0.7 µs (0.7-0.8) | 157 µs (156-158) |
| SQLite | 245 µs (212-251) | 799 µs (727-818) | 163 µs (153-177) | 269 µs (260-272) | 249 µs (240-270) | 669 µs (666-694) |
| PostgreSQL | 358 µs (341-396) | 1,040 µs (1,025-1,044) | 116 µs (112-118) | 311 µs (308-313) | 720 µs (718-722) | 1,854 µs (1,740-1,938) |
| SQL Server | 3,120 µs (3,051-3,130) | 5,234 µs (5,188-5,419) | 692 µs (639-749) | 1,293 µs (1,220-1,961) | 4,602 µs (4,466-4,645) | 10,308 µs (9,801-10,534) |
| MySQL | 2,330 µs (2,191-2,369) | 3,588 µs (3,503-3,603) | 417 µs (367-431) | 536 µs (511-538) | 3,594 µs (3,504-3,941) | 6,924 µs (6,431-7,414) |
| Redis | 210 µs (204-213) | 298 µs (290-313) | 78 µs (72-79) | 97 µs (88-100) | 184 µs (179-185) | 413 µs (412-414) |

Claiming in batches of 20 costs less per job than claiming one at a time on every provider: 9.0 times less on PostgreSQL, 8.6 on MySQL, 7.6 on SQL Server, 4.9 on SQLite, 3.8 on Redis, and 1.1 in memory. Round-robin between 10 tenants costs 1.3 to 2.7 times a plain batch (Redis 1.3, MySQL 1.3, InMemory 1.5, SQLite 1.6, SQL Server 1.9, PostgreSQL 2.7).

### Reading the throughput series

`ThroughputBenchmarks` times `IJobScheduler.GetThroughputAsync(ThroughputRange.LastHour)`, the read behind the dashboard's throughput chart, on the real clock. `FirstRead` is the first read of a process: one counter read per series and minute, 360 in all. `NextRead` follows it, when the minutes that closed are kept in memory and only the last two are read again (12 counters). Each iteration starts a new service provider, so a new scheduler, after one warm-up round trip to the storage; the counters are empty, as on a new installation. Three runs per provider, one provider per run, from UTC 02:09 to 02:22, the 1-minute load average between 1.9 and 3.6. The 15 reports are in `benchmarks/results/micro/2026-12-06/` (`ThroughputBenchmarks-PostgreSQL-r1.md` and so on). Median of the three runs' means (lowest-highest):

| Provider | `FirstRead` | `NextRead` |
| --- | --- | --- |
| SQLite | 29.9 ms (29.3-31.9) | 1.36 ms (1.30-1.38) |
| PostgreSQL | 108.1 ms (103.5-108.9) | 3.83 ms (3.16-3.83) |
| SQL Server | 222.6 ms (221.2-230.3) | 6.64 ms (6.47-6.99) |
| MySQL | 203.3 ms (201.0-223.1) | 6.19 ms (5.86-6.89) |
| Redis | 52.7 ms (52.2-53.1) | 1.89 ms (1.85-2.00) |

The first read costs 22 to 34 times the next one: it is one storage round trip per counter, against a server on the same machine here, so it grows with the network latency to a distant database.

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

`load.md` holds one run per row: three rounds of the four providers on 2026-12-06 (UTC 00:58 to 01:01, the repeated runs at 01:05 and 02:22), with `nodes=4 workers=20 jobs=1500 ms=10`, backlog mode, the chaos worker of the 0.3.0 candidate (label `0.3.0`), the order of the providers rotated every round. See [0.3.0](#030) for the runs that were repeated. Before each run the 1-minute load average was between 2.7 and 6.9, and it stayed in that range during the runs. Medians of the three rounds, jobs/s (lowest-highest):

| Provider | jobs/s | claim calls per run |
| --- | --- | --- |
| PostgreSQL | 1,480.8 (1,168.2-1,630.4) | 293 to 393 |
| SQL Server | 721.2 (655.3-783.7) | 193 to 226 |
| MySQL | 883.4 (763-1,113.6) | 201 to 209 |
| Redis | 5,791.5 (5,263.2-5,814) | 403 to 476 |

Each run is short (0.3 s on Redis, 0.9 to 2.3 s on the others), so the spreads are wide: on MySQL the fastest run is 1.5 times the slowest. No run started a job twice.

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

`compare.md` holds every run. They were taken on 2026-12-06 (UTC 00:48 to 00:58): Cronlyn 0.3.0 (commit `1ad7d98`), Hangfire, Quartz.NET and TickerQ 10.4.0, five rounds of the four libraries, enqueue then latency, the order rotated every round, one run after another, on the machine described in [0.3.0](#030). Before each run the 1-minute load average was under 8 (between 3.7 and 6.7); the harness's own sampling recorded 3.6 to 6.8 during the runs. In the raw files, the candidate's version reads `0.3.0-candidate.1ad7d98`.

| Scenario | Cronlyn 0.3.0 | Hangfire | Quartz.NET | TickerQ 10.4.0 |
| --- | --- | --- | --- | --- |
| Enqueue 10,000 jobs, jobs/s, median (lowest-highest) | 11,426 (9,091-12,252) | 2,479 (2,403-2,567) | 396 (379-402) | 9,555 (8,934-10,012) |
| Enqueue to start, median latency in ms, median of runs (lowest-highest) | 2.88 (2.79-3.01) | 7.15 (7.14-7.42) | 6.10 (5.96-6.23) | 6.44 (6.24-6.72) |
| Enqueue to start, p95 latency in ms, median of runs (lowest-highest) | 7.5 (5.9-9.5) | 9.7 (9.3-10.0) | 8.7 (7.9-9.0) | 11.7 (11.3-12.0) |

Cronlyn has the highest enqueue median, 20% more than TickerQ (11,426 against 9,555 jobs/s), 4.6 times Hangfire and 29 times Quartz.NET. Its spread is the widest: its slowest run (9,091) is below TickerQ's fastest (10,012), and its other four runs are above it. Cronlyn has the lowest median latency, and its slowest run (3.01 ms) is faster than the fastest run of every other library (5.96 ms, Quartz.NET). Its 95th percentile has the lowest median too, but the widest spread (5.9 to 9.5 ms), which overlaps Quartz.NET's and Hangfire's. The harness does not profile the libraries, so it does not say why one is faster than another. Results move between sessions with what else runs on the machine: compare figures within one session.

`site/data/benchmarks.json` carries the medians and spreads of this session to the site.
