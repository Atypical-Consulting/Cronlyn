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

The committed `StorageBenchmarks` report was taken on 2026-12-05 on the machine of the comparison below (Mac Studio, Apple M1 Max, 10 cores, macOS 27.0.1, .NET 11.0.0, OrbStack), every provider in one run of 5 minutes, with the 1-minute load average between 2.9 and 4.9. Per job, mean:

| Provider | `Claim` (one per call) | `ClaimBatch` (20 per call) | `ClaimBatchTenants` (20 per call, 10 tenants) |
| --- | --- | --- | --- |
| InMemory | 264 µs | 137 µs | 219 µs |
| SQLite | 477 µs | 133 µs | 264 µs |
| PostgreSQL | 1,349 µs | 146 µs | 1,239 µs |
| SQL Server | 7,386 µs | 821 µs | 3,712 µs |
| MySQL | 4,185 µs | 802 µs | 1,843 µs |
| Redis | 265 µs | 47 µs | 69 µs |

Claiming 20 jobs per call costs a fraction of claiming them one by one on every provider. Round-robin between tenants costs more per job than a plain batch: about 1.5 times on Redis and in memory, 2 to 2.3 times on SQLite and MySQL, 4.5 times on SQL Server and 8.5 times on PostgreSQL, where it stays close to the cost of a single claim. The InMemory `Claim` figure has a wide error (±119 µs); see the report for every error and deviation.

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

`compare.md` holds every run, taken on 2026-12-05 (UTC 2026-12-04 23:40 to 23:49) from commit `33caa6f`, on a Mac Studio (Apple M1 Max, 10 cores, 64 GB), macOS 27.0.1, .NET 11.0.0, OrbStack (Docker Engine 29.8.2, 10 CPUs and 16 GB for its VM), PostgreSQL 17.12. Five rounds, the libraries in a different order each round, one after another. The 1-minute load average stayed between 2.7 and 6.8 during the published runs. One Hangfire latency run reached 8.21 (something else ran for a moment); it is marked excluded in the raw files and was replaced by a sixth run.

| Scenario | Cronlyn | Hangfire | Quartz.NET |
| --- | --- | --- | --- |
| Enqueue 10,000 jobs, jobs/s, median (lowest-highest) | 4,978 (4,793-5,201) | 2,437 (2,294-2,517) | 389 (314-395) |
| Enqueue to start, median latency in ms, median of runs (lowest-highest) | 9.39 (8.59-9.47) | 9.61 (8.66-11.45) | 9.30 (8.12-9.57) |
| Enqueue to start, p95 latency in ms, median of runs | 21.6 | 16.8 | 19.3 |

The median latencies are within half a millisecond of each other and their spreads overlap; this test does not tell them apart. Cronlyn's 95th percentile is the highest of the three. The harness does not profile the libraries, so it does not say why one enqueues faster than another.

`site/data/benchmarks.json` carries these medians and spreads to the site.
