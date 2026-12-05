# Cronlyn: notes for coding assistants

Cronlyn is a job scheduler for .NET 10 and .NET 11. Jobs are registered by a source generator (no reflection), stored in your EF Core DbContext, Redis or memory, and run at least once. Full docs for this version sit next to this file, in `docs/` (start with `docs/llms.txt`, one line per page; error codes, analyzers and defaults are in `docs/reference.md`). Online: <https://atypical-consulting.github.io/Cronlyn/llms.txt>.

## Define a job

```csharp
public sealed record WelcomeEmailPayload(int UserId);

[CronlynJob("send-welcome-email")]                 // stable name: storage, dashboard, metrics, MCP
public sealed class SendWelcomeEmail(IEmailSender email) : IJob<WelcomeEmailPayload>
{
    public Task ExecuteAsync(WelcomeEmailPayload payload, JobContext context, CancellationToken cancellationToken)
        => email.SendWelcomeAsync(payload.UserId, cancellationToken);
}
```

- `IJob` (no input), `IJob<TPayload>` (input), `IJob<TPayload, TResult>` (output a chained job uses as its payload).
- Constructor dependencies come from DI; each execution gets its own scope (a fresh `DbContext`).
- The generator emits `Add<ClassName>Job(...)` on `CronlynBuilder`. Register every job with it:

```csharp
builder.Services.AddCronlyn(cronlyn =>
{
    cronlyn.UseEntityFrameworkCore<AppDbContext>();   // or UseRedis(...), UseInMemory()
    cronlyn.AddSendWelcomeEmailJob();
    cronlyn.AddNightlyReportJob(job => job.RunOn("0 2 * * *", timeZone: "Europe/Brussels"));
    cronlyn.AddGeneratePdfJob(job => { job.Timeout = TimeSpan.FromSeconds(30); job.MaxConcurrency = 2; });
});
```

- EF Core storage: call `modelBuilder.ApplyCronlynConfiguration()` in `OnModelCreating`, then add a migration.

## Run jobs

Inject `IJobScheduler`:

```csharp
JobId id = await jobs.EnqueueAsync<SendWelcomeEmail>(new WelcomeEmailPayload(42));
await jobs.ScheduleAsync<SendReminder>(payload, TimeSpan.FromHours(2));
await jobs.EnqueueAsync<ChargeOrder>(payload, new EnqueueOptions { IdempotencyKey = "order-981" });
await jobs.Chain().Then<ImportCatalog>(new ImportCatalogPayload("eu")).Then<RebuildSearchIndex>().EnqueueAsync();
```

- Cron: 5 fields, or 6 with seconds first; IANA time zone, UTC by default. Natural language: `IScheduleParser.ParseAsync("every weekday at 9am")`.
- Options in the `Add<ClassName>Job` delegate: `Retry`, `Timeout`, `Queue`, `MaxConcurrency`, `LimitConcurrency(n, perKey: ...)`, `TimeToLive`, `Misfire(...)`, `Overlap`, `RequireRole(...)`, `PayloadVersion` + `MigratePayload(...)`.
- Retries by default: 5 attempts, exponential from 2 s, ±20% jitter. Then `DeadLettered`, replayable with `RetryAsync(jobId)`.
- Cross-cutting behaviour (tenancy, run conditions, auditing): `cronlyn.UseMiddleware<T>()` with an `IJobMiddleware`.
- Executions finished per minute, hour or day, by final state, across nodes: `await jobs.GetThroughputAsync(ThroughputRange.LastHour)` (not over HTTP).

## Do

- Pass the job's `CancellationToken` to every async call. Timeouts, cancellation and shutdown depend on it (analyzer `CRN020`).
- Make jobs idempotent: delivery is at least once. Use `context.JobId` as a deduplication key in your own writes.
- Keep payloads small and JSON-serializable: an id, not the entity (`CRN030`).
- Give the payload a version and a migration when its shape changes; old payloads stay in storage across deploys.
- With EF Core, enqueue inside your DbContext transaction: the job exists only if the transaction commits.
- In tests, register a `FakeTimeProvider` and `UseInMemory()`, advance the clock one occurrence at a time and call `await jobs.WaitUntilIdleAsync()` before asserting.
- LLM work: derive from `LlmJob<TPayload, TOutput>` (`Cronlyn.AI`), register models with `cronlyn.AddAI(...)`, and set `job.TokenBudget`.
- Handle errors by `CronlynException.Code` (for example `CRN-SCHED-AMBIGUOUS`); `Fix` suggests the correction.

## Don't

- Don't scan assemblies or register jobs by reflection: use the generated `Add<ClassName>Job` methods.
- Don't rename a job's `[CronlynJob]` name, or reuse one (`CRN001`): stored jobs are found by name.
- Don't pass a payload of another type than the job's (`CRN031`); `EnqueueAsync<TJob>` takes `object` only because C# cannot infer it.
- Don't read `DateTime.Now`/`UtcNow` in scheduling logic or tests: Cronlyn reads the `TimeProvider` from DI.
- Don't `Thread.Sleep` or `Task.Delay` in tests waiting for jobs: use `WaitUntilIdleAsync()`.
- Don't rely on an idempotency key to stop a job running twice: it only stops it being enqueued twice.
- Don't expect SQLite or in-memory storage to coordinate several nodes: multi-node needs PostgreSQL, SQL Server, MySQL or Redis.
- Don't expose the dashboard or MCP endpoint without a policy: without one the dashboard only answers local requests, and MCP always requires authentication.
- Don't expect `EnqueueAsync` to save your pending EF Core changes: it never calls `SaveChanges`.

## Defaults and names

Dashboard `/cronlyn`. MCP endpoint `/cronlyn/mcp`. Queue `default`. Misfire `RunOnce`. Overlap `Skip`. Idempotency window 24 h. Finished executions kept 30 days (dead letters kept). `ActivitySource` and `Meter`: `Cronlyn`. Health check: `AddHealthChecks().AddCronlyn()` (`cronlyn-storage`).
