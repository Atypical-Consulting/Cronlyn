using Cronlyn.AI;
using Microsoft.Extensions.AI;

namespace Cronlyn.Demo.Demos;

// Shows: LLM rate limits.
// - Tokens per minute, per tenant: "classify-feedback" uses the "metered" model alias (TokensPerMinute = 1000) with
//   RateLimitKey(tenant). A burst of 8 for tenant acme uses acme's tokens for the minute: the rest wait (attempts Throttled, job
//   Scheduled for the next minute) without calling the provider, while tenant globex's jobs go through in the same minute.
// - HTTP 429: one job per round is refused by the provider with HTTP 429 (simulated). The job is rescheduled, the attempt counts neither
//   toward the retry policy nor the fallback, and every job on the same chat client is held back for the same delay.
// Visible: /cronlyn/jobs/classify-feedback (Throttled attempts, then Succeeded).

public sealed record FeedbackPayload(string TenantId, string Text);

public sealed record FeedbackLabel(string Sentiment, string Topic);

[CronlynJob("classify-feedback")]
public sealed class ClassifyFeedback : LlmJob<FeedbackPayload, FeedbackLabel>
{
    protected override IEnumerable<ChatMessage> BuildPrompt(FeedbackPayload payload) =>
    [
        new(ChatRole.System, "Classify the customer feedback. sentiment: positive, negative or mixed. topic: one or two words."),
        new(ChatRole.User, payload.Text),
    ];
}

public sealed class LlmRateLimitsDemo : IDemo
{
    private const string Feedback =
        "We moved our nightly imports to the new scheduler last month. Setup took an afternoon and the retries finally behave the way the " +
        "documentation says they do. The dashboard is fast, but we would like to filter executions by tenant and export the attempts table. " +
        "One of our jobs was throttled for a few minutes during the provider's outage, which is what we wanted, but it took us a while to " +
        "understand why it was waiting. Overall a clear improvement over the cron scripts we had before, and our on-call rotation is quieter.";

    public DemoInfo Info { get; } = new(
        "LLM rate limits: tokens per minute per tenant, HTTP 429",
        "classify-feedback on a model limited to 1000 tokens per minute, per tenant. In a burst of 8 for acme, the calls past acme's tokens for the minute wait for the next one; globex is not held back. One call per round gets HTTP 429 (simulated): rescheduled, not counted as a retry.",
        "Attempts with outcome Throttled; the job Scheduled for the next minute, then Succeeded.",
        "classify-feedback");

    public void Register(CronlynBuilder cronlyn) => cronlyn.AddClassifyFeedbackJob(job =>
    {
        job.Queue = "ai";
        job.Model = "metered";
        job.RateLimitKey(p => p.TenantId);
        job.MaxConcurrency = 2; // so the burst meets the limit one call at a time, not 8 calls at once
    });

    public async Task RunAsync(DemoRound round, CancellationToken cancellationToken)
    {
        for (var i = 0; i < 8; i++)
        {
            await round.Jobs.EnqueueAsync<ClassifyFeedback>(new FeedbackPayload("acme", Feedback), cancellationToken: cancellationToken);
        }

        await round.Jobs.EnqueueAsync<ClassifyFeedback>(new FeedbackPayload("globex", Feedback), cancellationToken: cancellationToken);
        await round.Jobs.EnqueueAsync<ClassifyFeedback>(new FeedbackPayload("globex", $"{Feedback} [demo:429:{Guid.NewGuid():N}]"), cancellationToken: cancellationToken);
    }
}
