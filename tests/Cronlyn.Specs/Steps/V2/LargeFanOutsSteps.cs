using System.Globalization;
using System.Text;
using System.Text.Json;
using Cronlyn.Storage;
using Cronlyn.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Cronlyn.Specs.Steps.V2;

/// <summary>
/// LargeFanOuts.feature: fan-outs of up to 10,000 branches on the shared in-memory storage and the fake clock, behind a
/// <see cref="RowCountingStorage"/> that counts the job rows each execution of the fan-in check reads. Batches are numbered from 1; the
/// small fan-out's When and Then are JobChaining.feature's (<see cref="FanOutSteps"/>).
/// </summary>
[Binding]
public sealed class LargeFanOutsSteps(CronlynTestContext context, V2Scenario scenario)
{
    private RowCountingStorage? _rows;
    private int _count;
    private string _merge = "merge-results";
    private FanInOutputs _outputs;
    private readonly List<Page<FanOutBranch>> _pages = [];
    private ArgumentOutOfRangeException? _refused;

    [Given(@"^a fan-out of ""process-batch"" over ([\d,]+) batches into ""(merge-results|count-results)"" with the policy ""([^""]+)""$")]
    public void GivenAFanOut(string count, string merge, string policy) => GivenAFanOut(count, merge, policy, nameof(FanInOutputs.Results));

    [Given(@"^a fan-out of ""process-batch"" over ([\d,]+) batches into ""(merge-results|count-results)"" with the policy ""([^""]+)"" and the outputs ""([^""]+)""$")]
    public void GivenAFanOut(string count, string merge, string policy, string outputs)
    {
        _outputs = Enum.Parse<FanInOutputs>(outputs);
        _count = Number(count);
        _merge = merge;
        scenario.FanInPolicy = Enum.Parse<FanInPolicy>(policy);
        context.IdleTimeout = TimeSpan.FromMinutes(5);
        context.ServiceConfiguration.Add(services =>
        {
            services.AddSingleton(scenario.FanOut);
            services.RemoveAll<IJobStorage>();
            _rows = RowCountingStorage.Wrap(context.ProbedStorage, out var storage);
            services.AddSingleton(storage);
        });
        context.CronlynConfiguration.Add(cronlyn => cronlyn
            .AddFanOut()
            .UseMiddleware<FanInRowsMiddleware>()
            .AddJob<ProcessBatch, CatalogBatch, BatchOutput>("process-batch", job => job.Retry = RetryPolicy.Exponential(2, scenario.FanOut.RetryDelay))
            .AddJob<MergeResults, BatchOutput?[]>("merge-results")
            .AddJob<CountResults, FanOutCounts>("count-results"));
    }

    [When(@"^all (\d{1,3}(?:,\d{3})+) batch jobs succeed within the same second$")]
    public async Task WhenAllBatchJobsSucceedWithinTheSameSecond(string count)
    {
        Number(count).ShouldBe(_count);
        var start = context.Clock.GetUtcNow();
        await StartAsync();
        await context.WaitUntilIdleAsync();
        context.Clock.GetUtcNow().ShouldBe(start);
        scenario.FanOut.Batches.Distinct().Count().ShouldBe(_count);
        await context.RunPendingAsync(TimeSpan.FromMinutes(5));
    }

    [When(@"^all (\d{1,3}(?:,\d{3})+) batch jobs succeed$")]
    [Given(@"^all (\d{1,3}(?:,\d{3})+) batch jobs succeeded$")]
    public async Task WhenAllBatchJobsSucceed(string count)
    {
        Number(count).ShouldBe(_count);
        await StartAsync();
        await context.RunPendingAsync(TimeSpan.FromMinutes(5));
        scenario.FanOut.Batches.Distinct().Count().ShouldBe(_count);
    }

