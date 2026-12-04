namespace Cronlyn.Demo.Demos;

// Shows: live progress and cancellation. "export-customers" runs for 2 minutes, logging and reporting progress every 2 seconds.
// On its next round the demo cancels the export of the previous round with CancelAsync: its CancellationToken is signalled within a
// second and the job ends Cancelled. Visible: open a running export to watch its progress bar and logs; press Cancel yourself.

public sealed record ExportPayload(string Segment);

[CronlynJob("export-customers")]
public sealed class ExportCustomers(ILogger<ExportCustomers> logger) : IJob<ExportPayload>
{
    public async Task ExecuteAsync(ExportPayload payload, JobContext context, CancellationToken cancellationToken)
    {
        for (var step = 1; step <= 60; step++)
        {
            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
            logger.LogInformation("Exported {Rows} rows of segment {Segment}", step * 500, payload.Segment);
            await context.ReportProgressAsync(step * 100 / 60);
        }
    }
}

public sealed class CancellationDemo : IDemo
{
    private JobId? _previous;

    public DemoInfo Info { get; } = new(
        "Progress and cancellation",
        "export-customers reports progress for 2 minutes. Each round cancels the previous export with IJobScheduler.CancelAsync and starts a new one.",
        "Open the running export: progress and logs update live. The previous one is Cancelled.",
        "export-customers");

    public void Register(CronlynBuilder cronlyn) => cronlyn.AddExportCustomersJob();

    public async Task RunAsync(DemoRound round, CancellationToken cancellationToken)
    {
        if (_previous is { } previous)
        {
            await round.Jobs.CancelAsync(previous, cancellationToken);
        }

        _previous = await round.Jobs.EnqueueAsync<ExportCustomers>(new ExportPayload(round.Number % 2 == 0 ? "enterprise" : "self-serve"), cancellationToken: cancellationToken);
    }
}
