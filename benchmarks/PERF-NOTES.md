# Performance track: SQL Server and MySQL load throughput

Working notes to pick the performance work up where it stopped. They are not product documentation and are not published on the site; the published figures stay in [README.md](README.md) and `results/`.

## Goal and metric

Raise multi-node throughput on SQL Server and MySQL, where Cronlyn trailed PostgreSQL by a factor of two to three in the 0.4.0 load runs.

- **Score:** the geometric mean of the SQL Server and MySQL medians of `JobsPerSecond` from the load harness, `load provider=<p> nodes=4 workers=20 jobs=1500 ms=10`. Higher is better.
- **Invalid run:** any `Duplicates > 0`. Exactly-once claims come before speed.
- **Eval script:** [`perf/eval_load.py`](perf/eval_load.py). It builds `benchmarks/Cronlyn.Benchmarks` in Release in the worktree it is given, waits for a quiet machine before every run (1-minute load under 8 for 30 s, no foreign process at 80% CPU or more, the benchmark's own child processes excepted), repeats a run during which a foreign process showed up, reverts the harness's appends to `results/load.*`, and prints one line per run, then `score: <geo-mean>`. A lock in the temp folder keeps two measurements from overlapping.

```sh
python3 -I benchmarks/perf/eval_load.py <worktree> 1    # screen: one run per provider
python3 -I benchmarks/perf/eval_load.py <worktree> 3    # confirm: median of 3
python3 -I benchmarks/perf/eval_load.py <worktree> 3 'PostgreSQL,SQL Server,MySQL,Redis'   # regression check
```

- **Noise:** runs vary by about 10% on this machine (trunk SQL Server 650–807 jobs/s over 3 runs). One run is a screen, never a verdict: confirm with 3, and trust a change when its runs do not overlap the baseline's.
- **SQL Server runs emulated.** `mssql/server:2022` is an x86 image; on the arm64 Mac it runs under emulation, so every server-side cost (compiles, log writes) is inflated. Relative gains hold; absolute SQL Server figures are not comparable with a native server.

## Where the time goes (December 2026 analysis)

- Claims are serialized per node (`_cycleLock`, `src/Cronlyn/Engine/CronlynHostedService.cs`), so the claim's latency is the throughput ceiling: on SQL Server a node spent about 52 claims × 32 ms, nearly the whole 1.9 s run.
- Each claim and each completion was a client-driven transaction: 3 round trips on PostgreSQL, 4 on SQL Server (SqlClient sends BEGIN on its own), 5 on MySQL (Oracle's MySql.Data sends the isolation level and BEGIN separately).
- `ClaimAsync` built one SQL text per batch size, so SQL Server compiled a plan per size; on cold ~2 s runs that showed as a p99 of 230–318 ms.
- Without read committed snapshot, the expiry read and the heartbeat's cancelled-jobs read took shared locks inside the serialized cycle.

## What changed (branch `perf/sql-load-round-trips`)

All in `src/Cronlyn.EntityFrameworkCore/EntityFrameworkCoreJobStorage.cs`; no public API, schema or index change.

1. **Stable claim SQL text** (`perf(efcore): keep the claim SQL text stable across batch sizes`). The claim's key list is padded to the next power of two (at most 100) by repeating its last key, and the attempt INSERT reads its values from the rows just updated (`INSERT ... SELECT`), so one text serves each padded size and a claim sends about 100 parameters instead of about 1,200. On SQL Server, the expiry candidates and the heartbeat's cancelled-jobs read use `READPAST`.
2. **One-command completion** (`perf(efcore): complete a plain attempt in one round trip`). A completion without follow-up jobs, attempt metadata or a caller transaction sends both fenced UPDATEs as one command: an `XACT_ABORT` batch on SQL Server (reset afterwards), a multi-table UPDATE on MySQL, a CTE on PostgreSQL. Every other completion takes the old path.

Measured with the eval script, 3 runs each, 2026-12-09, the same session:

| Branch | SQL Server jobs/s | MySQL jobs/s | Score |
| --- | --- | --- | --- |
| trunk (`origin/main` at 89e0f10) | 749.6 (650–807) | 972.8 (843–1,041) | 853.9 |
| stable claim text alone | 727.1 (668–877) | 1,090.9 (1,073–1,115) | 890.6 |
| **both changes** | **1,153.8 (1,079–1,172)** | **1,115.2 (1,109–1,295)** | **1,134.3 (+33%)** |

Each change alone moved little; together they compound on SQL Server (+54%), and every run of the pair is above every trunk run. Duplicates: 0 in every run.

**Not measured yet:** PostgreSQL and Redis with these changes (the PostgreSQL claim and completion SQL changed too). The machine's Docker VM failed after a reboot before the regression check could run. Run the regression check above before merging to main.

## Open leads, in the order to try them

1. **One-command claim** (branch `arbor/exp/sql-load/1.2`, commits `5f815f2`, `0e0c6b6`, on top of the two changes). In the plain case (one queue, no limited names, no BufferOne/CancelPrevious, no required roles) the claim opens and ends its transaction in SQL: one batch on SQL Server, two commands on MySQL. One run: SQL Server 1,015.6, MySQL 1,374.9 (claim time 22.1 → 15.3 ms), score 1,181.7; a second, interrupted confirmation gave SQL Server 1,010.1. Confirm with 3 runs against the pair above: MySQL gains, SQL Server may not. It updates the statement lists in `tests/Cronlyn.Storage.Tests/RoundTripTests.cs` and carries a known limit (on MySQL the commit travels with the claim, so its count check would fire after the commit).
2. **SQL Server's p99 (about 230 ms) has not moved for any change.** Look at server-side waits: plan compiles still left, lock waits, read committed snapshot (the harness can turn it on with `rcsi=1`), and an index on `ExpiresAt` (a schema change: ask first).
3. **Completion group commit:** a per-node writer that drains pending completions into one transaction, each still fenced by its lease. It amortizes one durable commit per job (two fsyncs on MySQL with the binlog), but needs a batch completion call on `IJobStorage`, so it is a public API change.
4. **The claim lock itself:** claims are serialized per node; overlapping a claim with the previous batch's completions, or claiming ahead, would lift the ceiling that every change above only lowers.

## How the work was run

With the [Arbor](https://github.com/RUC-NLPIR/Arbor) skill suite (`/arbor-research-agent`): an idea tree, one git worktree per idea, executors that implement, test (`tests/Cronlyn.Tests`, `tests/Cronlyn.Storage.Tests`) and measure with the eval script, merges into a working trunk (`arbor/trunk/sql-load`) only after a 3-run confirmation. The session state lives in `.arbor/` (local, not committed). To resume, start a new run with the contract above and the open leads as the first ideas, from the branch that holds the merged changes.
