namespace Cronlyn.Demo.Demos;

// Shows: concurrency limits. "render-thumbnail" has MaxConcurrency = 2: a burst of 6 runs two at a time while the others wait Enqueued.
// "sync-customer" is limited to 1 per customer: 3 syncs of customer 42 run one after the other while customer 7 runs alongside them.
// Visible: /cronlyn/jobs/render-thumbnail and /cronlyn/jobs/sync-customer right after a round (Running vs Enqueued, start times).

public sealed record ThumbnailPayload(string Image);

[CronlynJob("render-thumbnail")]
public sealed class RenderThumbnail : IJob<ThumbnailPayload>
{
    public Task ExecuteAsync(ThumbnailPayload payload, JobContext context, CancellationToken cancellationToken)
        => Task.Delay(TimeSpan.FromSeconds(3), cancellationToken);
}

public sealed record CustomerPayload(int CustomerId);

[CronlynJob("sync-customer")]
public sealed class SyncCustomer(ILogger<SyncCustomer> logger) : IJob<CustomerPayload>
{
    public async Task ExecuteAsync(CustomerPayload payload, JobContext context, CancellationToken cancellationToken)
    {
        logger.LogInformation("Syncing customer {CustomerId}", payload.CustomerId);
        await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
    }
}

public sealed class ConcurrencyDemo : IDemo
{
    public DemoInfo Info { get; } = new(
        "Concurrency limits",
        "render-thumbnail: MaxConcurrency = 2, burst of 6. sync-customer: LimitConcurrency(1, perKey: customer id), 3 jobs for customer 42 and 1 for customer 7.",
        "Right after a round: 2 thumbnails Running and 4 Enqueued; customer 42's syncs start 2 seconds apart.",
        "render-thumbnail", "sync-customer");

    public void Register(CronlynBuilder cronlyn)
    {
        cronlyn.AddRenderThumbnailJob(job => job.MaxConcurrency = 2);
        cronlyn.AddSyncCustomerJob(job => job.LimitConcurrency(1, perKey: p => p.CustomerId.ToString(System.Globalization.CultureInfo.InvariantCulture)));
    }

    public async Task RunAsync(DemoRound round, CancellationToken cancellationToken)
    {
        for (var i = 1; i <= 6; i++)
        {
            await round.Jobs.EnqueueAsync<RenderThumbnail>(new ThumbnailPayload($"photo-{round.Number}-{i}.jpg"), cancellationToken: cancellationToken);
        }

        foreach (var customer in new[] { 42, 42, 42, 7 })
        {
            await round.Jobs.EnqueueAsync<SyncCustomer>(new CustomerPayload(customer), cancellationToken: cancellationToken);
        }
    }
}
