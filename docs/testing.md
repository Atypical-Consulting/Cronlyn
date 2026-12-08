# Testing

Cronlyn reads the time from the `TimeProvider` registered in DI (`TimeProvider.System` if there is none). Register a `FakeTimeProvider` and your tests control the clock: cron schedules, delays, misfires and daylight saving time become testable without real waiting.

```bash
dotnet add package Microsoft.Extensions.TimeProvider.Testing
```

```csharp
var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 4, 10, 0, 0, TimeSpan.Zero));

var builder = Host.CreateApplicationBuilder();
builder.Services.AddSingleton<TimeProvider>(time);
builder.Services.AddCronlyn(cronlyn =>
{
    cronlyn.UseInMemory();
    cronlyn.AddHeartbeatJob(job => job.RunOn("*/30 * * * * *"));
});

using var host = builder.Build();

await host.StartAsync();
var jobs = host.Services.GetRequiredService<IJobScheduler>();

// Advance one occurrence at a time, so each run finishes before the next one is due.
for (var i = 0; i < 4; i++)
{
    time.Advance(TimeSpan.FromSeconds(30));
    await jobs.WaitUntilIdleAsync();
}

var executions = await jobs.QueryJobsAsync(new JobFilter { JobName = "heartbeat" });
Assert.Equal(4, executions.Items.Count);
```

- `UseInMemory()` keeps tests fast and isolated.
- `WaitUntilIdleAsync()` returns once no job is due or running, so assertions never race the workers.
- The heartbeat runs at 10:00:30, 10:01:00, 10:01:30 and 10:02:00. 10:00:00 is not included: a new schedule starts with the first occurrence strictly after it is registered.
- `QueryJobsAsync` returns a page of executions (50 by default, `limit` up to 500), newest first, by creation time. Executions created at the same instant, which a fake clock makes common, come in job id order, not in the order they were enqueued; every storage provider, in-memory included, returns the same order.
- To assert a schedule without a host, use `CronlynCron.GetNextOccurrences`; see [Validate and preview a cron expression](scheduling.md#validate-and-preview-a-cron-expression).
- To wait for one job instead of every job, use `WaitForCompletionAsync`; see [Wait for a job](execution.md#wait-for-a-job).

## Test a job's options

`JobBuilder` and `JobBuilder<TPayload>` have public constructors, so the delegate you pass to `Add<ClassName>Job` can run against a builder in a unit test, without a host. Keep the delegate in a static method, share it with the registration, and read the options back through their public getters.

```csharp
public static class PipelineJobOptions
{
    public static void Configure(JobBuilder job)
    {
        job.MaxConcurrency = 1;
        job.Overlap = OverlapPolicy.BufferOne;
        job.Misfire = MisfirePolicy.Skip;
        job.Retry = RetryPolicy.Exponential(attempts: 3, initialDelay: TimeSpan.FromSeconds(10));
    }
}

// Program.cs
cronlyn.AddHeartbeatJob(PipelineJobOptions.Configure);

// Unit test, no host
var job = new JobBuilder();
PipelineJobOptions.Configure(job);
job.MaxConcurrency.ShouldBe(1);
job.Overlap.ShouldBe(OverlapPolicy.BufferOne);
job.Retry.Attempts.ShouldBe(3);
```

A builder made this way registers nothing and is not validated: an invalid cron in `RunOn` or an unknown calendar still fails only when the delegate is used to register the job, at startup. Registration always creates its own builder; it never takes yours.

## Stop a node in a test

`ICronlynNode` is the scheduler of the current process. Stopping it stops claiming on this node only; the host, and the web server under test, keep running.

```csharp
await host.Services.GetRequiredService<ICronlynNode>().StopAsync(cancellationToken);
```

- The node stops claiming, running jobs follow the [graceful shutdown](execution.md#graceful-shutdown) rules (their token is signalled once the host's shutdown timeout has passed, on the `TimeProvider`), and `GetNodesAsync` lists the node `Stopped`.
- A job enqueued afterwards stays `Enqueued`.
- It is idempotent and safe to combine with the host's own shutdown: calling it twice, then stopping the host, throws nothing and records the stop once.
- There is no restart: a stopped node stays stopped until the process restarts. A node stopped before the host starts never claims a job.
- `ICronlynNode` is not registered in [client mode](storage-and-clustering.md#client-mode); `GetService<ICronlynNode>()` returns `null`.
