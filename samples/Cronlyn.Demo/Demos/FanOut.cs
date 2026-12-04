namespace Cronlyn.Demo.Demos;

// Shows: fan-out / fan-in. A catalog is split into 5 "process-batch" jobs that run in parallel; when all 5 succeed, "merge-results"
// runs once with the 5 outputs, in the order of the payloads (FanInPolicy.AllMustSucceed). The internal "cronlyn-fan-in" job checks
// the branches after each one finishes. Visible: /cronlyn/jobs/process-batch, /cronlyn/jobs/merge-results (its logs list the 5 batches).

public sealed record CatalogBatch(int Number);

public sealed record BatchResult(int Number, int Products);

[CronlynJob("process-batch")]
public sealed class ProcessBatch : IJob<CatalogBatch, BatchResult>
{
    public async Task<BatchResult> ExecuteAsync(CatalogBatch batch, JobContext context, CancellationToken cancellationToken)
    {
        await Task.Delay(TimeSpan.FromMilliseconds(500 + 300 * batch.Number), cancellationToken);
        return new BatchResult(batch.Number, Products: 250);
    }
}

[CronlynJob("merge-results")]
public sealed class MergeResults(ILogger<MergeResults> logger) : IJob<BatchResult[]>
{
    public Task ExecuteAsync(BatchResult[] results, JobContext context, CancellationToken cancellationToken)
    {
        logger.LogInformation("Merged batches {Batches}: {Products} products", string.Join(", ", results.Select(r => r.Number)), results.Sum(r => r.Products));
        return Task.CompletedTask;
    }
}

public sealed class FanOutDemo : IDemo
{
    public DemoInfo Info { get; } = new(
        "Fan-out and fan-in",
        "FanOutScheduler.FanOut<ProcessBatch>(5 batches).FanIn<MergeResults>(): the merge job runs once, after all 5 branches succeed, with their outputs in order.",
        "5 process-batch executions, then one merge-results whose logs list the batches 1 to 5.",
        "process-batch", "merge-results", "cronlyn-fan-in");

    public IReadOnlyList<string> Facts { get; private set; } = [];

    public void Register(CronlynBuilder cronlyn)
    {
        cronlyn.AddFanOut();
        cronlyn.AddProcessBatchJob();
        cronlyn.AddMergeResultsJob();
    }

    public async Task RunAsync(DemoRound round, CancellationToken cancellationToken)
    {
        var fanOut = round.Services.GetRequiredService<FanOutScheduler>();
        var id = await fanOut.FanOut<ProcessBatch>(Enumerable.Range(1, 5).Select(n => new CatalogBatch(n)))
            .FanIn<MergeResults>(FanInPolicy.AllMustSucceed)
            .EnqueueAsync(cancellationToken);
        Facts = [$"Fan-out {id} started with 5 branches."];
    }
}
