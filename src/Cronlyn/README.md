# Cronlyn

The core of Cronlyn, the AI-first job scheduler for .NET: the scheduler and its workers, cron schedules with time zones, retries and dead letter, the source generator that registers jobs without reflection, Roslyn analyzers, in-memory storage, plain-English schedules, OpenTelemetry instrumentation and health checks. Compatible with NativeAOT and trimming. Add `Cronlyn.EntityFrameworkCore` or `Cronlyn.Redis` for durable storage.

```bash
dotnet add package Cronlyn --prerelease
```

A job is a class with the `[CronlynJob]` attribute:

```csharp
[CronlynJob("nightly-report")]
public sealed class NightlyReport(ReportService reports) : IJob
{
    public Task ExecuteAsync(JobContext context, CancellationToken cancellationToken)
        => reports.BuildAsync(cancellationToken);
}
```

The source generator creates `AddNightlyReportJob()` at compile time:

```csharp
builder.Services.AddCronlyn(cronlyn =>
{
    cronlyn.UseInMemory();
    cronlyn.AddNightlyReportJob(job => job.RunOn("0 2 * * *", timeZone: "Europe/Brussels"));
});
```

Enqueue a job from anywhere with `IJobScheduler`:

```csharp
JobId jobId = await jobs.EnqueueAsync<SendWelcomeEmail>(new WelcomeEmailPayload(42));
```

The package carries an `AGENTS.md` for coding assistants. Docs: [Getting started](https://atypical-consulting.github.io/Cronlyn/docs/getting-started.html), [Jobs](https://atypical-consulting.github.io/Cronlyn/docs/jobs.html), [Scheduling](https://atypical-consulting.github.io/Cronlyn/docs/scheduling.html), [Execution and reliability](https://atypical-consulting.github.io/Cronlyn/docs/execution.html). Source and issues: [github.com/Atypical-Consulting/Cronlyn](https://github.com/Atypical-Consulting/Cronlyn). MIT.
