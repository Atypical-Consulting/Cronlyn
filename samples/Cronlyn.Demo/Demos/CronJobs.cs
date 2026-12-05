namespace Cronlyn.Demo.Demos;

// Shows: recurring jobs declared in code with RunOn. "heartbeat" runs every 10 seconds (6-field cron, seconds first) on Brussels time;
// "nightly-report" runs at 02:00 Brussels time, so during a demo you see its schedule and next occurrences, not runs.
// "sync-tenant" has several recurring jobs, one per tenant: "sync-tenant" (cron, skips Belgian holidays) and "sync-tenant-us" (every
// 45 seconds) declared in code, and "sync-tenant-42" (every minute, postponed outside business hours) added at runtime with
// AddOrUpdateRecurringAsync, which the dashboard can remove.
// Visible: /cronlyn (Recurring jobs table), /cronlyn/jobs/heartbeat (Trigger, Pause, Resume, Change schedule) and /cronlyn/jobs/sync-tenant.

[CronlynJob("heartbeat")]
public sealed class Heartbeat(ILogger<Heartbeat> logger) : IJob
{
    public Task ExecuteAsync(JobContext context, CancellationToken cancellationToken)
    {
        logger.LogInformation("Heartbeat");
        return Task.CompletedTask;
    }
}

[CronlynJob("nightly-report")]
public sealed class NightlyReport(ILogger<NightlyReport> logger) : IJob
{
    public async Task ExecuteAsync(JobContext context, CancellationToken cancellationToken)
    {
        for (var percent = 25; percent <= 100; percent += 25)
        {
            await Task.Delay(500, cancellationToken);
            await context.ReportProgressAsync(percent);
        }

        logger.LogInformation("Nightly report built");
    }
}

public sealed record TenantPayload(int TenantId);

[CronlynJob("sync-tenant")]
public sealed class SyncTenant(ILogger<SyncTenant> logger) : IJob<TenantPayload>
{
    public Task ExecuteAsync(TenantPayload payload, JobContext context, CancellationToken cancellationToken)
    {
        logger.LogInformation("Syncing tenant {TenantId}", payload.TenantId);
        return Task.CompletedTask;
    }
}

public sealed class CronJobsDemo : IDemo
{
    public DemoInfo Info { get; } = new(
        "Recurring jobs: cron, intervals, calendars",
        "heartbeat: */10 * * * * * in Europe/Brussels. nightly-report: 0 2 * * * in Europe/Brussels. sync-tenant: three recurring jobs of one job type, a cron one that skips holidays, an interval one, and one added at runtime.",
        "The Recurring jobs table on the dashboard home; each job's page lists its recurring jobs, with Trigger, Pause, Resume, Change schedule, and Remove for the one added at runtime.",
        "heartbeat", "nightly-report", "sync-tenant");

    public IReadOnlyList<string> Facts { get; private set; } = [];

    public void Register(CronlynBuilder cronlyn)
    {
        cronlyn.AddCalendar("be-holidays", calendar => calendar.EveryYearOn(1, 1).EveryYearOn(5, 1).EveryYearOn(7, 21).EveryYearOn(12, 25));
        cronlyn.AddCalendar("outside-business-hours", calendar => calendar
            .InTimeZone("Europe/Brussels")
            .On(DayOfWeek.Saturday, DayOfWeek.Sunday)
            .Between(new TimeOnly(18, 0), new TimeOnly(8, 0)));

        cronlyn.AddHeartbeatJob(job => job.RunOn("*/10 * * * * *", timeZone: "Europe/Brussels"));
        cronlyn.AddNightlyReportJob(job => job.RunOn("0 2 * * *", timeZone: "Europe/Brussels"));
        cronlyn.AddSyncTenantJob(job => job
            .RunOn(new RecurringSchedule { Cron = "*/2 * * * *", TimeZone = "Europe/Brussels", SkipOn = "be-holidays" }, payload: new TenantPayload(1))
            .RunOn(new RecurringSchedule { Interval = TimeSpan.FromSeconds(45) }, "sync-tenant-us", new TenantPayload(2)));
    }

    public async Task RunAsync(DemoRound round, CancellationToken cancellationToken)
    {
        if (round.Number > 0)
        {
            return;
        }

        // At runtime, one recurring job per tenant: the same call again answers Unchanged.
        var change = await round.Jobs.AddOrUpdateRecurringAsync<SyncTenant>(
            "sync-tenant-42",
            new RecurringSchedule { Interval = TimeSpan.FromMinutes(1), PostponeOn = "outside-business-hours" },
            new TenantPayload(42),
            cancellationToken);
        Facts = [$"AddOrUpdateRecurringAsync(\"sync-tenant-42\") → {change}"];
    }
}
