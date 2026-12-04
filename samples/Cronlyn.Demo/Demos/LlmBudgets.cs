using Cronlyn.AI;
using Microsoft.Extensions.AI;

namespace Cronlyn.Demo.Demos;

// Shows: the limits that keep LLM spend bounded.
// - Token budget: "summarize-thread" has TokenBudget = 600 for a long thread. The answer is cut at the budget (MaxOutputTokens), so it
//   is not valid JSON; before the corrective call the budget is spent, and the job is DeadLettered with CRN-LLM-BUDGET-EXCEEDED.
// - Invalid output: the model never returns JSON for "extract-invoice-fields" (simulated); after 3 calls in one execution the job is
//   DeadLettered with CRN-LLM-INVALID-OUTPUT, without going through the retry policy.
// - Daily cost limit: "draft-marketing-copy" runs in the "ai-capped" queue, limited to 0.001 EUR per UTC day at the default model's
//   price (2.50 EUR / 10 EUR per million input / output tokens). After a few drafts the limit is reached: the CostLimitReached warning is
//   logged and the queue's next jobs wait, Scheduled, until 00:00 UTC.
// Visible: the error code on the dead-lettered executions; /cronlyn/jobs/draft-marketing-copy (Scheduled until tomorrow once capped).

public sealed record ThreadPayload(string Thread);

public sealed record ThreadSummary(string Headline, string[] Points);

[CronlynJob("summarize-thread")]
public sealed class SummarizeThread : LlmJob<ThreadPayload, ThreadSummary>
{
    protected override IEnumerable<ChatMessage> BuildPrompt(ThreadPayload payload) =>
    [
        new(ChatRole.System, "Summarize the email thread: a headline, and one point per message."),
        new(ChatRole.User, payload.Thread),
    ];
}

public sealed record InvoicePayload(string Text);

public sealed record InvoiceFields(string Vendor, decimal Amount, string Currency);

[CronlynJob("extract-invoice-fields")]
public sealed class ExtractInvoiceFields : LlmJob<InvoicePayload, InvoiceFields>
{
    protected override IEnumerable<ChatMessage> BuildPrompt(InvoicePayload payload) =>
    [
        new(ChatRole.System, "Extract the vendor, the total amount and the currency of the invoice."),
        new(ChatRole.User, payload.Text),
    ];
}

public sealed record CampaignPayload(string Product);

public sealed record MarketingCopy(string Headline, string Body);

[CronlynJob("draft-marketing-copy")]
public sealed class DraftMarketingCopy : LlmJob<CampaignPayload, MarketingCopy>
{
    protected override IEnumerable<ChatMessage> BuildPrompt(CampaignPayload payload) =>
    [
        new(ChatRole.System, "Write a headline and a two-sentence body for a product announcement. Plain words, no superlatives."),
        new(ChatRole.User, $"{payload.Product}. Audience: .NET developers who run background jobs in production and pay for LLM calls by the token."),
    ];
}

public sealed class LlmBudgetsDemo : IDemo
{
    private static readonly string Thread = string.Join('\n', Enumerable.Range(1, 40).Select(n =>
        $"Message {n}: following up on the migration plan, step {n} needs a review from the platform team before Friday."));

    public DemoInfo Info { get; } = new(
        "LLM budgets, invalid output and daily cost limit",
        "summarize-thread: TokenBudget = 600, DeadLettered with CRN-LLM-BUDGET-EXCEEDED. extract-invoice-fields: no valid JSON after 3 calls, CRN-LLM-INVALID-OUTPUT. draft-marketing-copy: queue ai-capped, 0.001 EUR per UTC day; once reached, its jobs wait for tomorrow.",
        "The error codes on the dead-lettered executions; draft-marketing-copy jobs Scheduled until 00:00 UTC; the CostLimitReached warning in the console.",
        "summarize-thread", "extract-invoice-fields", "draft-marketing-copy");

    public void Register(CronlynBuilder cronlyn)
    {
        cronlyn.AddSummarizeThreadJob(job =>
        {
            job.Queue = "ai";
            job.TokenBudget = 600;
        });
        cronlyn.AddExtractInvoiceFieldsJob(job => job.Queue = "ai");
        cronlyn.AddDraftMarketingCopyJob(job => job.Queue = "ai-capped");
    }

    public async Task RunAsync(DemoRound round, CancellationToken cancellationToken)
    {
        await round.Jobs.EnqueueAsync<SummarizeThread>(new ThreadPayload(Thread), cancellationToken: cancellationToken);
        await round.Jobs.EnqueueAsync<ExtractInvoiceFields>(
            new InvoicePayload("ACME SUPPLIES - Invoice 2026-118 - 3 x support plan ... total due see attached PDF [demo:always-invalid]"), cancellationToken: cancellationToken);
        await round.Jobs.EnqueueAsync<DraftMarketingCopy>(new CampaignPayload($"Cronlyn 1.{round.Number}: cost limits per queue"), cancellationToken: cancellationToken);
    }
}
