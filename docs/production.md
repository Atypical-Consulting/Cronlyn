# Production checklist

Go through this page before the first deploy, and again when you add nodes. Each item names the setting, its default, and the page that explains it. The defaults are safe for a first run on one machine; most items below are about more nodes, more traffic or more people.

## Storage

- **Pick a storage that fits the number of nodes.** SQLite and in-memory storage are single-node. Several nodes need PostgreSQL, SQL Server, MySQL or Redis; see [Storage providers](storage-and-clustering.md#storage-providers).
- **Apply the EF Core migration with each upgrade.** Cronlyn's tables change between releases, and you pick the changes up with a new migration of your DbContext; see [EF Core migrations](storage-and-clustering.md#ef-core-migrations) and [Upgrading](upgrading.md).
- **Register the DbContext with `AddDbContextPool`**, unless it needs scoped services; see [Register the DbContext](storage-and-clustering.md#register-the-dbcontext).
- **SQL Server: turn on read committed snapshot isolation**, so reads do not wait for claims. **MySQL**: 8.0 or later. **PostgreSQL**: size the connection pool for the workers. See [Database settings for several nodes](storage-and-clustering.md#database-settings-for-several-nodes).
- **Redis: pass the full configuration string**, with TLS, Sentinel or Cluster as your deployment needs; see [Redis Cluster, Sentinel and TLS](storage-and-clustering.md#redis-cluster-sentinel-and-tls).
- **Set the retention.** Finished executions are kept 30 days (`cronlyn.Retention`); dead-lettered ones stay until someone replays or deletes them. See [Retention](storage-and-clustering.md#retention).

## Nodes

- **Give every node its own `Node.Name`.** A node that starts with the name of another releases the jobs left `Running` under that name. A pinned name, such as a pod's stable hostname, is fine as long as two live nodes never share it. See [Multi-node](storage-and-clustering.md#multi-node).
- **Size the workers.** `cronlyn.Node.Workers` defaults to 5 per processor, at most 20. Each running job holds one.
- **Split the work if needed.** Use [node roles](storage-and-clustering.md#node-roles) to keep heavy jobs off web nodes, and [queues per node](storage-and-clustering.md#queues-per-node) to dedicate nodes to a queue. An application that only enqueues runs in [client mode](storage-and-clustering.md#client-mode).
- **Know the dead-node delay.** A node silent for 60 seconds (`cronlyn.NodeTimeout`) is marked `Dead` and its jobs run again elsewhere. The other nodes measure that delay from when they last saw its heartbeat change, so if every node restarts at once, it counts from their start. A shorter delay recovers faster and risks releasing the jobs of a node that is only slow.
- **Report this node from a status endpoint.** `ICronlynNode.IsRunning` and `NodeId` answer for this process; `GetNodesAsync` lists every node, and reads a node whose scheduler died as `Active` until the dead-node delay passes. See [The current node](storage-and-clustering.md#the-current-node).
- **Give jobs time to finish on shutdown.** Running jobs get the host's `HostOptions.ShutdownTimeout`, then are cancelled and released to another node. Raise it if your jobs run longer than the default; see [Graceful shutdown](execution.md#graceful-shutdown).

## Jobs

- **Make every job idempotent.** The guarantee is at least once: a job released from a dead node can run again. Use [idempotency keys](execution.md#idempotency-keys) against double enqueues, and design the job itself to tolerate a second run. See [Execution and reliability](execution.md).
- **Set a timeout on jobs that call the network**, and pass the `CancellationToken` to every async call; analyzer `CRN020` points at the calls that do not. See [Timeouts](execution.md#timeouts).
- **Review the retry policy.** The default is 5 attempts, exponential from 2 seconds with ±20% jitter, every exception retried. Mark the exceptions that cannot succeed with `DoNotRetry<T>()`, so they dead-letter at once; see [Retries](execution.md#retries).
- **Give every recurring schedule a time zone.** Without one, it runs in UTC; see [Time zones and daylight saving time](scheduling.md#time-zones-and-daylight-saving-time).
- **Choose the misfire and overlap policies.** By default a downtime gets one catch-up run, none when an occurrence is due within the threshold (`RunOnce`), and an occurrence that finds the previous run still going is skipped (`Skip`); see [Misfires](scheduling.md#misfires) and [Overlapping runs](scheduling.md#overlapping-runs).
- **Limit what calls a scarce resource** with [concurrency limits](execution.md#concurrency-limits) and [rate limits](execution.md#rate-limits).

## Security

- **Configure `AddSecurity` before the dashboard leaves the machine.** Without it, the dashboard answers local requests only, and the MCP endpoint and the HTTP API give any authenticated caller read access. With it, nothing is implicit: map each role, scope, claim or API key to its permissions. See [Security](security.md).
- **Sign operators in**, with your app's authentication or the [OpenID Connect preset](security.md#openid-connect-sign-in-for-the-dashboard).
- **Keep secrets out of source code.** API keys are stored as their SHA-256 in configuration ([API keys](security.md#api-keys)); alert webhook URLs come from configuration or a secret store ([Webhook URLs are secrets](alerts.md#webhook-urls-are-secrets)).
- **For agents and automation**, list the job types they may schedule (`s.ExposeJobs`), cap their changes (`s.MaxChangesPerMinute`), and hold destructive actions for [human approval](mcp.md#human-approval) (`s.RequireApproval`). See [Agents and automation](security.md#agents-and-automation).
- **Decide who sees payloads.** By default only users with `jobs:write` see them, secrets redacted; see [Payloads](security.md#payloads).

## Monitoring

- **Add the health checks**: `builder.Services.AddHealthChecks().AddCronlyn()` reports the storage, and `RequireSuccessWithin` adds a check per job that must succeed regularly. See [Health checks](observability.md#health-checks).
- **Export the traces and metrics** to your OpenTelemetry backend. `cronlyn.jobs.start_delay` and `cronlyn.queue.oldest_due_age` say whether jobs wait for a worker, `cronlyn.jobs.failed` and `cronlyn.jobs.misfired` whether they fail or are dropped. See [Metrics](observability.md#metrics).
- **Register an alert channel** and send a test before you rely on it. Without a channel, nothing alerts. See [Alerts](alerts.md).
- **Bookmark the diagnosis.** When a job does not run, `DiagnoseAsync`, the dashboard's **Why it does not run** panel and the MCP tool `diagnose_job` say why; see [Troubleshooting](troubleshooting.md).
