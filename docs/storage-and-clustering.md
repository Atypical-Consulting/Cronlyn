# Storage and clustering

Cronlyn stores jobs in the database your application already uses. Several instances coordinate through that database (or Redis), with no extra server, and jobs held by a node that disappears are picked up automatically.

## Storage providers

| Provider | Package | Register with |
| --- | --- | --- |
| PostgreSQL | `Cronlyn.EntityFrameworkCore` | `cronlyn.UseEntityFrameworkCore<AppDbContext>()` with a DbContext on Npgsql |
| SQL Server | `Cronlyn.EntityFrameworkCore` | same, with a DbContext on SQL Server |
| SQLite | `Cronlyn.EntityFrameworkCore` | same, with a DbContext on SQLite |
| MySQL | `Cronlyn.EntityFrameworkCore` | same, with a DbContext on MySQL through Oracle's `MySql.EntityFrameworkCore` (Pomelo has no EF Core 11 release yet). Its license is `GPL-2.0-only WITH Universal-FOSS-exception-1.0`, which NuGet asks you to accept, and on .NET 11 it is a prerelease (`11.0.0-preview`) |
| Redis | `Cronlyn.Redis` | `cronlyn.UseRedis("localhost:6379")`; a cluster, Sentinel and TLS too, see [below](#redis-cluster-sentinel-and-tls) |
| In memory | `Cronlyn` | `cronlyn.UseInMemory()` |

With every provider except in-memory, a job enqueued before a restart is still pending afterwards and runs. In-memory storage loses everything on restart: use it for tests and single-process tools.

The storage layer itself is internal: these providers are the only ones, and an application reads jobs through `IJobScheduler` (`GetJobAsync`, `QueryJobsAsync`), never through the storage.

## Redis Cluster, Sentinel and TLS

`UseRedis` takes a [StackExchange.Redis configuration string](https://stackexchange.github.io/StackExchange.Redis/Configuration), so every topology it supports works:

```csharp
// Redis Cluster: list some of its nodes, the client discovers the others.
cronlyn.UseRedis("redis-1:6379,redis-2:6379,redis-3:6379");

// Sentinel: list the Sentinels and name the monitored primary; failovers are followed.
cronlyn.UseRedis("sentinel-1:26379,sentinel-2:26379,serviceName=mymaster");

// TLS with a password (managed services such as Azure Cache for Redis or Amazon ElastiCache).
cronlyn.UseRedis("cache.example.com:6380,ssl=true,password=" + builder.Configuration["Redis:Password"]);
```

For what a string cannot hold, pass `ConfigurationOptions` built in code, for example to trust the private certificate authority that signed the server's certificate:

```csharp
var options = StackExchange.Redis.ConfigurationOptions.Parse("redis.internal:6380,ssl=true,password=" + builder.Configuration["Redis:Password"]);
options.TrustIssuer("/etc/ssl/redis-ca.crt");
cronlyn.UseRedis(options);
```

Every Cronlyn key starts with `{cronlyn}:`. The braces are a Redis hash tag: on a cluster all the keys live in one hash slot, so the Lua scripts behind each atomic operation (enqueue, claim, complete, cancel), which touch several keys, run on one node as one command. Cronlyn passes that prefix as each script's key, so the client sends the script to the node that owns the slot, and follows it when the slot moves.

The trade-off: on a cluster, Cronlyn's data sits on one primary and its replicas. The cluster gives Cronlyn failover, not more capacity; share the cluster with your other data, or give Cronlyn a small primary of its own. A Redis Cluster has a single database, so do not use `defaultDatabase` with it.

The API's [event stream](api.md#event-stream) reads the sorted set `{cronlyn}:changes`: each script that starts or ends an attempt, or finishes a job without one (cancelled, skipped, expired), adds the change to it, scored by its time in milliseconds, in the same script, so the index never disagrees with the job. Retention removes a job's entries when it deletes the job.

Redis keeps, for each recurring job, the set of its waiting (scheduled or enqueued) jobs, which a [`CancelPrevious`](scheduling.md#overlapping-runs) occurrence cancels. 0.1 kept no such set: a storage 0.1 wrote goes through a 0.2 node, which adds the waiting jobs 0.1 wrote to those sets and converts its recurring jobs at start, before 0.3; see [Upgrading](upgrading.md#from-02-to-03).

After upgrading from 0.1, jobs already waiting appear in the `cronlyn.queue.*` gauges once they change state: the per-queue index those gauges read is kept from 0.2 on, and is not rebuilt for older jobs.

## EF Core migrations

```csharp
public sealed class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyCronlynConfiguration();
    }
}
```

Your next EF Core migration creates the Cronlyn tables in the `cronlyn` schema. On SQLite and MySQL, whose EF Core providers do not support schemas, the tables get the prefix `cronlyn_` instead.

To use another schema (`ops`, `infra`, `scheduler`), pass it: `modelBuilder.ApplyCronlynConfiguration("ops")` puts the tables in `ops.jobs`, `ops.attempts` and so on. On SQLite and MySQL the name becomes the prefix: `ops_jobs`, `ops_attempts`. The name is an identifier (letters, digits and underscores, starting with a letter or an underscore); anything else, a blank name included, throws an `ArgumentException` naming `schema` when the model is built, before any migration. Changing the schema of an existing database is an ordinary model change: the next migration creates the new schema and renames the tables into it. Stop every node before you apply it, and start them on the version of your application whose model has the new name.

Cronlyn upgrades come with their table changes, which you pick up with a new migration. What each version changes in the tables, and what to run, is in [Upgrading](upgrading.md).

Tags are stored in the `job_tags` table (one row per [tag](jobs.md#tags), indexed by key and value, so a search by tag reads only the matching jobs) and in the `Tags` column of `jobs` (a JSON copy of the job's tags, read with the job). Tags compare exactly, case included: on SQL Server and MySQL, whose default collations ignore case, the key and value columns of `job_tags` get a binary collation (`Latin1_General_100_BIN2`, `utf8mb4_bin`), so `order=A1` and `order=a1` are two tags.

The migration also creates the indexes the nodes' queries need. The one that matters most is on `jobs (State, Queue, DueAt, Id)`: a node reads the jobs it can claim straight from it, already in claim order, so claiming stays fast however many jobs wait. The [queue gauges](observability.md#metrics) read the same index range, the waiting jobs only. The others serve the dashboard's lists (`CreatedAt`, `JobName`), retention (`State, FinishedAt`), dead-node release (`NodeId, State`), overlap checks (`RecurringJobName, State`), tag searches (`job_tags (Key, Value, JobId)`, one lookup per tag) and the API's [event stream](api.md#event-stream) (`jobs (FinishedAt)`, `attempts (StartedAt)`, `attempts (FinishedAt)`). Concurrency limits use one row per limited job name in the `locks` table, created by the first claim of that job.

The 0.2 migration changes two tables for [several recurring jobs per job](scheduling.md#recurring-jobs-and-their-names) and [overlap policies](scheduling.md#overlapping-runs):

- `recurring_jobs` gets the job type (`JobName`), the schedule as one JSON column (`Schedule`), its origin (`Source`, `SeedFingerprint`), the pause details (`PauseReason`, `PausedBy`, `PausedAt`), the next due time (`NextDueAt`), the occurrence a node has claimed and not stored yet (`PendingOccurrence`, `PendingSince`), the occurrence count (`OccurrenceCount`) and a `Revision` for compare-and-set updates, with an index on `(IsPaused, NextDueAt)` for the due recurring jobs and one on `PendingSince` for the claims to take over.
- `jobs` gets an `Overlap` column, the policy each occurrence was enqueued with. A job enqueued with `BufferOne` or `CancelPrevious` is claimed under its recurring job's row in the `locks` table (named `recurring/` and the recurring job's name, created by its first claim), only while no job of that recurring job is `Running`, so two nodes never run two of them at once. `locks.Name` grows to 250 characters to hold those names.

The 0.1 columns `Cron`, `TimeZone`, `CodeCron` and `CodeTimeZone` stayed, nullable, through 0.2, and nothing was converted by the migration itself: 0.2 read a recurring job 0.1 wrote from them and its first write stored the schedule as JSON and emptied them. The 0.3 migration drops them, so a database 0.1 wrote is started once on 0.2 before 0.3; see [Upgrading](upgrading.md#from-02-to-03).

## Register the DbContext

Register the DbContext that holds the Cronlyn tables with `AddDbContextPool`:

```csharp
builder.Services.AddDbContextPool<AppDbContext>(o => o.UseNpgsql(builder.Configuration.GetConnectionString("app")));
```

Each DI scope leases a DbContext from the pool and gives it back when the scope ends. Without pooling, every scope, so every enqueue from a request, builds a new DbContext and its options, which can cost more CPU than the enqueue itself. `AddDbContext` still works, with the same behaviour, on every provider.

Pooling is allowed when:

- the DbContext's constructor takes only its `DbContextOptions`;
- nothing scoped (the current user, a tenant) is injected into the DbContext or kept in its fields, since a pooled instance serves many requests.

If your DbContext needs scoped services, keep `AddDbContext`. Cronlyn keeps nothing on the DbContext between calls: it tracks no entity except the jobs you add with `AddToDbContextAsync`, never calls `SaveChanges` and keeps no field on the instance. When a scope ends, EF Core resets the instance before reuse: a transaction you left open is rolled back, so the jobs enqueued in it never exist.

A DbContext runs one command at a time, so the Cronlyn calls made at once in one scope, such as the dashboard's sidebar and page, which load together, take turns on it.

## Enqueue in the same transaction as your data

With the EF Core provider, `IJobScheduler` resolved from the same DI scope as your `DbContext` writes jobs on that DbContext's connection and joins its current transaction. Enqueueing never calls `SaveChanges`, so it does not save your pending changes:

```csharp
await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
db.Orders.Add(order);
await db.SaveChangesAsync(cancellationToken);
await jobs.EnqueueAsync<SendOrderConfirmation>(new OrderConfirmationPayload(order.Id), cancellationToken: cancellationToken);
await transaction.CommitAsync(cancellationToken);
```

If the transaction rolls back, no job exists. This works the same with `AddDbContextPool` and `AddDbContext`. Redis has no shared transaction with your database, so this only works with the EF Core provider.

**Without a transaction, `EnqueueAsync` stores the job at once.** The job can then run before your `SaveChanges`, and it still runs if `SaveChanges` fails. If you open no transaction, add the job to the DbContext instead.

### Enqueue with SaveChanges

`AddToDbContextAsync` adds the job to the DbContext of the scope, as `db.Orders.Add` adds an order, and stores nothing. Your next `SaveChanges` stores both, or neither:

```csharp
db.Orders.Add(order);
await jobs.AddToDbContextAsync<SendOrderConfirmation>(new OrderConfirmationPayload(order.Id), cancellationToken: cancellationToken);
await db.SaveChangesAsync(cancellationToken);
```

- **The payload is serialized at the call.** A key the database generates does not exist before `SaveChanges`: `order.Id` would be 0 in the job. Give the order a key your application creates, such as `Guid.CreateVersion7()`, or use a transaction as above.
- **A node starts the job within a second** of `SaveChanges`, at its next poll. `EnqueueAsync` starts it at once when a worker of the same process is free.
- **Plain jobs only.** `IdempotencyKey` and `Tenant` are refused with `CRN-INVALID-REQUEST`: Cronlyn has to read the storage before it writes them. The other options (queue, time to live, tags, calendars) work.
- The storage has to be the EF Core provider. The others refuse the call with `CRN-INVALID-REQUEST`, and the [HTTP client](api.md) with `NotSupportedException`.

## Retention

```csharp
cronlyn.Retention = TimeSpan.FromDays(30);
```

A daily cleanup deletes succeeded, skipped, expired and cancelled executions that finished longer ago than the retention period (30 days by default). Dead-lettered executions are kept until someone replays or deletes them.

A job type can keep its finished executions for a period of its own, shorter or longer than the global one:

```csharp
cronlyn.AddChargeOrderJob(job => job.Retention = TimeSpan.FromDays(2));
```

The cleanup deletes the executions of that job type once they finished longer ago than its `Retention`, and those of every other job type after `cronlyn.Retention`. Dead-lettered executions are kept whatever the retention. A `Retention` of zero or less stops the app at startup with `<job name>: Retention must be more than zero`. `list_job_types` and `GET /v1/job-types` report each job type's `retention` (null when it follows the global one). The cleanup reads the existing `(State, FinishedAt)` index and the job name.

The same cleanup deletes the state of what finished with them. A [workflow](workflows.md#durable-workflows-cronlynworkflows) run that succeeded is deleted with its step results, approval ids and event waiters once it finished longer ago than the retention period; until then `WorkflowClient.GetAsync` still returns it. A run that failed is kept, like its dead-lettered job, until it is replayed. A [fan-out](workflows.md#fan-out-and-fan-in)'s status is deleted the same way once it succeeded, failed or was cancelled; `FanOutScheduler.GetAsync` then returns null. A published workflow event is kept for the retention period after it is published, and deleted by a cleanup after that.

The [throughput](observability.md#throughput) counters expire after 2 hours (per minute), 2 days (per hour) and 8 days (per day), and the same daily cleanup removes them, so an expired counter stays in the storage for up to the retention period. Only the buckets a node wrote a count to are stored: reading an empty bucket stores nothing.

## Multi-node

Run as many instances as you need: they share the work through the storage. Multi-node needs PostgreSQL, SQL Server, MySQL or Redis; SQLite and in-memory storage are single-node.

[![Every second, node A sends a heartbeat and claims due jobs, locking the rows it claims; node B claims at the same time and skips the rows A is claiming. When A sends no heartbeat for 60 seconds, B marks A Dead and releases its jobs, which are Enqueued again; B claims the released job and runs it again.](images/multi-node.svg)](images/multi-node.svg)

- **Distribution.** Jobs are spread across nodes, and each job runs exactly once under normal operation.
- **Polling and heartbeats.** Each node looks for due jobs in the storage every second, so a job enqueued by another application (a client, another node) starts within a second of its due time, and sends a heartbeat at the same pace; the first one is written before the host's start returns, so a started node is listed (dashboard, `DiagnoseAsync`) at once. A node silent for 60 seconds is marked `Dead`, and the jobs it was running are released and picked up by another node. Change the delay with `cronlyn.NodeTimeout`. A long cycle (the daily cleanup of a large table, many recurring occurrences, a slow claim) does not silence a node: a timer outside the cycle heartbeats every quarter of `NodeTimeout` (15 seconds) whenever the cycle has not.
- **Clocks can differ.** A node never compares another node's heartbeat with its own clock. It measures, with its own clock, how long that heartbeat has not changed, so nodes whose clocks are minutes apart do not mark each other `Dead`. A node that has just started, or that was itself silent for more than half of `NodeTimeout`, therefore observes the others for a whole `NodeTimeout` before it judges them. Keep the clocks synchronised (NTP) all the same: due times, recurring occurrences and expirations are read on the clock of the node that handles them, so a node whose clock is ahead starts jobs early.
- **Restart with the same name.** A node that starts with the `Node.Name` of a node that crashed (a pinned name, such as a pod's stable hostname) releases the jobs left `Running` under that name at once, without waiting for the node timeout: they run again. Give every running node its own name; two live nodes with the same name would release each other's jobs.
- **Lost claims.** A claim can commit in the storage while its answer never reaches the node (a connection cut at commit), leaving the job `Running` on a node that never started it. Every half `NodeTimeout` (30 seconds by default), each node releases the jobs the storage shows `Running` under its name that it is not running; they run again, and the release does not count toward the retry limit. A node that stops gracefully releases them too before it is marked `Stopped`, since no other node releases the jobs of a stopped node.
- **At least once.** A job released from a dead node can run a second time if the node was only slow. Make jobs idempotent; see [Execution and reliability](execution.md).
- **Claims in batches.** A node claims as many due jobs as it has free workers in one transaction (one script on Redis), and nodes never wait for each other: each one locks the jobs it claims and skips those another node is claiming (`FOR UPDATE SKIP LOCKED` on PostgreSQL and MySQL, `UPDLOCK, READPAST` on SQL Server, one Lua script on Redis). Jobs with a concurrency limit are claimed by one node at a time per job name, so the limit holds across nodes.
- **Key races stay out of your logs.** Two nodes can store the same thing at once: the same recurring occurrence, idempotency key, recurring job or lock. The second insert hits the unique key and Cronlyn takes it as "already there". On EF Core, that insert goes to the connection directly, so EF Core does not log it as `Failed executing DbCommand` and your `DbCommandInterceptor`s do not see it. An insert that fails for any other reason (a value longer than its column, a lost connection) runs once more through EF Core, which logs it as an error as usual.

### The current node

`ICronlynNode`, registered by `AddCronlyn`, describes the scheduler of this process, where `IJobScheduler.GetNodesAsync` lists every node from the storage:

- `NodeId` is the `Node.Name` the node writes to storage, available as soon as the container is built.
- `IsRunning` is `true` from the end of the host's start until the node begins to stop; unlike a `GetNodesAsync` entry, which reads `Active` until the node timeout passes, it answers for this process at once.
- `StopAsync` stops this node alone, as the host's shutdown does; see [Stop a node in a test](testing.md#stop-a-node-in-a-test).

`AddCronlynClient` has no node: it does not register `ICronlynNode`.

### Database settings for several nodes

- **MySQL** 8.0 or later: claims use `SKIP LOCKED`.
- **SQL Server**: turn on read committed snapshot isolation, so the dashboard and the nodes' other queries read the last committed version of a row instead of waiting for the claims and completions that are writing it. Claims lock their rows whatever this setting.

  ```sql
  ALTER DATABASE [YourDatabase] SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE;
  ```

- **PostgreSQL**: nothing to change. Size the connection pool for the workers: each running job's completion and each node's polling cycle take a connection for a few milliseconds.

### Node roles

```csharp
// On worker-1
cronlyn.Node.Roles = ["worker"];

// Anywhere
cronlyn.AddGeneratePdfJob(job => job.RequireRole("worker"));
```

A job that requires a role only runs on nodes with that role. A node with the role `web` never runs `generate-pdf`.

### Queues per node

```csharp
cronlyn.Queues = ["critical", "default", "bulk"]; // priority, on every node
cronlyn.Node.Queues = ["bulk"];                    // this node claims "bulk" only
```

A node with `Node.Queues` claims jobs from those queues only, still in the priority order of `cronlyn.Queues`: the list says which queues the node serves, never in which order. Without it (the default), a node claims from every queue it knows. An empty list stops the app at startup: a node that runs no job is a [client](#client-mode). Each node's queues are listed in the dashboard and by the MCP tool `list_nodes`, and the diagnosis reports `NoLiveNode` when no live node claims a waiting job's queue.

Roles and queues answer different questions. A role is what a job needs from a node (a GPU, access to a network zone): set it on the job. A queue per node splits capacity (these nodes serve bulk imports, those serve the API's quick jobs): set it on the node.

### Client mode

An application that only enqueues jobs, such as a public API that hands work to worker services, registers Cronlyn in client mode:

```csharp
builder.Services.AddCronlynClient(cronlyn =>
{
    cronlyn.UseEntityFrameworkCore<AppDbContext>();
    cronlyn.AddGeneratePdfJob();
});
```

The client stores jobs and never runs them itself.

A client can also go through a node's [HTTP API](api.md#remote-client) instead of the database, so it holds no storage credentials:

```csharp
builder.Services.AddCronlynClient(cronlyn =>
{
    cronlyn.UseApi(new Uri("https://jobs.example.com/cronlyn/api"), api => api.ApiKey = builder.Configuration["Cronlyn:ApiKey"]);
    cronlyn.AddGeneratePdfJob();
});
```
