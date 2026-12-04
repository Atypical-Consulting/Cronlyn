# Cronlyn benchmarks

Two tools in one project, `benchmarks/Cronlyn.Benchmarks`, which `dotnet test` builds but never runs:

- **micro**: BenchmarkDotNet micro-benchmarks of the hot paths, per storage provider.
- **load**: end-to-end throughput and latency with N real node processes on one storage, on the real clock.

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
| `StorageBenchmarks` | `Enqueue`, `Claim` (one job per call, `TryAcquireAsync`), `ClaimBatch` (20 jobs per call, `AcquireBatchAsync`, as a node with 20 free workers), `Complete`, `ClaimAndComplete`, `ClaimBatchTenants` (as `ClaimBatch`, in a second queue whose jobs belong to 10 tenants, claimed round-robin; not measured yet: the machine was too loaded when it was added, so no number is published for it). Each invocation does 50 operations on a queue of about 1000 waiting jobs; times are per job. |
| `CoreBenchmarks` | cron parsing and next occurrences (UTC and a time zone), the scheduler loop's per-cycle occurrence check, and the client's `EnqueueAsync` with payload serialization on in-memory storage. |

Reports: `benchmarks/results/micro/results/*-report-github.md` (Markdown) and `*-report-full.json`.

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
| `worker` | the chaos worker | path of the worker executable or `.dll` |
| `timeout` | 600 | seconds to wait for every job to finish |

It measures from the nodes' ledgers (what really ran), not from the storage:

- **jobs/s**: jobs divided by the time from the first start to the last end.
- **latency**: from a job's creation (the timestamp in its Guid v7 id) to the start of its first execution; meaningful in `live` mode.
- **claim calls**, **claim avg/p99**: the nodes' successful claim calls and their duration (lock waits included).
- **duplicates**: jobs started more than once (0 without faults).

Each run appends one JSON line to `benchmarks/results/load.jsonl` and one row to `benchmarks/results/load.md`.

The committed `load.md` holds one run per row, taken one after another on 2026-12-04 on a 10-core Apple Silicon Mac (macOS 27, .NET 11, OrbStack). Each pair puts `before` (the commit before batch claiming, run as `worker=` from a build of that commit) next to `after`. The 1-minute load average stayed between 4.8 and 6.7 during these runs. Redis's two runs last under half a second each, too short to tell apart.

### Measuring another scheduler

The harness drives any worker that speaks the chaos worker's protocol (`tests/Cronlyn.Chaos.Worker/Program.cs`). Every option is `key=value`, and `provider` and `conn` (the connection string) are always given:

- `init [rcsi=1]`: create the tables (or empty the Redis database); print `INIT`.
- `enqueue count= ms= job= keys= parallel=`: enqueue `count` jobs as a client; print `ENQUEUED <count> <elapsed ms> <errors>`.
- `run node= workers= ledger= [limit=]`: run a node until SIGTERM; print `READY` once started. For every execution, append to `<ledger>/<node>.log` one line per event, `S|E|C <jobId> <attempt> <node> <unix ms> <jobName> <key|->` (start, end, cancelled), flushed per line. The job id's first 12 hex digits must be its creation time in Unix milliseconds (a Guid v7 in `N` format) for the latency figures. Optionally print `STATS acquire hit=<n> avg=<ms> p50=<ms> p99=<ms> max=<ms> ...` before exiting.

Then pass `worker=/path/to/worker.dll label=other-scheduler`.
