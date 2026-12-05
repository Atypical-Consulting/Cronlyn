namespace Cronlyn.Demo.Demos;

// Shows: misfire policies. Both jobs run every minute. A misfire only happens when no node was up, so to see it, stop the demo for
// 3 minutes or more and start it again: "ledger-catch-up" (MisfirePolicy.RunAll) creates one catch-up run per missed minute, one after
// the other; "metrics-snapshot" (MisfirePolicy.Skip) creates none and waits for its next minute. Nothing is simulated here.
// Visible: after a restart, /cronlyn/jobs/ledger-catch-up (a run per missed minute) vs /cronlyn/jobs/metrics-snapshot (none).

[CronlynJob("ledger-catch-up")]
public sealed class LedgerCatchUp(ILogger<LedgerCatchUp> logger) : IJob
{
    public Task ExecuteAsync(JobContext context, CancellationToken cancellationToken)
    {
        logger.LogInformation("Closing one minute of the ledger");
        return Task.CompletedTask;
    }
}

[CronlynJob("metrics-snapshot")]
public sealed class MetricsSnapshot(ILogger<MetricsSnapshot> logger) : IJob
{
    public Task ExecuteAsync(JobContext context, CancellationToken cancellationToken)
    {
        logger.LogInformation("Taking a metrics snapshot");
        return Task.CompletedTask;
    }
}

public sealed class MisfireDemo : IDemo
{
    public DemoInfo Info { get; } = new(
        "Misfire policies",
        "Both run every minute. Stop the demo for 3+ minutes and restart it: ledger-catch-up (RunAll) catches up one run per missed minute, metrics-snapshot (Skip) catches up none.",
        "After a restart: the catch-up runs of ledger-catch-up, and none for metrics-snapshot.",
        "ledger-catch-up", "metrics-snapshot");

    public void Register(CronlynBuilder cronlyn)
    {
        cronlyn.AddLedgerCatchUpJob(job => job.RunOn("* * * * *").Misfire = MisfirePolicy.RunAll);
        cronlyn.AddMetricsSnapshotJob(job => job.RunOn("* * * * *").Misfire = MisfirePolicy.Skip);
    }
}
