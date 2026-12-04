namespace Cronlyn.Demo.Demos;

// Shows: queues by priority (cronlyn.Queues = ["critical", "default", "ai", "ai-capped", "bulk"]). A burst of 12 "reindex-archive" jobs
// lands in "bulk", then one "page-on-call" in "critical". A free worker always takes the critical job first, so it starts before the
// bulk jobs still waiting. Visible: compare the Started times on /cronlyn/jobs/page-on-call and /cronlyn/jobs/reindex-archive.

public sealed record ArchivePayload(int Partition);

[CronlynJob("reindex-archive")]
public sealed class ReindexArchive : IJob<ArchivePayload>
{
    public Task ExecuteAsync(ArchivePayload payload, JobContext context, CancellationToken cancellationToken)
        => Task.Delay(TimeSpan.FromSeconds(4), cancellationToken);
}

public sealed record PagePayload(string Incident);

[CronlynJob("page-on-call")]
public sealed class PageOnCall(ILogger<PageOnCall> logger) : IJob<PagePayload>
{
    public Task ExecuteAsync(PagePayload payload, JobContext context, CancellationToken cancellationToken)
    {
        logger.LogWarning("Paging the on-call engineer: {Incident}", payload.Incident);
        return Task.CompletedTask;
    }
}

public sealed class PriorityDemo : IDemo
{
    public DemoInfo Info { get; } = new(
        "Queues and priority",
        "12 reindex-archive jobs in the bulk queue, then 1 page-on-call in critical: the critical job starts at the next free worker, ahead of the bulk jobs still waiting.",
        "Started times: page-on-call starts while reindex-archive jobs are still Enqueued.",
        "page-on-call", "reindex-archive");

    public void Register(CronlynBuilder cronlyn)
    {
        cronlyn.AddReindexArchiveJob(job => job.Queue = "bulk");
        cronlyn.AddPageOnCallJob(job => job.Queue = "critical");
    }

    public async Task RunAsync(DemoRound round, CancellationToken cancellationToken)
    {
        for (var partition = 1; partition <= 12; partition++)
        {
            await round.Jobs.EnqueueAsync<ReindexArchive>(new ArchivePayload(partition), cancellationToken: cancellationToken);
        }

        await round.Jobs.EnqueueAsync<PageOnCall>(new PagePayload($"INC-{4100 + round.Number}: checkout latency above 2 s"), cancellationToken: cancellationToken);
    }
}
