using System.ClientModel;
using System.ClientModel.Primitives;
using System.Globalization;
using System.Text.Json;
using Cronlyn.AI;
using Cronlyn.Storage;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenAI;
using static Cronlyn.E2E.TestHelpers;

namespace Cronlyn.E2E;

/// <summary>
/// Smoke tests against a real LLM, through any OpenAI-compatible endpoint (Ollama, LM Studio, OpenAI...). They skip unless
/// <c>CRONLYN_LIVE_LLM_ENDPOINT</c> and <c>CRONLYN_LIVE_LLM_MODEL</c> are set (<c>CRONLYN_LIVE_LLM_KEY</c> is optional). For a local Ollama:
/// <c>CRONLYN_LIVE_LLM_ENDPOINT=http://localhost:11434/v1 CRONLYN_LIVE_LLM_MODEL=qwen2.5:1.5b</c>.
/// The prompts are synthetic: no personal or repository data goes to the provider.
/// </summary>
[Trait("Category", "live")]
public sealed class LiveLlmTests
{
    private static readonly string? Endpoint = Environment.GetEnvironmentVariable("CRONLYN_LIVE_LLM_ENDPOINT");
    private static readonly string? Model = Environment.GetEnvironmentVariable("CRONLYN_LIVE_LLM_MODEL");

    [Fact]
    public async Task An_LLM_job_returns_structured_output_within_its_token_budget()
    {
        using var host = await StartAsync();
        var storage = host.Services.GetRequiredService<IJobStorage>();
        using var scope = host.Services.CreateScope();
        var jobs = scope.ServiceProvider.GetRequiredService<IJobScheduler>();

        var id = await jobs.EnqueueAsync<ClassifyReview>(new Review("The kettle boils water fast, but its lid broke after one week."), cancellationToken: Cancellation);
        var job = await FinishedAsync(storage, id);

        job.State.ShouldBe(JobState.Succeeded, job.ErrorCode);
        var output = JsonSerializer.Deserialize<ReviewClassification>(job.Result!, JsonSerializerOptions.Web)!;
        output.Sentiment.ShouldBeOneOf("positive", "negative", "mixed");
        output.Product.ShouldNotBeNullOrWhiteSpace();
        var metadata = (await storage.GetAttemptsAsync(id, Cancellation))[^1].Metadata;
        var tokens = int.Parse(metadata["llm.input_tokens"], CultureInfo.InvariantCulture) + int.Parse(metadata["llm.output_tokens"], CultureInfo.InvariantCulture);
        tokens.ShouldBeInRange(1, ClassifyReview.Budget);
        metadata["llm.alias"].ShouldBe("default");

        // The same job with a budget its prompt alone exceeds is dead-lettered after one call.
        var starved = await jobs.EnqueueAsync<ClassifyReviewOnAShoestring>(new Review("Great kettle."), cancellationToken: Cancellation);
        var dead = await FinishedAsync(storage, starved);
        dead.State.ShouldBe(JobState.DeadLettered);
        dead.ErrorCode.ShouldBe("CRN-LLM-BUDGET-EXCEEDED");
    }

    [Fact]
    public async Task Explain_failure_is_written_by_the_model_without_secrets()
    {
        using var host = await StartAsync();
        var storage = host.Services.GetRequiredService<IJobStorage>();
        using var scope = host.Services.CreateScope();

        var id = await scope.ServiceProvider.GetRequiredService<IJobScheduler>().EnqueueAsync<ImportInvoices>(cancellationToken: Cancellation);
        (await FinishedAsync(storage, id)).State.ShouldBe(JobState.DeadLettered);

        var explanation = await scope.ServiceProvider.GetRequiredService<IFailureExplainer>().ExplainAsync(id, Cancellation);

        explanation.WrittenByModel.ShouldBeTrue();
        explanation.Summary.ShouldNotBeNullOrWhiteSpace();
        explanation.ProbableCause.ShouldNotBeNullOrWhiteSpace();
        explanation.SuggestedFixes.ShouldNotBeEmpty();
        explanation.Attempts.Count.ShouldBe(2);
        JsonSerializer.Serialize(explanation).ShouldNotContain("hunter2");
    }

