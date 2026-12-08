using System.Globalization;
using System.Text.RegularExpressions;
using Cronlyn.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Specs.Steps.V2;

/// <summary>The scenarios of FanOutBranchOptions.feature: fan-out branches with their own idempotency key and tags.</summary>
[Binding]
public sealed partial class FanOutBranchOptionsSteps(CronlynTestContext context, V2Scenario scenario)
{
    private List<int> _batches = [];
    private readonly Dictionary<int, string> _keys = [];
    private readonly Dictionary<int, Dictionary<string, string>> _tags = [];
    private string? _keyPrefix;
    private bool _tagBatchNumber;
    private bool _registered;
    private JobId _running;
    private CronlynException? _refusal;

    [Given(@"^a fan-out of ""process-batch"" over batches (.+) into ""merge-results""$")]
    public void GivenAFanOutOver(string batches)
    {
        _batches = Numbers(batches);
        Register();
    }

    // Registered by the first step of a scenario that needs the jobs: the Given of an earlier job may start the node before the fan-out is described.
    private void Register()
    {
        if (_registered)
        {
            return;
        }

        _registered = true;
        context.ServiceConfiguration.Add(services => services.AddSingleton(scenario.FanOut));
        context.CronlynConfiguration.Add(cronlyn => cronlyn
            .AddFanOut()
            .AddJob<ProcessBatch, CatalogBatch, BatchOutput>("process-batch", job => job.Retry = RetryPolicy.Exponential(1, TimeSpan.FromSeconds(1)))
            .AddJob<MergeResults, BatchOutput?[]>("merge-results"));
    }

    [Given(@"^each branch has the tag ""batch"" set to its batch number$")]
    public void GivenEachBranchHasTheBatchTag() => _tagBatchNumber = true;

    [Given(@"^each branch has the idempotency key ""([^""]+)"" followed by its batch number$")]
    public void GivenEachBranchHasAKey(string prefix) => _keyPrefix = prefix;

    [Given(@"^batch(?:es)? (.+) ha(?:s|ve) the idempotency key ""([^""]+)""$")]
    public void GivenBatchesHaveTheKey(string batches, string key)
    {
        foreach (var batch in Numbers(batches))
        {
            _keys[batch] = key;
        }
    }

    [Given(@"^batch (\d+) has the tag ""([^""]+)"" set to ""([^""]+)""$")]
    public void GivenBatchHasTheTag(int batch, string tag, string value) => _tags[batch] = new() { [tag] = value };

    [Given(@"^""process-batch"" succeeded for batch(?:es)? (.+?) with the idempotency keys? (.+?)(?: and the output \d+)?$")]
    public async Task GivenProcessBatchSucceeded(string batches, string keys)
    {
        Register();
        await context.EnsureStartedAsync();
        var numbers = Numbers(batches);
        var names = Quoted().Matches(keys).Select(m => m.Groups[1].Value).ToList();
        for (var i = 0; i < numbers.Count; i++)
        {
            await context.Scheduler.EnqueueAsync<ProcessBatch>(new CatalogBatch(numbers[i]), new EnqueueOptions { IdempotencyKey = names[i] });
        }

        await context.RunPendingAsync(TimeSpan.FromMinutes(5));
        scenario.FanOut.Batches.Count.ShouldBe(numbers.Count);
    }

    [Given(@"^""process-batch"" was dead-lettered for batch (\d+) with the idempotency key ""([^""]+)""$")]
    public async Task GivenProcessBatchWasDeadLettered(int batch, string key)
    {
        Register();
        await context.EnsureStartedAsync();
        scenario.FanOut.FailingBatch = batch;
        var id = await context.Scheduler.EnqueueAsync<ProcessBatch>(new CatalogBatch(batch), new EnqueueOptions { IdempotencyKey = key });
        await context.RunPendingAsync(TimeSpan.FromMinutes(5));
        (await context.Scheduler.GetJobAsync(id))!.State.ShouldBe(JobState.DeadLettered);
    }

    [Given(@"^""process-batch"" is running for batch (\d+) with the idempotency key ""([^""]+)""$")]
    public async Task GivenProcessBatchIsRunning(int batch, string key)
    {
        Register();
        await context.EnsureStartedAsync();
        scenario.FanOut.GatedBatch = batch;
        context.Runs.ExternallyBlocked = id => scenario.FanOut.Blocked.ContainsKey(id);
        _running = await context.Scheduler.EnqueueAsync<ProcessBatch>(new CatalogBatch(batch), new EnqueueOptions { IdempotencyKey = key });
        (await scenario.FanOut.Started.WaitAsync(TimeSpan.FromSeconds(10))).ShouldBeTrue();
        await context.WaitUntilIdleAsync();
    }

    [When(@"^the fan-out is enqueued$")]
    public async Task WhenTheFanOutIsEnqueued()
    {
        await context.EnsureStartedAsync();
        var fanOut = FanOuts
            .FanOut<ProcessBatch>(_batches.Select(b => (object)new CatalogBatch(b)), Select)
            .FanIn<MergeResults>(scenario.FanInPolicy);
        try
        {
            scenario.FanOutId = await fanOut.EnqueueAsync();
        }
        catch (CronlynException e)
        {
            _refusal = e;
            return;
        }

        await context.WaitUntilIdleAsync();
    }