    [When(@"^its branches are read in pages of ([\d,]+)$")]
    public async Task WhenItsBranchesAreReadInPagesOf(string size)
    {
        string? cursor = null;
        do
        {
            try
            {
                var page = await FanOuts.GetBranchesAsync(scenario.FanOutId!.Value, cursor, Number(size));
                _pages.Add(page);
                cursor = page.NextCursor;
            }
            catch (ArgumentOutOfRangeException e)
            {
                _refused = e;
                return;
            }
        }
        while (cursor is not null);
    }

    [Then(@"^the read is refused$")]
    public void ThenTheReadIsRefused()
    {
        _refused.ShouldNotBeNull().ParamName.ShouldBe("limit");
        _pages.ShouldBeEmpty();
    }

    [When(@"^batch (\d+) succeeds$")]
    public async Task WhenBatchSucceeds(int batch)
    {
        // The other batches fail their first attempt and wait an hour for their retry: they are still waiting when the check runs.
        scenario.FanOut.OnlySucceeding = batch;
        scenario.FanOut.RetryDelay = TimeSpan.FromHours(1);
        await StartAsync();
        await context.WaitUntilIdleAsync();
        (await BranchAsync(batch)).State.ShouldBe(JobState.Succeeded);
    }

    [When(@"^the fan-in check runs$")]
    public async Task WhenTheFanInCheckRuns() => await context.AdvanceAsync(TimeSpan.FromSeconds(2));

    [When(@"^batch (\d+) is dead-lettered and the ([\d,]+) other batch jobs succeed$")]
    public async Task WhenBatchIsDeadLetteredAndTheOthersSucceed(int batch, string others)
    {
        Number(others).ShouldBe(_count - 1);
        scenario.FanOut.FailingBatch = batch;
        await StartAsync();
        await context.RunPendingAsync(TimeSpan.FromMinutes(5));
    }

    [Then(@"^the branch executions enqueued (\d+) fan-in checks?$")]
    public async Task ThenTheBranchExecutionsEnqueuedFanInChecks(int count)
    {
        var checks = await context.SharedInMemoryStorage.QueryJobsAsync(new JobQuery { JobName = FanOutScheduler.FanInJobName, Limit = 10_000 });
        checks.Items.Count(j => j.IdempotencyKey?.Contains(":check:", StringComparison.Ordinal) == true).ShouldBe(count);
    }

    [Then(@"^""merge-results"" runs once$")]
    public void ThenMergeResultsRunsOnce() => scenario.FanOut.Merges.ShouldHaveSingleItem().Length.ShouldBe(_count);

    [Then(@"^""count-results"" runs once with ([\d,]+) succeeded and (\d+) failed for that fan-out$")]
    public void ThenCountResultsRunsOnceWith(string succeeded, int failed)
        => scenario.FanOut.Counts.ShouldHaveSingleItem().ShouldBe(new FanOutCounts(scenario.FanOutId!.Value, Number(succeeded), failed));

    [Then(@"^its payload is shorter than (\d+) bytes$")]
    public async Task ThenItsPayloadIsShorterThan(int bytes)
    {
        var merge = (await context.SharedInMemoryStorage.GetJobAsync((await StatusAsync()).MergeJobId!.Value)).ShouldNotBeNull();
        Encoding.UTF8.GetByteCount(merge.Payload.ShouldNotBeNull()).ShouldBeLessThan(bytes);
    }

    [Then(@"^(\d+) pages are returned$")]
    public void ThenPagesAreReturned(int count) => _pages.Count.ShouldBe(count);

    [Then(@"^the first page holds batches (\d+) to ([\d,]+) with their outputs$")]
    public async Task ThenTheFirstPageHoldsBatches(int first, string last)
    {
        var branches = (await StatusAsync()).Branches;
        var expected = Enumerable.Range(first, Number(last) - first + 1).ToList();
        var page = _pages[0].Items;
        page.Select(b => b.JobId).ShouldBe(expected.Select(n => branches[n - 1]));
        page.ShouldAllBe(b => b.State == JobState.Succeeded);
        page.Select(b => JsonSerializer.Deserialize<BatchOutput>(b.Result!, JsonSerializerOptions.Web)).ShouldBe(expected.Select(n => new BatchOutput(n, 100 + n)));
    }