    private static async Task<IHost> StartAsync()
    {
        if (string.IsNullOrEmpty(Endpoint) || string.IsNullOrEmpty(Model))
        {
            throw SkipException.ForSkip("Set CRONLYN_LIVE_LLM_ENDPOINT and CRONLYN_LIVE_LLM_MODEL (and CRONLYN_LIVE_LLM_KEY if the provider needs one) to run the live LLM tests.");
        }

        var key = Environment.GetEnvironmentVariable("CRONLYN_LIVE_LLM_KEY") is { Length: > 0 } k ? k : "no-key";
        var chat = new OpenAIClient(new ApiKeyCredential(key), new OpenAIClientOptions
        {
            Endpoint = new Uri(Endpoint!),
            RetryPolicy = new ClientRetryPolicy(maxRetries: 0), // Cronlyn handles 429s itself.
            NetworkTimeout = TimeSpan.FromMinutes(2),
        }).GetChatClient(Model!).AsIChatClient();

        var builder = Host.CreateApplicationBuilder();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Services.AddKeyedChatClient("live", chat);
        builder.Services.AddCronlyn(cronlyn =>
        {
            cronlyn.AddAI(ai => ai.AddModel("default", chatClientKey: "live"));
            cronlyn.AddClassifyReviewJob(job => job.TokenBudget = ClassifyReview.Budget);
            cronlyn.AddClassifyReviewOnAShoestringJob(job => job.TokenBudget = 10);
            cronlyn.AddImportInvoicesJob(job => job.Retry = RetryPolicy.Exponential(2, TimeSpan.FromSeconds(1)));
        });

        var host = builder.Build();
        await host.StartAsync(Cancellation);
        return host;
    }

    private static async Task<JobExecution> FinishedAsync(IJobStorage storage, JobId id)
    {
        JobExecution? job = null;
        await EventuallyAsync(
            async () => (job = await storage.GetJobAsync(id, Cancellation)) is { State: JobState.Succeeded or JobState.DeadLettered },
            $"job {id} to finish",
            TimeSpan.FromMinutes(3));
        return job!;
    }
}

public sealed record Review(string Text);

public sealed record ReviewClassification(string Product, string Sentiment, string[] Issues);

[CronlynJob("live-classify-review")]
public sealed class ClassifyReview : LlmJob<Review, ReviewClassification>
{
    public const int Budget = 3_000;

    protected override IEnumerable<ChatMessage> BuildPrompt(Review payload) =>
    [
        new(ChatRole.System, "Classify the product review. Product: the product it is about, in one or two words. Sentiment: one of positive, negative, mixed. Issues: the problems it mentions, possibly none."),
        new(ChatRole.User, payload.Text),
    ];
}

[CronlynJob("live-classify-review-on-a-shoestring")]
public sealed class ClassifyReviewOnAShoestring : LlmJob<Review, ReviewClassification>
{
    protected override IEnumerable<ChatMessage> BuildPrompt(Review payload) =>
    [
        new(ChatRole.System, "Classify the product review. Sentiment: one of positive, negative, mixed."),
        new(ChatRole.User, payload.Text),
    ];
}

[CronlynJob("live-import-invoices")]
public sealed class ImportInvoices(ILogger<ImportInvoices> logger) : IJob
{
    public Task ExecuteAsync(JobContext context, CancellationToken cancellationToken)
    {
        logger.LogInformation("Connecting to Server=invoices.example;Database=billing;User Id=importer;Password=hunter2");
        throw new TimeoutException("Execution Timeout Expired. The timeout period elapsed prior to completion of the operation (30 s) while reading table 'invoices'.");
    }
}
