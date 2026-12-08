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

The source generator creates one `Add<ClassName>Job` method per job on the Cronlyn builder: `SendWelcomeEmail` gets `AddSendWelcomeEmailJob`. A class name that already ends in `Job` gets the suffix once: `PipelineJob` gets `AddPipelineJob`, not `AddPipelineJobJob`. A class named exactly `Job` keeps `AddJobJob`, because `AddJob` is the builder's own method. Enqueueing a job class that is not registered fails with the same name in its hint: `PipelineJob is not registered. Call cronlyn.AddPipelineJob().` A job can be a class or a record class. Two job classes whose methods would have the same name fail the build with `CRN002`, whether they share a class name in different namespaces or are `Pipeline` and `PipelineJob`: give them different class names.

```csharp
builder.Services.AddCronlyn(cronlyn =>
{
    cronlyn.AddSendWelcomeEmailJob();
    cronlyn.AddGeneratePdfJob(job =>
    {
        job.Timeout = TimeSpan.FromSeconds(30); // the cancellation token fires after 30 s
        job.MaxConcurrency = 2;                 // at most 2 running at once, across all nodes
    });
});
```

The optional delegate sets the job's options: its recurring schedules, calendars, overlap and misfire policies ([Scheduling](scheduling.md)), retries, timeout, queue, concurrency and time-to-live ([Execution and reliability](execution.md)), node role ([Storage and clustering](storage-and-clustering.md#node-roles)), and its health rules and alerts ([Alerts](alerts.md)). To unit-test the options a delegate sets, see [Test a job's options](testing.md#test-a-jobs-options).

## Dependency injection

A job's constructor dependencies come from the DI container. Cronlyn creates a new DI scope for each execution and disposes it when the execution ends, so each execution gets its own instances of scoped services such as a `DbContext`.

## The job context

`JobContext` describes the current execution:

| Member | Meaning |
| --- | --- |
| `JobId` | The execution's id, the same for every attempt of it |
| `JobName` | The name from `[CronlynJob]` |
| `Attempt` | 1 for the first attempt, 2 for the first retry, and so on |
| `ReportProgressAsync(int percent)` | Shows progress live in the [dashboard](dashboard.md#logs-and-progress) |
| `Tags` | The job's [tags](#tags), read-only |
| `Summary`, `SetMetric(name, value)` | The attempt's [run report](#run-report) |

`JobId` is the same for every attempt of one execution, so it is a safe idempotency key for side effects a retry might repeat.

Logs written through `ILogger` during an execution carry the job id, job name and attempt number; see [Observability](observability.md#logs).

## Tags

Tags are key/value pairs you attach to a job to find it again: the order it charges, the customer it syncs, the request that created it.

```csharp
await jobs.EnqueueAsync<ChargeOrder>(payload, new EnqueueOptions
{
    Tags = new Dictionary<string, string> { ["order"] = "981", ["customer"] = "42" },
});

var page = await jobs.QueryJobsAsync(new JobFilter { Tags = new Dictionary<string, string> { ["order"] = "981" } });
```

A query with tags returns the jobs that carry every pair it lists, exactly. The same `JobFilter.Tags` replays jobs in bulk (see [Execution](execution.md#replay-dead-lettered-jobs-in-bulk)), searches the [dashboard](dashboard.md#runs-and-dead-letters) (`/cronlyn/runs?tag=order:981`) and the MCP tool [`list_jobs`](mcp.md#tools): "find the job for order 981".

Tags are set when the job is created: in `EnqueueOptions.Tags`, or by an [enqueue filter](execution.md#enqueue-filters). A running job reads them from `context.Tags` but does not change them; what it learns while running goes in its [run report](#run-report).

- **Keys** have 1 to 64 characters among letters, digits, `.`, `_` and `-`, and are case-sensitive; keys starting with `cronlyn.` are reserved. **Values** have 1 to 200 characters. A job has at most 20 tags. A tag that breaks these rules throws a `CronlynException` with code `CRN-INVALID-REQUEST` that names it, and nothing is stored.
- **Kept** across retries and replays. Continuations and compensations inherit the tags of the job they follow. A [debounce](execution.md#debounce) replaces the waiting job's tags with the call's.
- **Visible to every reader.** Tags are shown to every user with `jobs:read` and to every agent, unlike the [payload](security.md#payloads). Use them for identifiers, not for personal data.
- **No secrets.** The [secret redactor](mcp.md#secret-redaction) checks `key=value` before the tag is accepted: a tag it would hide, such as `api_key` = `sk-live-...`, is refused with `CRN-INVALID-REQUEST`, never stored.

To tag every job with a value from its context, such as the request's correlation id or culture, use an [enqueue filter](execution.md#enqueue-filters).

## Run report

A job can say what its run did, in a sentence and a few numbers:

```csharp
// Saved with the attempt even when it fails, shown on the dashboard's execution page.
context.Summary = $"Imported {result.Rows} rows, skipped {result.Skipped}";
context.SetMetric("rows", result.Rows);
context.SetMetric("skipped", result.Skipped);
```

The report is saved with the attempt's outcome, whatever it is, so a failed attempt can say how far it got ("Stopped at row 800"). It is shown per attempt on the dashboard's execution page, returned per attempt by the MCP tool `get_job`, and read in code from `JobAttempt.Summary` and `JobAttempt.Metrics`. The summary is [redacted](mcp.md#secret-redaction) when it is saved, then cut to its first 1000 characters, so every reader gets it ready. Metric names follow the rules of tag keys, values are finite numbers, at most 20 per attempt; `SetMetric` throws `CRN-INVALID-REQUEST` for a bad one. Run metrics are not exported to OpenTelemetry; use your own `Meter` for that.

A run either succeeds or throws: there is no "completed but failed". A job that failed throws, so retries, dead letter, chains and [alerts](alerts.md) all see the failure; a partial success says so in its summary.

## Payloads

Payloads are serialized to JSON with System.Text.Json source generation, so they work under NativeAOT. A payload type must be JSON-serializable: a property of type `Stream`, for example, fails the build with `CRN030: Payload type must be JSON serializable`.

Keep payloads small: store an id, not the whole entity.

### Payload versioning

Jobs stay in storage across deployments, so a new version of your code can meet payloads written by an older one. Give the payload a version and register a migration for each step:

```csharp
cronlyn.AddSendWelcomeEmailJob(job =>
{
    job.PayloadVersion = 2; // payloads enqueued from now on are version 2
    job.MigratePayload(from: 1, to: 2, (JsonObject payload) =>
    {
        payload["locale"] = "en"; // a version 1 payload has no locale yet
        return payload;
    });
});
```

A payload without a declared version is version 1. A migration works on the raw JSON, so the old payload type does not have to exist anymore. Before execution, Cronlyn applies the migrations in order and runs the job with the current payload. When several migrations start from the same version, Cronlyn takes the one that leads to the current version: a migration that leads nowhere (from 1 to 2, with none from 2) does not hide another one (from 1 to 3).

A stored payload whose version has no migration path to the current one goes straight to `DeadLettered` with code `CRN-PAYLOAD-NO-MIGRATION`, without retries.

## Delegate jobs

A small job without a payload can be a lambda registered at startup, without a class:

```csharp
builder.Services.AddCronlyn(cronlyn =>
{
    cronlyn.AddJob("purge-temp-files", async (context, cancellationToken) =>
        // context.Services is the execution's own DI scope
        await context.Services.GetRequiredService<ITempStore>().PurgeAsync(cancellationToken),
        job => job.RunOn("0 3 * * *"));
});
```

The lambda takes the `JobContext` and the `CancellationToken`. Services come from `context.Services`, the execution's own DI scope. The optional last argument sets the job's options, as for a class: schedule, retries, timeout, queue, limits. Enqueue it by name: `await jobs.EnqueueAsync("purge-temp-files")`.

A job that takes a payload is a `[CronlynJob]` class: its payload type is checked at compile time and serialized with generated JSON metadata. Delegate jobs and classes share one namespace of names: registering a delegate under a class's name stops the app at startup with `CRN001: Duplicate job name 'purge-temp-files'.`

## NativeAOT

The `Cronlyn` package is compatible with NativeAOT and trimming: an app published with `PublishAot=true` schedules and runs jobs, and the publish step emits no trimming or AOT warnings from Cronlyn.

EF Core and the Blazor Server dashboard are not fully AOT-compatible. Nor are [durable workflows](workflows.md#durable-workflows-cronlynworkflows): their methods carry `[RequiresUnreferencedCode]` and `[RequiresDynamicCode]`, so the compiler warns where an AOT app calls them. An AOT app runs the dashboard in a separate, non-AOT process that shares the same storage.
