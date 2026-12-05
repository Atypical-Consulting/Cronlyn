using System.Reflection;
using System.Runtime.ExceptionServices;
using Cronlyn.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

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
            .AddJob<ProcessBatch, CatalogBatch, BatchOutput>("process-batch", job =>
            {
                job.Retry = RetryPolicy.Exponential(2, scenario.FanOut.RetryDelay);
                job.MaxConcurrency = scenario.FanOut.MaxRunning;
                job.TimeToLive = scenario.FanOut.TimeToLive;
            })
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

    [Given(@"^batch jobs expire (\d+) hours after they are enqueued$")]
    public void GivenBatchJobsExpire(int hours) => scenario.FanOut.TimeToLive = TimeSpan.FromHours(hours);

    [Given(@"^batch (\d+) fails its first attempt and is retried (\d+) hours later$")]
    public void GivenBatchFailsOnce(int batch, int hours)
    {
        scenario.FanOut.FailOnceBatch = batch;
        scenario.FanOut.RetryDelay = TimeSpan.FromHours(hours);
    }

    [Given(@"^the (\d+) other batch jobs have succeeded$")]
    public async Task GivenTheOtherBatchJobsHaveSucceeded(int count)
    {
        await StartFanOutAsync();
        var branches = await BranchesAsync();
        branches.Count(b => b.State == JobState.Succeeded).ShouldBe(count);
        branches[scenario.FanOut.FailOnceBatch!.Value].State.ShouldBe(JobState.Scheduled);
        (await FanOuts.GetAsync(scenario.FanOutId!.Value)).ShouldNotBeNull().State.ShouldBe(FanOutState.Running);
    }

    /// <summary>Ends the branch outside any execution of it, then lets the engine run what is due in the next 5 minutes.</summary>
    [When(@"^batch (\d+) is (cancelled|expired|deleted) while it waits for its retry$")]
    public async Task WhenBatchEndsWhileItWaits(int batch, string ended)
    {
        var id = (await FanOuts.GetAsync(scenario.FanOutId!.Value)).ShouldNotBeNull().Branches[batch];
        switch (ended)
        {
            case "cancelled":
                (await context.Scheduler.CancelAsync(id)).ShouldBe(CancelResult.Cancelled);
                break;
            case "deleted":
                (await context.Scheduler.DeleteAsync(id)).ShouldBeTrue();
                break;
            default:
                context.SetCurrentTime((await context.SharedInMemoryStorage.GetJobAsync(id)).ShouldNotBeNull().ExpiresAt!.Value);
                break;
        }

        await context.RunPendingAsync(TimeSpan.FromMinutes(5));
    }

    [Then(@"^the workflow state is ""([^""]+)"" with the (cancelled|expired|deleted) branch identified$")]
    public async Task ThenTheWorkflowStateIsWithTheEndedBranch(string state, string ended)
    {
        var status = (await FanOuts.GetAsync(scenario.FanOutId!.Value)).ShouldNotBeNull();
        status.State.ShouldBe(Enum.Parse<FanOutState>(state));
        status.FailedBranches.ShouldBe([status.Branches[scenario.FanOut.FailOnceBatch!.Value]]);
        ((await context.SharedInMemoryStorage.GetJobAsync(status.FailedBranches[0]))?.State)
            .ShouldBe(ended switch { "cancelled" => JobState.Cancelled, "expired" => JobState.Expired, _ => (JobState?)null });
        status.MergeJobId.ShouldBeNull();
    }

    [When(@"^the storage refuses the (\d+)th batch job while the fan-out is enqueued$")]
    public async Task WhenTheStorageRefusesABatchJob(int position)
    {
        var storage = DispatchProxy.Create<IJobStorage, RefusingStorage>();
        ((RefusingStorage)(object)storage).Inner = context.SharedInMemoryStorage;
        ((RefusingStorage)(object)storage).RefusedIndex = position - 1;
        context.ServiceConfiguration.Add(services => services.RemoveAll<IJobStorage>().AddSingleton(storage));
        await context.EnsureStartedAsync();
        _refusal = await Should.ThrowAsync<InvalidOperationException>(() => FanOuts
            .FanOut<ProcessBatch>(Enumerable.Range(0, BatchCount).Select(i => new CatalogBatch(i)))
            .FanIn<MergeResults>()
            .EnqueueAsync());
    }

    [Then(@"^the fan-out is refused$")]
    public void ThenTheFanOutIsRefused() => _refusal.ShouldNotBeNull().Message.ShouldContain("nothing was stored");

    [Then(@"^none of the (\d+) batch jobs is stored$")]
    public async Task ThenNoneOfTheBatchJobsIsStored(int count)
    {
        count.ShouldBe(BatchCount);
        (await context.SharedInMemoryStorage.CountJobsAsync(new JobQuery { JobName = "process-batch" })).ShouldBe(0);
        await context.WaitUntilIdleAsync();
        scenario.FanOut.Batches.ShouldBeEmpty();
    }

    [Given(@"^at most (\d+) batch jobs run at once$")]
    public void GivenAtMostBatchJobsRunAtOnce(int limit) => scenario.FanOut.MaxRunning = limit;

    [Given(@"^(\d+) batch jobs are running and (\d+) are waiting$")]
    public async Task GivenBatchJobsAreRunningAndWaiting(int running, int waiting)
    {
        scenario.FanOut.RunUntilCancelled = true;
        var node = await context.EnsureStartedAsync();
        scenario.FanOutId = await FanOuts
            .FanOut<ProcessBatch>(Enumerable.Range(0, BatchCount).Select(i => new CatalogBatch(i)))
            .FanIn<MergeResults>()
            .EnqueueAsync();
        using (var kick = new CancellationTokenSource())
        {
            // WaitUntilIdleAsync makes the engine claim at once; it never returns while the batches run, so it is cancelled after.
            var idle = node.Scheduler.WaitUntilIdleAsync(kick.Token);
            for (var i = 0; i < running; i++)
            {
                (await scenario.FanOut.Running.WaitAsync(TimeSpan.FromSeconds(10))).ShouldBeTrue();
            }

            await kick.CancelAsync();
            await Task.WhenAny(idle);
        }

        var branches = await BranchesAsync();
        branches.Count(b => b.State == JobState.Running).ShouldBe(running);
        branches.Count(b => b.State == JobState.Enqueued).ShouldBe(waiting);
    }

    [When(@"^the fan-out is cancelled$")]
    public async Task WhenTheFanOutIsCancelled()
    {
        _started = [.. scenario.FanOut.Batches];
        (await FanOuts.CancelAsync(scenario.FanOutId!.Value)).ShouldBeTrue();
        await context.RunPendingAsync(TimeSpan.FromMinutes(5));
    }

    [Then(@"^the (\d+) waiting batch jobs are cancelled without running$")]
    public async Task ThenTheWaitingBatchJobsAreCancelled(int count)
    {
        var waiting = (await BranchesAsync()).Where((_, i) => !_started.Contains(i)).ToList();
        waiting.Count.ShouldBe(count);
        waiting.ShouldAllBe(b => b.State == JobState.Cancelled && b.Attempt == 0);
        scenario.FanOut.Batches.Count.ShouldBe(_started.Count);
    }

    [Then(@"^the (\d+) running batch jobs are asked to stop and end cancelled$")]
    public async Task ThenTheRunningBatchJobsEndCancelled(int count)
    {
        var running = (await BranchesAsync()).Where((_, i) => _started.Contains(i)).ToList();
        running.Count.ShouldBe(count);
        running.ShouldAllBe(b => b.State == JobState.Cancelled && b.Attempt == 1 && b.CancelRequested);
    }

    [Then(@"^the fan-out state is ""([^""]+)""$")]
    public async Task ThenTheFanOutStateIs(string state)
        => (await FanOuts.GetAsync(scenario.FanOutId!.Value)).ShouldNotBeNull().State.ShouldBe(Enum.Parse<FanOutState>(state));

    [Then(@"^the fan-out is no longer stored$")]
    public async Task ThenTheFanOutIsNoLongerStored() => (await FanOuts.GetAsync(scenario.FanOutId!.Value)).ShouldBeNull();

    private InvalidOperationException? _refusal;
    private List<int> _started = [];

    /// <summary>The branches, in the order of the payloads (index = batch number).</summary>
    private async Task<List<JobExecution>> BranchesAsync()
    {
        var status = (await FanOuts.GetAsync(scenario.FanOutId!.Value)).ShouldNotBeNull();
        var jobs = new List<JobExecution>();
        foreach (var id in status.Branches)
        {
            jobs.Add((await context.SharedInMemoryStorage.GetJobAsync(id)).ShouldNotBeNull());
        }

        return jobs;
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

/// <summary>
/// The in-memory storage, except that a batch meets a job that already holds the id of one of its jobs (a job of another name, stored just
/// before): the storage refuses the batch, as a database refuses a duplicate key.
/// </summary>
public class RefusingStorage : DispatchProxy
{
    internal IJobStorage Inner { get; set; } = null!;

    public int RefusedIndex { get; set; }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod!.Name == nameof(IJobStorage.EnqueueBatchAsync))
        {
            var jobs = (IReadOnlyList<NewJob>)args![0]!;
            Inner.EnqueueAsync(jobs[RefusedIndex] with { JobName = "conflict", IdempotencyKey = null }).GetAwaiter().GetResult();
        }

        try
        {
            return targetMethod.Invoke(Inner, args);
        }
        catch (TargetInvocationException e) when (e.InnerException is { } inner)
        {
            ExceptionDispatchInfo.Throw(inner);
            throw;
        }
    }
}
