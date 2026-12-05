# LLM jobs

An LLM call is not like other jobs. It costs money, the provider limits how fast you can call it, and its output is not deterministic. `Cronlyn.AI` makes it a dedicated job type built on `IChatClient` from `Microsoft.Extensions.AI`, so it works with any provider: OpenAI, Anthropic, Azure, Ollama, a local model.

```bash
dotnet add package Cronlyn.AI
```

## Register models

Register your chat clients the usual `Microsoft.Extensions.AI` way, then give Cronlyn a model alias for each:

```csharp
builder.Services.AddKeyedChatClient("primary", primaryChatClient);
builder.Services.AddKeyedChatClient("local", ollamaChatClient);

builder.Services.AddCronlyn(cronlyn =>
{
    cronlyn.AddAI(ai =>
    {
        ai.AddModel("default", chatClientKey: "primary", model =>
        {
            model.TokensPerMinute = 100_000;
            model.FallbackTo = "backup";
            model.Price = new ModelPrice(InputPerMillionTokens: 2.50m, OutputPerMillionTokens: 10m, Currency: "EUR");
        });
        ai.AddModel("backup", chatClientKey: "local");

        ai.CostLimit(queue: "ai", perUtcDay: 50m, currency: "EUR");
    });

    cronlyn.AddSummarizeTicketJob(job =>
    {
        job.Queue = "ai";
        job.TokenBudget = 4_000;
    });
});
```

Jobs use the `default` alias unless they set `job.Model`.

## Write an LLM job