    [When(@"^all batch jobs finish$")]
    public Task WhenAllBatchJobsFinish() => context.RunPendingAsync(TimeSpan.FromMinutes(5));

    [When(@"^batches 1 and 3 succeed$")]
    public async Task WhenBatchesSucceed()
    {
        await context.RunPendingAsync(TimeSpan.FromMinutes(5));
        scenario.FanOut.Batches.ShouldContain(1);
        scenario.FanOut.Batches.ShouldContain(3);

        // The shared "has not run" step only sees test jobs: the merge job is checked here, where its recorder is at hand.
        scenario.FanOut.Merges.ShouldBeEmpty();
    }

    [When(@"^the running job of batch (\d+) succeeds with the output (\d+)$")]
    public async Task WhenTheRunningJobSucceeds(int batch, int output)
    {
        batch.ShouldBe(output);
        scenario.FanOut.Gate.SetResult();
        await context.UntilAsync(async () => (await context.SharedInMemoryStorage.GetJobAsync(_running))?.State == JobState.Succeeded, "the released job succeeds");
        await context.RunPendingAsync(TimeSpan.FromMinutes(5));
    }

    [Then(@"^the job of batch (\d+) carries the tag ""batch:(\d+)""$")]
    public async Task ThenTheJobCarriesTheTag(int batch, int value)
        => (await BranchAsync(batch)).Tags["batch"].ShouldBe(value.ToString(CultureInfo.InvariantCulture));

    [Then(@"^the runs filtered by the tag ""batch:(\d+)"" list (\d+) execution$")]
    public async Task ThenTheRunsFilteredByTheTag(int value, int count)
        => (await context.SharedInMemoryStorage.CountJobsAsync(new JobQuery { Tags = new Dictionary<string, string> { ["batch"] = value.ToString(CultureInfo.InvariantCulture) } })).ShouldBe(count);

    [Then(@"^""process-batch"" ran (\d+) times in all$")]
    public void ThenProcessBatchRan(int count) => scenario.FanOut.Batches.Count.ShouldBe(count);

    [Then(@"^""merge-results"" runs once with the outputs (.+)$")]
    public void ThenMergeResultsRunsOnce(string outputs)
        => scenario.FanOut.Merges.ShouldHaveSingleItem().Select(o => o!.Index).ShouldBe(Numbers(outputs));

    [Then(@"^the fan-out state is ""([^""]+)"" with the branch of batch (\d+) identified$")]
    public async Task ThenTheStateWithTheBranchIdentified(string state, int batch)
    {
        var status = (await FanOuts.GetAsync(scenario.FanOutId!.Value)).ShouldNotBeNull();
        status.State.ShouldBe(Enum.Parse<FanOutState>(state));
        status.FailedBranches.ShouldBe([status.Branches[_batches.IndexOf(batch)]]);
        status.MergeJobId.ShouldBeNull();
    }

    [Then(@"^the fan-out is refused with ""([^""]+)"" and the message ""([^""]+)""$")]
    public void ThenTheFanOutIsRefusedWithTheMessage(string code, string message)
    {
        var refusal = _refusal.ShouldNotBeNull();
        refusal.Code.ShouldBe(code);
        refusal.Message.ShouldBe(message);
    }

    [Then(@"^the fan-out is refused with ""([^""]+)""$")]
    public void ThenTheFanOutIsRefused(string code) => _refusal.ShouldNotBeNull().Code.ShouldBe(code);

    [Then(@"^no job is stored$")]
    public async Task ThenNoJobIsStored() => (await context.SharedInMemoryStorage.CountJobsAsync(new JobQuery())).ShouldBe(0);

    [Then(@"^the job of batch (\d+) has the idempotency key ""cronlyn-fan-out:"" followed by the fan-out id and "":(\d+)""$")]
    public async Task ThenTheJobHasTheDefaultKey(int batch, int index)
        => (await BranchAsync(batch)).IdempotencyKey.ShouldBe($"cronlyn-fan-out:{scenario.FanOutId!.Value:N}:{index}");

    private FanOutBranchOptions? Select(object payload, int index)
    {
        var batch = ((CatalogBatch)payload).Index;
        var key = _keys.GetValueOrDefault(batch) ?? (_keyPrefix is null ? null : $"{_keyPrefix}{batch}");
        var tags = _tags.GetValueOrDefault(batch) ?? (_tagBatchNumber ? new() { ["batch"] = batch.ToString(CultureInfo.InvariantCulture) } : null);
        return key is null && tags is null ? null : new FanOutBranchOptions { IdempotencyKey = key, Tags = tags };
    }

    private async Task<JobExecution> BranchAsync(int batch)
    {
        var status = (await FanOuts.GetAsync(scenario.FanOutId!.Value)).ShouldNotBeNull();
        return (await context.SharedInMemoryStorage.GetJobAsync(status.Branches[_batches.IndexOf(batch)])).ShouldNotBeNull();
    }

    private FanOutScheduler FanOuts => context.FirstNode.Services.GetRequiredService<FanOutScheduler>();

    private static List<int> Numbers(string text) => [.. Digits().Matches(text).Select(m => int.Parse(m.Value, CultureInfo.InvariantCulture))];

    [GeneratedRegex(@"\d+")]
    private static partial Regex Digits();

    [GeneratedRegex("\"([^\"]+)\"")]
    private static partial Regex Quoted();
}
