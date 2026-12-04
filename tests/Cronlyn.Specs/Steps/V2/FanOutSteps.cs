using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Specs.Steps.V2;

/// <summary>V2 work package: the @v2 scenarios of JobChaining.feature (fan-out/fan-in, in the core package).</summary>
[Binding]
public sealed class FanOutSteps(CronlynTestContext context, V2Scenario scenario)
{
    private const int BatchCount = 10;

    [Given(@"^a workflow that splits a catalog into (\d+) batches processed in parallel$")]
    public void GivenAWorkflowThatSplitsACatalogIntoBatches(int count)
    {
        Assert.Equal(BatchCount, count);
        context.ServiceConfiguration.Add(services => services.AddSingleton(scenario.FanOut));
        context.CronlynConfiguration.Add(cronlyn => cronlyn
            .AddFanOut()
            .AddJob<ProcessBatch, CatalogBatch, BatchOutput>("process-batch", job => job.Retry = RetryPolicy.Exponential(2, TimeSpan.FromSeconds(1)))
            .AddJob<MergeResults, BatchOutput?[]>("merge-results"));
    }

    [Given(@"^the fan-in policy is ""([^""]+)""$")]
    public void GivenTheFanInPolicyIs(string policy) => scenario.FanInPolicy = Enum.Parse<FanInPolicy>(policy);

    [When(@"^all (\d+) batch jobs succeed$")]
    public async Task WhenAllBatchJobsSucceed(int count)
    {
        await StartFanOutAsync();
        Assert.Equal(count, scenario.FanOut.Batches.Distinct().Count());
    }

    [When(@"^(\d+) of the (\d+) batch jobs is dead-lettered$")]
    public async Task WhenOneBatchJobIsDeadLettered(int failing, int count)
    {
        Assert.Equal(1, failing);
        scenario.FanOut.FailingBatch = 3;
        await StartFanOutAsync();
        Assert.Equal(count, scenario.FanOut.Batches.Distinct().Count());
    }

    [Then(@"^""merge-results"" runs once with the (\d+) outputs$")]
    public void ThenMergeResultsRunsOnceWithTheOutputs(int count)
    {
        var outputs = Assert.Single(scenario.FanOut.Merges);
        Assert.Equal(Enumerable.Range(0, count).Select(i => new BatchOutput(i, 100 + i)), outputs);
    }

    [Then(@"^""merge-results"" does not run$")]
    public void ThenMergeResultsDoesNotRun() => Assert.Empty(scenario.FanOut.Merges);

    [Then(@"^the workflow state is ""([^""]+)"" with the failing branch identified$")]
    public async Task ThenTheWorkflowStateIsWithTheFailingBranchIdentified(string state)
    {
        var status = Assert.IsType<FanOutStatus>(await FanOuts.GetAsync(scenario.FanOutId!.Value));
        Assert.Equal(Enum.Parse<FanOutState>(state), status.State);
        var failed = Assert.Single(status.FailedBranches);
        Assert.Equal(status.Branches[scenario.FanOut.FailingBatch!.Value], failed);
        Assert.Equal(JobState.DeadLettered, (await context.Scheduler.GetJobAsync(failed))!.State);
        Assert.Null(status.MergeJobId);
    }

    private FanOutScheduler FanOuts => context.FirstNode.Services.GetRequiredService<FanOutScheduler>();

    private async Task StartFanOutAsync()
    {
        await context.EnsureStartedAsync();
        scenario.FanOutId = await FanOuts
            .FanOut<ProcessBatch>(Enumerable.Range(0, BatchCount).Select(i => new CatalogBatch(i)))
            .FanIn<MergeResults>(scenario.FanInPolicy)
            .EnqueueAsync();

        // Retries and fan-in re-checks are scheduled: run them all.
        await context.RunPendingAsync(TimeSpan.FromMinutes(5));
    }
}
