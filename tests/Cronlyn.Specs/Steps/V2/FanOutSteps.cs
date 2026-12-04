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
        count.ShouldBe(BatchCount);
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
        scenario.FanOut.Batches.Distinct().Count().ShouldBe(count);
    }

    [When(@"^(\d+) of the (\d+) batch jobs is dead-lettered$")]
    public async Task WhenOneBatchJobIsDeadLettered(int failing, int count)
    {
        failing.ShouldBe(1);
        scenario.FanOut.FailingBatch = 3;
        await StartFanOutAsync();
        scenario.FanOut.Batches.Distinct().Count().ShouldBe(count);
    }

    [Then(@"^""merge-results"" runs once with the (\d+) outputs$")]
    public void ThenMergeResultsRunsOnceWithTheOutputs(int count)
    {
        var outputs = scenario.FanOut.Merges.ShouldHaveSingleItem();
        outputs.ShouldBe(Enumerable.Range(0, count).Select(i => new BatchOutput(i, 100 + i)));
    }

    [Then(@"^""merge-results"" does not run$")]
    public void ThenMergeResultsDoesNotRun() => scenario.FanOut.Merges.ShouldBeEmpty();

    [Then(@"^the workflow state is ""([^""]+)"" with the failing branch identified$")]
    public async Task ThenTheWorkflowStateIsWithTheFailingBranchIdentified(string state)
    {
        var status = (await FanOuts.GetAsync(scenario.FanOutId!.Value)).ShouldBeOfType<FanOutStatus>();
        status.State.ShouldBe(Enum.Parse<FanOutState>(state));
        var failed = status.FailedBranches.ShouldHaveSingleItem();
        failed.ShouldBe(status.Branches[scenario.FanOut.FailingBatch!.Value]);
        (await context.Scheduler.GetJobAsync(failed))!.State.ShouldBe(JobState.DeadLettered);
        status.MergeJobId.ShouldBeNull();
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
