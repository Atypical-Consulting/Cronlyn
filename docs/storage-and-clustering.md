# Storage and clustering

Cronlyn stores jobs in the database your application already uses. Several instances coordinate through that database (or Redis), with no extra server, and jobs held by a node that disappears are picked up automatically.

## Storage providers

| Provider | Package | Register with |
| --- | --- | --- |
| PostgreSQL | `Cronlyn.EntityFrameworkCore` | `cronlyn.UseEntityFrameworkCore<AppDbContext>()` with a DbContext on Npgsql |
| SQL Server | `Cronlyn.EntityFrameworkCore` | same, with a DbContext on SQL Server |
| SQLite | `Cronlyn.EntityFrameworkCore` | same, with a DbContext on SQLite |
| MySQL | `Cronlyn.EntityFrameworkCore` | same, with a DbContext on MySQL through Oracle's `MySql.EntityFrameworkCore` (Pomelo has no EF Core 11 release yet) |
| Redis | `Cronlyn.Redis` | `cronlyn.UseRedis("localhost:6379")` |
| In memory | `Cronlyn` | `cronlyn.UseInMemory()` |

With every provider except in-memory, a job enqueued before a restart is still pending afterwards and runs. In-memory storage loses everything on restart: use it for tests and single-process tools.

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

Your next EF Core migration creates the Cronlyn tables in the `cronlyn` schema. On SQLite and MySQL, whose EF Core providers do not support schemas, the tables get the prefix `cronlyn_` instead. Cronlyn upgrades come with their table changes, which you pick up with a new migration. This preview adds the `approvals` table (approval requests, queried by state and paged in storage): approval requests created by earlier previews are not carried over, so decide them before you upgrade.

## Enqueue in the same transaction as your data

With the EF Core provider, `IJobScheduler` resolved from the same DI scope as your `DbContext` writes jobs on that DbContext's connection and joins its current transaction. Enqueueing never calls `SaveChanges`, so it does not save your pending changes:

```csharp
await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
db.Orders.Add(order);
await db.SaveChangesAsync(cancellationToken);
await jobs.EnqueueAsync<SendOrderConfirmation>(new OrderConfirmationPayload(order.Id), cancellationToken: cancellationToken);
await transaction.CommitAsync(cancellationToken);
```

If the transaction rolls back, no job exists. Redis has no shared transaction with your database, so this only works with the EF Core provider.

## Retention

```csharp
cronlyn.Retention.Finished = TimeSpan.FromDays(30);
```

A daily cleanup deletes succeeded, skipped, expired and cancelled executions that finished longer ago than the retention period (30 days by default). Dead-lettered executions are kept until someone replays or deletes them.

## Multi-node

Run as many instances as you need: they share the work through the storage. Multi-node needs PostgreSQL, SQL Server, MySQL or Redis; SQLite and in-memory storage are single-node.

- **Distribution.** Jobs are spread across nodes, and each job runs exactly once under normal operation.
- **Polling and heartbeats.** Each node looks for due jobs in the storage every second, so a job enqueued by another application (a client, another node) starts within a second of its due time, and sends a heartbeat at the same pace. A node silent for 60 seconds is marked `Dead`, and the jobs it was running are released and picked up by another node. Change the delay with `cronlyn.Cluster.NodeTimeout`.
- **Restart with the same name.** A node that starts with the `Node.Name` of a node that crashed (a pinned name, such as a pod's stable hostname) releases the jobs left `Running` under that name at once, without waiting for the node timeout: they run again. Give every running node its own name; two live nodes with the same name would release each other's jobs.
- **Lost claims.** A claim can commit in the storage while its answer never reaches the node (a connection cut at commit), leaving the job `Running` on a node that never started it. Every half `NodeTimeout` (30 seconds by default), each node releases the jobs the storage shows `Running` under its name that it is not running; they run again, and the release does not count toward the retry limit.
- **At least once.** A job released from a dead node can run a second time if the node was only slow. Make jobs idempotent; see [Execution and reliability](execution.md).

### Node roles

```csharp
// On worker-1
cronlyn.Node.Roles = ["worker"];

// Anywhere
cronlyn.AddGeneratePdfJob(job => job.RequireRole("worker"));
```

A job that requires a role only runs on nodes with that role. A node with the role `web` never runs `generate-pdf`.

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
