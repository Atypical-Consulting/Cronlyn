# Jobs

A job is a class with the `[CronlynJob("name")]` attribute that implements one of three interfaces:

| Interface | Method | Use it when |
| --- | --- | --- |
| `IJob` | `Task ExecuteAsync(JobContext context, CancellationToken cancellationToken)` | The job needs no input (most recurring jobs) |
| `IJob<TPayload>` | `Task ExecuteAsync(TPayload payload, JobContext context, CancellationToken cancellationToken)` | The job needs input |
| `IJob<TPayload, TResult>` | `Task<TResult> ExecuteAsync(TPayload payload, JobContext context, CancellationToken cancellationToken)` | A later job in a chain uses its output; see [Chaining](workflows.md) |

```csharp
public sealed record WelcomeEmailPayload(int UserId);

[CronlynJob("send-welcome-email")]
public sealed class SendWelcomeEmail(IEmailSender email) : IJob<WelcomeEmailPayload>
{
    public Task ExecuteAsync(WelcomeEmailPayload payload, JobContext context, CancellationToken cancellationToken)
        => email.SendWelcomeAsync(payload.UserId, cancellationToken);
}
```

## Names

The name in `[CronlynJob]` identifies the job in storage, the dashboard, metrics, logs and the MCP server. Keep it stable: renaming a job orphans the jobs already stored under the old name.

Two jobs with the same name fail the build with `CRN001: Duplicate job name 'send-welcome-email'`.

## Registration

The source generator creates one `Add<ClassName>Job` method per job on the Cronlyn builder:

```csharp
builder.Services.AddCronlyn(cronlyn =>
{
    cronlyn.AddSendWelcomeEmailJob();
    cronlyn.AddGeneratePdfJob(job =>
    {
        job.Timeout = TimeSpan.FromSeconds(30);
        job.MaxConcurrency = 2;
    });
});
```

The optional delegate sets the job's options: its schedule and misfire policy ([Scheduling](scheduling.md)), retries, timeout, queue, concurrency and time-to-live ([Execution and reliability](execution.md)), and node role ([Storage and clustering](storage-and-clustering.md#node-roles)).

## Dependency injection

A job's constructor dependencies come from the DI container. Cronlyn creates a new DI scope for each execution and disposes it when the execution ends, so each execution gets its own instances of scoped services such as a `DbContext`.

## The job context

`JobContext` describes the current execution:

| Member | Meaning |
| --- | --- |
| `JobId` | The job's id |
| `JobName` | The name from `[CronlynJob]` |
| `Attempt` | 1 for the first attempt, 2 for the first retry, and so on |
| `ReportProgressAsync(int percent)` | Shows progress live in the [dashboard](dashboard.md#logs-and-progress) |

Logs written through `ILogger` during an execution carry the job id, job name and attempt number; see [Observability](observability.md#logs).

## Payloads

Payloads are serialized to JSON with System.Text.Json source generation, so they work under NativeAOT. A payload type must be JSON-serializable: a property of type `Stream`, for example, fails the build with `CRN030: Payload type must be JSON serializable`.

Keep payloads small: store an id, not the whole entity.

### Payload versioning

Jobs stay in storage across deployments, so a new version of your code can meet payloads written by an older one. Give the payload a version and register a migration for each step:

```csharp
cronlyn.AddSendWelcomeEmailJob(job =>
{
    job.PayloadVersion = 2;
    job.MigratePayload(from: 1, to: 2, (JsonObject payload) =>
    {
        payload["locale"] = "en";
        return payload;
    });
});
```

A payload without a declared version is version 1. A migration works on the raw JSON, so the old payload type does not have to exist anymore. Before execution, Cronlyn applies the migrations in order and runs the job with the current payload. When several migrations start from the same version, Cronlyn takes the one that leads to the current version: a migration that leads nowhere (from 1 to 2, with none from 2) does not hide another one (from 1 to 3).

A stored payload whose version has no migration path to the current one goes straight to `DeadLettered` with code `CRN-PAYLOAD-NO-MIGRATION`, without retries.

## Delegate jobs

A small job can be a lambda registered at startup, without a class:

```csharp
builder.Services.AddCronlyn(cronlyn =>
{
    cronlyn.AddJob("purge-temp-files", async (JobContext context, CancellationToken cancellationToken) =>
        await context.Services.GetRequiredService<ITempStore>().PurgeAsync(cancellationToken),
        job => job.RunOn("0 3 * * *"));

    cronlyn.AddJob("send-sms", async (SmsPayload payload, JobContext context, CancellationToken cancellationToken) =>
        await context.Services.GetRequiredService<ISmsSender>().SendAsync(payload.To, payload.Text, cancellationToken),
        job => job.RateLimit(100, per: TimeSpan.FromMinutes(1)));
});
```

```csharp
await jobs.EnqueueAsync("send-sms", new SmsPayload("+32470000000", "Your code is 4821"));
```

The lambda takes the payload (if any), the `JobContext` and the `CancellationToken`, in that order, and **declares their types**: the source generator reads the payload type from the lambda to generate its JSON metadata, so a delegate job works under NativeAOT, without reflection. A lambda without types fails the build with `CRN040: A delegate job's lambda must declare its parameter types: (TPayload payload, JobContext context, CancellationToken cancellationToken)`. Services come from `context.Services`, the execution's own DI scope. The optional last argument sets the job's options, as for a class.

| | `[CronlynJob]` class | Delegate job |
| --- | --- | --- |
| Dependencies | Constructor injection | `context.Services` |
| Enqueue | `EnqueueAsync<TJob>(payload)`, payload type checked at compile time (`CRN031`) | `EnqueueAsync("name", payload)`, payload type checked at runtime |
| Result and chains | `IJob<TPayload, TResult>`, `Chain().Then<TJob>()` | None: a delegate job is a leaf |
| Options, retries, limits, dashboard, MCP, metrics | Same | Same |

Use a class by default; a delegate job suits a few lines of glue. Both share one namespace of names: a delegate job named like a class fails the build with `CRN001`. To register a delegate with your own `JsonSerializerContext`, pass its `JsonTypeInfo`: `cronlyn.AddJob("send-sms", AppJson.Default.SmsPayload, async (payload, context, cancellationToken) => ...)`.

## NativeAOT

The `Cronlyn` package is compatible with NativeAOT and trimming: an app published with `PublishAot=true` schedules and runs jobs, and the publish step emits no trimming or AOT warnings from Cronlyn.

EF Core and the Blazor Server dashboard are not fully AOT-compatible. An AOT app runs the dashboard in a separate, non-AOT process that shares the same storage.
