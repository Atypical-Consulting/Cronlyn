namespace Cronlyn.Demo.Demos;

// Shows: job.Timeout. "generate-pdf" has a 2-second timeout; its first attempt takes 5 seconds, so its CancellationToken is cancelled
// and the attempt is recorded as TimedOut; the retry takes 1 second and succeeds.
// Visible: the Attempts table of a generate-pdf execution (TimedOut, then Succeeded).

public sealed record PdfPayload(int InvoiceId);

[CronlynJob("generate-pdf")]
public sealed class GeneratePdf(ILogger<GeneratePdf> logger) : IJob<PdfPayload>
{
    public async Task ExecuteAsync(PdfPayload payload, JobContext context, CancellationToken cancellationToken)
    {
        var duration = context.Attempt == 1 ? TimeSpan.FromSeconds(5) : TimeSpan.FromSeconds(1);
        logger.LogInformation("Rendering invoice {InvoiceId}, this attempt takes {Seconds} s", payload.InvoiceId, duration.TotalSeconds);
        await Task.Delay(duration, cancellationToken); // The token is cancelled when the timeout runs out.
    }
}

public sealed class TimeoutsDemo : IDemo
{
    public DemoInfo Info { get; } = new(
        "Timeouts",
        "job.Timeout = 2 s. The first attempt takes 5 s and is recorded as TimedOut; the retry takes 1 s and succeeds.",
        "The Attempts table of a generate-pdf execution: TimedOut, then Succeeded.",
        "generate-pdf");

    public void Register(CronlynBuilder cronlyn) => cronlyn.AddGeneratePdfJob(job =>
    {
        job.Timeout = TimeSpan.FromSeconds(2);
        job.Retry = RetryPolicy.Exponential(attempts: 3, initialDelay: TimeSpan.FromSeconds(1));
    });

    public async Task RunAsync(DemoRound round, CancellationToken cancellationToken)
        => await round.Jobs.EnqueueAsync<GeneratePdf>(new PdfPayload(2026_000 + round.Number), cancellationToken: cancellationToken);
}
