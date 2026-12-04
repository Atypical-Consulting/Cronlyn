# Cronlyn.AI

LLM calls as first-class Cronlyn jobs, on `IChatClient` from `Microsoft.Extensions.AI`, so any provider works: OpenAI, Anthropic, Azure, Ollama, a local model. An `LlmJob` gets typed structured output, a token budget per execution, tokens-per-minute limits, HTTP 429 handling that does not consume retries, a daily cost limit per queue, model fallback, and its stored output reused on retry so a call is never billed twice. The package also adds an LLM fallback for plain-English schedules and failure diagnosis.

```bash
dotnet add package Cronlyn.AI --prerelease
```

```csharp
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
```

```csharp
builder.Services.AddKeyedChatClient("primary", primaryChatClient);

builder.Services.AddCronlyn(cronlyn =>
{
    cronlyn.AddAI(ai =>
    {
        ai.AddModel("default", chatClientKey: "primary", model => model.TokensPerMinute = 100_000);
        ai.CostLimit(queue: "ai", perUtcDay: 50m, currency: "EUR");
    });

    cronlyn.AddSummarizeTicketJob(job =>
    {
        job.Queue = "ai";
        job.TokenBudget = 4_000;
    });
});
```

Docs: [LLM jobs](https://atypical-consulting.github.io/Cronlyn/docs/llm-jobs.html). Source and issues: [github.com/Atypical-Consulting/Cronlyn](https://github.com/Atypical-Consulting/Cronlyn). MIT.