    [Then(@"^the fan-in check read (\d+) job rows$")]
    public void ThenTheFanInCheckReadJobRows(int rows) => _rows.ShouldNotBeNull().Rows.ShouldBe(rows);

    [Then(@"^the fan-out has (\d+) succeeded, (\d+) failed and ([\d,]+) waiting branches$")]
    public async Task ThenTheFanOutHasBranches(int succeeded, int failed, string waiting)
    {
        var status = await StatusAsync();
        status.State.ShouldBe(FanOutState.Running);
        status.BranchCount.ShouldBe(_count);
        status.SucceededCount.ShouldBe(succeeded);
        status.FailedCount.ShouldBe(failed);
        (status.BranchCount - status.SucceededCount - status.FailedCount).ShouldBe(Number(waiting));
    }

    [Then(@"^the fan-out state is ""([^""]+)"" with ([\d,]+) succeeded and (\d+) failed branches$")]
    public async Task ThenTheFanOutStateIsWithCounts(string state, string succeeded, int failed)
    {
        var status = await StatusAsync();
        status.State.ShouldBe(Enum.Parse<FanOutState>(state));
        status.SucceededCount.ShouldBe(Number(succeeded));
        status.FailedCount.ShouldBe(failed);
        status.MergeJobId.ShouldNotBeNull();
    }

    [Then(@"^the failed branches list the job of batch (\d+)$")]
    public async Task ThenTheFailedBranchesListTheJobOfBatch(int batch)
    {
        var status = await StatusAsync();
        status.FailedBranches.ShouldBe([status.Branches[batch - 1]]);
        (await BranchAsync(batch)).State.ShouldBe(JobState.DeadLettered);
    }

    private FanOutScheduler FanOuts => context.FirstNode.Services.GetRequiredService<FanOutScheduler>();

    private async Task StartAsync()
    {
        await context.EnsureStartedAsync();
        var fanOut = FanOuts.FanOut<ProcessBatch>(Enumerable.Range(1, _count).Select(i => new CatalogBatch(i)));
        scenario.FanOutId = await (_merge == "count-results"
            ? fanOut.FanIn<CountResults>(scenario.FanInPolicy, _outputs)
            : fanOut.FanIn<MergeResults>(scenario.FanInPolicy, _outputs)).EnqueueAsync();
    }

    private async Task<FanOutStatus> StatusAsync() => (await FanOuts.GetAsync(scenario.FanOutId!.Value)).ShouldNotBeNull();

    private async Task<JobExecution> BranchAsync(int batch)
        => (await context.SharedInMemoryStorage.GetJobAsync((await StatusAsync()).Branches[batch - 1])).ShouldNotBeNull();

    private static int Number(string text) => int.Parse(text, NumberStyles.AllowThousands, CultureInfo.InvariantCulture);
}

/// <summary>"count-results": records the counts it receives.</summary>
public sealed class CountResults(FanOutRecorder recorder) : IJob<FanOutCounts>
{
    public Task ExecuteAsync(FanOutCounts payload, JobContext context, CancellationToken cancellationToken)
    {
        recorder.Counts.Enqueue(payload);
        return Task.CompletedTask;
    }
}

/// <summary>Sets <see cref="RowCountingStorage.Counting"/> for the executions of the fan-in check only.</summary>
public sealed class FanInRowsMiddleware : IJobMiddleware
{
    public async Task InvokeAsync(JobContext context, JobDelegate next)
    {
        // Set in an async method, so the value flows into the execution and is restored when it returns.
        RowCountingStorage.Counting.Value = context.JobName == FanOutScheduler.FanInJobName;
        await next(context);
    }
}
