namespace Cronlyn.Demo.Demos;

// Shows: the overlap policy. "warehouse-sync" runs every 15 seconds but takes 20: the occurrence that comes due while the previous run
// is still running is not started; it is recorded as Skipped (OverlapPolicy.Skip, the default).
// Visible: /cronlyn/jobs/warehouse-sync (Succeeded and Skipped rows alternate).

[CronlynJob("warehouse-sync")]
public sealed class WarehouseSync(ILogger<WarehouseSync> logger) : IJob
{
    public async Task ExecuteAsync(JobContext context, CancellationToken cancellationToken)
    {
        for (var percent = 10; percent <= 100; percent += 10)
        {
            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
            await context.ReportProgressAsync(percent);
        }

        logger.LogInformation("Warehouse stock synced");
    }
}

public sealed class OverlapDemo : IDemo
{
    public DemoInfo Info { get; } = new(
        "Overlapping runs",
        "warehouse-sync: */15 * * * * * but each run takes 20 s. The occurrence due during a run is Skipped instead of running twice at once.",
        "Succeeded and Skipped executions alternate.",
        "warehouse-sync");

    public void Register(CronlynBuilder cronlyn) => cronlyn.AddWarehouseSyncJob(job => job.RunOn("*/15 * * * * *"));
}
