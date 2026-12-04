namespace Cronlyn.Demo.Demos;

// Shows: recurring jobs declared in code with RunOn. "heartbeat" runs every 10 seconds (6-field cron, seconds first) on Brussels time;
// "nightly-report" runs at 02:00 Brussels time, so during a demo you see its schedule and next occurrences, not runs.
// Visible: /cronlyn (Recurring jobs table) and /cronlyn/jobs/heartbeat (Trigger, Pause, Resume, Change schedule).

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

public sealed class CronJobsDemo : IDemo
{
    public DemoInfo Info { get; } = new(
        "Cron schedules and time zones",
        "heartbeat: */10 * * * * * (every 10 seconds) in Europe/Brussels. nightly-report: 0 2 * * * in Europe/Brussels. Trigger one now from its page.",
        "The Recurring jobs table on the dashboard home; each job's page has Trigger, Pause, Resume and Change schedule.",
        "heartbeat", "nightly-report");

    public void Register(CronlynBuilder cronlyn)
    {
        cronlyn.AddHeartbeatJob(job => job.RunOn("*/10 * * * * *", timeZone: "Europe/Brussels"));
        cronlyn.AddNightlyReportJob(job => job.RunOn("0 2 * * *", timeZone: "Europe/Brussels"));
    }
}
