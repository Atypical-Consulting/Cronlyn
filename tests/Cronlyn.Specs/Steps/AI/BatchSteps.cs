using System.Text.Json;
using Cronlyn.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Specs.Steps.AI;

public sealed record ReviewPayload(int ReviewId, string Text);

public sealed record ReviewClassification(string Sentiment);

public sealed class ClassifyReviewJob : LlmJob<ReviewPayload, ReviewClassification>
{
    protected override IEnumerable<ChatMessage> BuildPrompt(ReviewPayload payload) => [new(ChatRole.User, $"Classify the sentiment of review {payload.ReviewId}: {payload.Text}")];
}

/// <summary>A fake provider with a batch API (when <see cref="SupportsBatch"/>): a batch finishes <see cref="CompletesAfter"/> after it was submitted.</summary>
public sealed class FakeBatchChatClient(Func<DateTimeOffset> now) : IChatClient, IChatBatchClient
{
    private readonly List<SubmittedBatch> _batches = [];
    private int _directCalls;

    public bool SupportsBatch { get; set; }

    public TimeSpan CompletesAfter { get; set; } = TimeSpan.FromMinutes(5);

    public IReadOnlyList<SubmittedBatch> Batches
    {
        get
        {
            lock (_batches)
            {
                return [.. _batches];
            }
        }
    }

    public int DirectCalls => _directCalls;

    public static ChatResponse Classification() => ScriptedChatClient.Respond("""{"sentiment":"positive"}""");

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _directCalls);
        return Task.FromResult(Classification());
    }

    public Task<string> SubmitBatchAsync(IReadOnlyList<ChatBatchRequest> requests, CancellationToken cancellationToken = default)
    {
        lock (_batches)
        {
            var batch = new SubmittedBatch($"batch-{_batches.Count + 1}", requests, now() + CompletesAfter);
            _batches.Add(batch);
            return Task.FromResult(batch.Id);
        }
    }

    public Task<IReadOnlyDictionary<string, ChatResponse>?> GetBatchResultsAsync(string batchId, CancellationToken cancellationToken = default)
    {
        var batch = Batches.Single(b => b.Id == batchId);
        return Task.FromResult<IReadOnlyDictionary<string, ChatResponse>?>(
            now() < batch.ReadyAt ? null : batch.Requests.ToDictionary(r => r.Id, _ => Classification()));
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public object? GetService(Type serviceType, object? serviceKey = null)
        => serviceType == typeof(IChatBatchClient) && !SupportsBatch ? null : serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose()
    {
    }
}

public sealed record SubmittedBatch(string Id, IReadOnlyList<ChatBatchRequest> Requests, DateTimeOffset ReadyAt);

/// <summary>BatchLLMProcessing.feature (v2). Givens are declarative: the jobs are enqueued when the window opens, in the When step.</summary>
[Binding]
public sealed class BatchSteps(CronlynTestContext context)
{
    private int _toEnqueue;
    private readonly List<JobId> _jobs = [];

    private FakeBatchChatClient Client { get => field ?? throw new InvalidOperationException("No batch jobs in this scenario."); set; }

    [Given(@"^(\d+) ""([^""]+)"" jobs are enqueued with mode ""([^""]+)""$")]
    public void GivenJobsAreEnqueuedWithMode(int count, string name, string mode)
    {
        var client = Client = new FakeBatchChatClient(() => context.Clock.GetUtcNow());
        context.ServiceConfiguration.Add(services => services.AddKeyedChatClient("default", client));
        context.ConfigureAI(ai => ai.AddModel("default", chatClientKey: "default"));
        context.CronlynConfiguration.Add(cronlyn => cronlyn.AddJob<ClassifyReviewJob, ReviewPayload, ReviewClassification>(
            name, job => job.Mode = Enum.Parse<LlmJobMode>(mode)));
        _toEnqueue = count;
    }

    [Given(@"^the provider supports a batch API$")]
    public void GivenTheProviderSupportsBatches() => Client.SupportsBatch = true;

    [When(@"^the batch window of (\d+) minutes closes$")]
    public async Task WhenTheBatchWindowCloses(int minutes)
    {
        await context.EnsureStartedAsync();
        for (var i = 1; i <= _toEnqueue; i++)
        {
            _jobs.Add(await context.Scheduler.EnqueueAsync<ClassifyReviewJob>(new ReviewPayload(i, $"Review {i}: great product.")));
        }

        await context.WaitUntilIdleAsync();
        Client.Batches.ShouldBeEmpty();
        Client.DirectCalls.ShouldBe(0);

        // Nothing leaves while the window is open...
        await context.AdvanceAsync(TimeSpan.FromMinutes(minutes) - TimeSpan.FromSeconds(1));
        Client.Batches.ShouldBeEmpty();
        Client.DirectCalls.ShouldBe(0);

        // ...and the batch goes when it closes.
        await context.AdvanceAsync(TimeSpan.FromSeconds(1));
    }

    [Then(@"^the jobs are sent as one provider batch$")]
    public void ThenTheJobsAreSentAsOneBatch()
    {
        var batch = Client.Batches.ShouldHaveSingleItem();
        batch.Requests.Select(r => r.Id).Order().ShouldBe(_jobs.Select(j => j.ToString()).Order());
        foreach (var r in batch.Requests)
        {
            r.Options.ResponseFormat.ShouldNotBeNull();
        }
        Client.DirectCalls.ShouldBe(0);
    }

    [Then(@"^each job completes when its result is available$")]
    public async Task ThenEachJobCompletesWhenItsResultIsAvailable()
    {
        var readyAt = Client.Batches.ShouldHaveSingleItem().ReadyAt;
        foreach (var id in _jobs)
        {
            (await context.GetJobOrThrowAsync(id)).State.ShouldNotBe(JobState.Succeeded);
        }

        await context.RunPendingAsync();
        foreach (var id in _jobs)
        {
            var job = await context.GetJobOrThrowAsync(id);
            job.State.ShouldBe(JobState.Succeeded);
            job.FinishedAt.ShouldNotBeNull().ShouldBeGreaterThanOrEqualTo(readyAt, $"Job {id} finished at {job.FinishedAt:O}, before its result was available at {readyAt:O}.");
            JsonSerializer.Deserialize<ReviewClassification>(job.Result!, JsonSerializerOptions.Web)!.Sentiment.ShouldBe("positive");
        }

        Client.DirectCalls.ShouldBe(0);
    }
}
