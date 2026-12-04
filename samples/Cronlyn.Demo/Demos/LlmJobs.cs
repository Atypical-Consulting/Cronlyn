using System.Collections.Concurrent;
using Cronlyn.AI;
using Microsoft.Extensions.AI;

namespace Cronlyn.Demo.Demos;

// Shows: LLM jobs (Cronlyn.AI). "summarize-ticket" is an LlmJob<TicketPayload, TicketSummary>: the model is asked for JSON matching
// TicketSummary and its output is parsed into one. Each attempt records llm.alias, llm.model, llm.input_tokens and llm.output_tokens.
// - Invalid structured output: one ticket per round makes the model answer with text first; Cronlyn retries the call within the same
//   execution with the validation error added to the prompt, and the second answer is valid.
// - No double billing: for one ticket in four, saving the summary fails once after the output arrived; the retry reuses the stored
//   output and makes no provider call (its attempt has no llm.* tokens).
// The model behind the "default" alias is the scripted demo model unless Llm:Endpoint and Llm:Model are set (see README).
// Visible: /cronlyn/jobs/summarize-ticket; an execution's Result (the parsed JSON) and its attempts' metadata.

public sealed record TicketPayload(string TenantId, int TicketId, string Text);

public sealed record TicketSummary(string Title, string Category, string[] ActionItems);

/// <summary>Stands in for the app's ticket database. Fails once for one ticket in four, after the model's output was stored.</summary>
public sealed class TicketStore(ILogger<TicketStore> logger)
{
    private static readonly ConcurrentDictionary<int, bool> FailedOnce = new();

    public Task SaveSummaryAsync(int ticketId, TicketSummary summary, CancellationToken cancellationToken)
    {
        if (ticketId % 4 == 0 && FailedOnce.TryAdd(ticketId, true))
        {
            throw new TimeoutException($"The ticket store timed out while saving the summary of ticket {ticketId}.");
        }

        logger.LogInformation("Saved summary of ticket {TicketId}: [{Category}] {Title}", ticketId, summary.Category, summary.Title);
        return Task.CompletedTask;
    }
}

[CronlynJob("summarize-ticket")]
public sealed class SummarizeTicket(TicketStore tickets) : LlmJob<TicketPayload, TicketSummary>
{
    protected override IEnumerable<ChatMessage> BuildPrompt(TicketPayload payload) =>
    [
        new(ChatRole.System, "Summarize the support ticket. Use one of: billing, bug, question."),
        new(ChatRole.User, payload.Text),
    ];

    protected override Task HandleOutputAsync(TicketPayload payload, TicketSummary output, CancellationToken cancellationToken)
        => tickets.SaveSummaryAsync(payload.TicketId, output, cancellationToken);
}

public sealed class LlmJobsDemo : IDemo
{
    private static readonly string[] Tickets =
    [
        "I was charged twice for my November invoice. Please refund the second payment, the order number is 4411.",
        "The export to CSV fails with an error 500 every time I select more than 10000 rows. It worked last week.",
        "How do I add a second administrator to our workspace? I cannot find the setting in the team page.",
        "The mobile app crashes when I open a shared project from a push notification on Android 15.",
    ];

    public DemoInfo Info { get; } = new(
        "LLM jobs: structured output, usage, no double billing",
        "summarize-ticket is an LlmJob<TicketPayload, TicketSummary>. One ticket per round gets an invalid first answer, fixed within the same execution. One in four fails to save after the output arrived: the retry reuses the stored output without calling the provider.",
        "An execution's Result (parsed JSON) and its attempts' llm.* metadata; the retried ones have a second attempt with no llm.* tokens.",
        "summarize-ticket");

    public void Register(CronlynBuilder cronlyn)
    {
        cronlyn.AddAI(ai =>
        {
            // Chat clients are registered by DemoChatClients: "primary" (scripted, or your LLM) and "unstable" (always down).
            ai.AddModel("default", chatClientKey: "primary", model =>
                model.Price = new ModelPrice(InputPerMillionTokens: 2.50m, OutputPerMillionTokens: 10m, Currency: "EUR"));
            ai.AddModel("metered", chatClientKey: "primary", model => model.TokensPerMinute = 1_000);
            ai.AddModel("unstable", chatClientKey: "unstable", model => model.FallbackTo = "default");

            ai.CostLimit(queue: "ai-capped", perUtcDay: 0.001m, currency: "EUR");
        });

        cronlyn.Services.AddScoped<TicketStore>();
        cronlyn.AddSummarizeTicketJob(job =>
        {
            job.Queue = "ai";
            job.TokenBudget = 4_000;
            job.Retry = RetryPolicy.Exponential(attempts: 3, initialDelay: TimeSpan.FromSeconds(1));
        });
    }

    public async Task RunAsync(DemoRound round, CancellationToken cancellationToken)
    {
        for (var i = 0; i < 2; i++)
        {
            var ticketId = 100 + round.Number * 2 + i;
            var text = Tickets[ticketId % Tickets.Length] + (i == 1 ? " [demo:invalid-once]" : "");
            await round.Jobs.EnqueueAsync<SummarizeTicket>(new TicketPayload("acme", ticketId, text), cancellationToken: cancellationToken);
        }
    }
}