```csharp
public sealed record TicketPayload(string TenantId, int TicketId, string Text);
public sealed record TicketSummary(string Title, string Category, string[] ActionItems);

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

- The model is asked for JSON matching the `TicketSummary` schema, and its output is parsed into a `TicketSummary`.
- The job result stores the input tokens, the output tokens and the model name, in the attempt's metadata (`JobAttempt.Metadata`): `llm.input_tokens`, `llm.output_tokens`, `llm.model` (the model the provider reports) and `llm.alias`.
- An `LlmJob` is an `IJob<TPayload, TOutput>`, so it can feed a later job in a [chain](workflows.md#continuations).

## Invalid structured output

When the model returns JSON that does not match the schema, the call is retried up to 2 times within the same execution, with the validation error added to the prompt. If every call is invalid, the job moves to `DeadLettered` with code `CRN-LLM-INVALID-OUTPUT`, without going through the [retry policy](execution.md#retries). Change the count with `job.StructuredOutputRetries`.

## Provider rate limits (HTTP 429)

When the provider answers HTTP 429 with a `Retry-After` header (for example 20 seconds):

- the job is rescheduled after that delay,
- the attempt does not count toward the [retry policy](execution.md#retries),
- the attempt does not count toward the [model fallback](#model-fallback) either,
- every other job using the same chat client (the same `chatClientKey`) is held back for the same delay.

A job throttled for more than 1 hour in total moves to `DeadLettered` with code `CRN-LLM-RATE-LIMITED`, so a provider that keeps refusing cannot loop a job forever. A job waits at least 1 second after a 429: `Retry-After: 0`, or a date already past, counts as 1 second, so it never calls the provider again at once.

Cronlyn recognizes HTTP 429 from the exception the chat client throws: `System.ClientModel.ClientResultException` (used by the OpenAI and Azure SDKs) or `HttpRequestException`, with status 429. It reads `Retry-After` from the response; without one, it waits the next delay of the job's retry policy, still without counting the attempt. Turn off the SDK's own retries (for the OpenAI SDK, `RetryPolicy = new ClientRetryPolicy(maxRetries: 0)` in the client options), or the SDK retries the 429 itself and holds a worker while it waits.

## Tokens per minute

With `model.TokensPerMinute = 100_000`, Cronlyn adds up the tokens (input and output) that the provider reports for the calls of the current clock minute. Once they reach 100000, the next jobs on that model wait in the queue until the next minute instead of calling the provider.

### Apply the limit per tenant

```csharp
cronlyn.AddSummarizeTicketJob(job => job.RateLimitKey(p => p.TenantId));
```

With a rate-limit key, the model's limit applies per key: each tenant gets its own 100000 tokens per minute. `RateLimitKey` belongs to every job, not only LLM jobs: the same key applies to the job's own [rate limit](execution.md#rate-limits), if it has one. When tenant `a` has used its tokens for the minute and has 1000 jobs waiting, a job enqueued by tenant `b` still calls the provider in the current minute.

## Token budget per execution

With `job.TokenBudget = 4_000`:

- the budget counts input and output tokens of every call of the execution, structured-output retries included,
- each call's `ChatOptions.MaxOutputTokens` is capped to what is left of the budget,
- once the execution's calls have used 4000 tokens, the job moves to `DeadLettered` with code `CRN-LLM-BUDGET-EXCEEDED`,
- no further provider call is made for that execution.

## Daily cost limit

Cronlyn estimates the cost of each call from the token counts the provider reports and the prices you configured; a model without a price counts as free. When the estimated cost of the calls made by a queue's jobs since 00:00 UTC reaches its limit (50 EUR above):

- jobs in that queue that have not started wait until the next UTC day; running jobs finish,
- a `CostLimitReached` event is logged at warning level.

The limit holds across concurrent jobs and nodes. Before each provider call, Cronlyn reserves the call's estimated cost in one atomic increment of the queue's daily counter in storage, and settles the reservation with the real cost when the provider answers (or releases it when the call fails). The estimate is the prompt's characters / 4 as input tokens and the call's `MaxOutputTokens` (the rest of the [token budget](#token-budget-per-execution)) as output tokens, or as many output tokens as input tokens without a budget. A call goes ahead only if the counter, settled costs and in-flight reservations together, was below the limit before its reservation. So:

- the day's total is at most the limit plus the estimate of one call, as long as no call costs more than its estimate; a call that costs more adds the difference (set a token budget to make the estimate an upper bound);
- with a limit of 1 EUR and calls estimated and charged at 0.30 EUR each, 10 jobs started at once make 4 calls (1.20 EUR), and the 6 others wait until the next UTC day;
- [batch](#batch-processing) results are charged when they arrive, with no reservation.

### Cost per execution and per day

The estimate is recorded whether or not a queue has a limit, for every call to a model with a price:

- each attempt's metadata carries `llm.cost`, the estimated cost of its calls (invariant culture, for example `0.000125`), and `llm.currency`, the price's currency (`EUR`). A call of 10 input and 10 output tokens at 2.50 and 10 EUR per million costs 0.000125 EUR;
- the spend of every LLM job, per UTC day and currency, is added up in storage and kept for 32 days;
- every call, priced or not, also adds 1 call, its input and output tokens and its estimated cost (for a model with a price) to counters per UTC day, job and model alias, kept 2 days, with each job's last token budget hit and each queue that reached its daily cost limit.

The [dashboard's LLM usage page](dashboard.md#llm-usage) shows them: the spend of the last 7 UTC days, and today's calls, tokens and cost by job and by model, with the budget hits. An execution's sheet shows its cost and tokens per attempt.

## Model fallback

With `model.FallbackTo = "backup"`, when the primary provider is unavailable for 3 consecutive attempts (the call throws, for example a timeout or an HTTP 5xx), the job's next attempts run on the `backup` model. These attempts go through the [retry policy](execution.md#retries) as usual; HTTP 429 and invalid output do not count. The fallback is recorded on the execution: the attempts that run on the fallback model carry `llm.fallback` (for example `default -> backup`) in their metadata. Change the count with `model.FallbackAfter`.

## No double billing

The model's valid output is stored as soon as it arrives, before `HandleOutputAsync` runs. If the job fails or crashes after that point and is retried, the stored output is reused and the provider is not called again.

## Tracing

LLM calls produce spans that follow the OpenTelemetry GenAI conventions: model name (`gen_ai.request.model`), input tokens (`gen_ai.usage.input_tokens`), output tokens (`gen_ai.usage.output_tokens`). The span also carries the model the provider reports (`gen_ai.response.model`). Prompt and response content (`gen_ai.input.messages`, `gen_ai.output.messages`) are not recorded unless you set `ai.RecordContent = true`.

## Jobs as tools for an LLM

Any job type allowed as a tool can be handed to an LLM as an `AIFunction`:

```csharp
cronlyn.AddGenerateReportJob(job => job.AllowAsTool("Generates the monthly sales report for a region"));
```

```csharp
AIFunction tool = jobs.AsAIFunction<GenerateReport>(); // jobs is the IJobScheduler
ChatResponse response = await chatClient.GetResponseAsync(messages, new ChatOptions { Tools = [tool] });
```

The function's JSON schema matches the job's payload. When the model calls it (the chat client needs function invocation, `UseFunctionInvocation()`), the job is enqueued and the function returns the job id. A job not allowed as a tool cannot be turned into one: `AsAIFunction` throws a `CronlynException` with code `CRN-LLM-TOOL-NOT-ALLOWED`.

## Batch processing

Batch APIs cost less, for work that is not urgent. Give a job type the mode `Batch`:

```csharp
cronlyn.AddClassifyReviewJob(job =>
{
    job.Mode = LlmJobMode.Batch;
    job.BatchWindow = TimeSpan.FromMinutes(10); // the default
});
```

- Jobs of that type enqueued during a batch window (for example 500 `classify-review` jobs) are grouped and sent as one provider batch when the window closes. Windows are aligned on the UTC clock: with 10 minutes, they close at :00, :10, :20...
- Until then the jobs wait, `Scheduled`, without calling the provider. Once the batch is sent, they check for their results once per window.
- Each job completes when its result is available. The rest is as usual: structured output, stored output, token usage, cost.
- If the provider has no batch API, the jobs run one by one as usual.

`IChatClient` has no batch API, so a chat client that supports one exposes `IChatBatchClient` through `GetService`: `SubmitBatchAsync` sends the requests and returns the batch id; `GetBatchResultsAsync` returns the responses by request id once the batch has finished, and null while it runs. A request missing from a finished batch is sent again on its own.
