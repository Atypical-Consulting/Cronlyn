using System.ClientModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Cronlyn.Engine;
using Cronlyn.Storage;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Cronlyn.AI;

/// <summary>
/// Runs the provider calls of an <see cref="LlmJob{TPayload, TOutput}"/> execution: stored output, model fallback, chat-client holds after
/// HTTP 429, tokens per minute, token budget, structured-output retries, usage and cost accounting.
/// State that must survive a retry or another node lives in the storage: per execution in scope <c>job:{id}</c>, shared in counters.
/// </summary>
internal sealed partial class LlmRuntime(CronlynAIBuilder ai, JobRegistry registry, TimeProvider time, ILogger<LlmRuntime> logger, SecretRedactor redactor)
{
    internal const string SharedScope = "cronlyn.ai";
    internal const string InvalidOutputPrefix = "Your previous answer does not match the JSON schema:";

    private const string OutputKey = "llm.output";
    private const string TokensKey = "llm.tokens";
    private const string UnavailableKey = "llm.unavailable";
    private const string ThrottledKey = "llm.throttled";
    private const string BatchKey = "llm.batch";

    private static readonly TimeSpan MaxThrottled = TimeSpan.FromHours(1);

    // Retry-After counts whole seconds: "0", or a date already past, means "in under a second". Calling again at once would loop on the
    // provider without ever adding to the throttled total, so a 429 always waits at least this long.
    private static readonly TimeSpan MinThrottle = TimeSpan.FromSeconds(1);

    public async Task<TOutput> RunAsync<TPayload, TOutput>(TPayload payload, Func<IEnumerable<ChatMessage>> prompt, JobContext context, CancellationToken cancellationToken)
    {
        var job = registry.Find(context.JobName) ?? throw new InvalidOperationException($"Job '{context.JobName}' is not registered.");
        var typeInfo = (JsonTypeInfo<TOutput>)job.ResultTypeInfo!;
        var storage = context.Services.GetRequiredService<IJobStorage>();
        var scope = $"job:{context.JobId}";

        // No double billing: a valid output stored by an earlier attempt is reused.
        if (await storage.GetValueAsync(scope, OutputKey, cancellationToken) is { } stored)
        {
            return JsonSerializer.Deserialize(stored, typeInfo)!;
        }

        var alias = job.Options.Model ?? "default";
        var model = GetModel(alias);
        var unavailable = (int)await GetLongAsync(storage, scope, UnavailableKey, cancellationToken);
        var fellBack = model.FallbackTo is not null && unavailable >= model.FallbackAfter;
        if (fellBack)
        {
            AttemptMetadata.Set(context, "llm.fallback", $"{alias} -> {model.FallbackTo}");
            alias = model.FallbackTo!;
            model = GetModel(alias);
        }

        var client = ResolveClient(context.Services, model)
            ?? throw new InvalidOperationException($"No IChatClient is registered for the model alias '{alias}' (chat client key '{model.ChatClientKey}').");
        var rateLimitKey = job.Options.RateLimitKeySelector is { } key ? key(payload) : "*";
        var budget = job.Options.TokenBudget;
        var used = await GetLongAsync(storage, scope, TokensKey, cancellationToken);
        var messages = prompt().ToList();
        long inputTokens = 0, outputTokens = 0;
        var batches = job.Options.Mode == LlmJobMode.Batch ? client.GetService<IChatBatchClient>() : null;

        for (var call = 0; ; call++)
        {
            await WaitForLimitsAsync(storage, model, rateLimitKey, cancellationToken);
            if (budget is { } limit && used >= limit)
            {
                await RecordUsageAsync(logger, () => LlmSpend.BudgetExceededAsync(storage, job.Name, time.GetUtcNow(), used, limit, cancellationToken));
                throw new CronlynException(
                    CronlynErrorCodes.LlmBudgetExceeded,
                    $"Job '{job.Name}' used {used} of its {limit} tokens; no further call is made for this execution.",
                    "Raise job.TokenBudget, or shorten the prompt.");
            }

            var options = new ChatOptions
            {
                ResponseFormat = ChatResponseFormat.ForJsonSchema<TOutput>(typeInfo.Options, typeof(TOutput).Name),
                MaxOutputTokens = budget is { } total ? (int)(total - used) : null,
            };

            var now = time.GetUtcNow();
            var response = call == 0 && batches is not null
                ? await FromBatchAsync(batches, storage, scope, context, job, messages, options, cancellationToken)
                : null;

            // A direct call reserves its estimated cost first, atomically, and settles it with the real cost after (batch results come
            // already paid for: they are charged when they arrive).
            var reserved = response is null ? await ReserveAsync(storage, model, context.Queue, now, messages, options, cancellationToken) : 0;
            try
            {
                response ??= await LlmCalls.GetResponseAsync(client, model, messages, options, ai.RecordContent, context.JobId, redactor, cancellationToken);
            }
            catch (Exception exception) when (IsRateLimited(exception, now, out var retryAfter))
            {
                await ReleaseAsync(storage, context.Queue, now, reserved);
                throw await OnRateLimitedAsync(storage, scope, model, retryAfter, context, job, exception, cancellationToken);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                // The provider is unavailable (timeout, HTTP 5xx...): counts toward the model fallback, then the retry policy decides.
                await ReleaseAsync(storage, context.Queue, now, reserved);
                await storage.SetValueAsync(scope, UnavailableKey, (unavailable + 1).ToString(CultureInfo.InvariantCulture), null, cancellationToken);
                throw;
            }
            catch (Exception)
            {
                await ReleaseAsync(storage, context.Queue, now, reserved);
                throw;
            }

            if (unavailable > 0 && !fellBack)
            {
                unavailable = 0;
                await storage.SetValueAsync(scope, UnavailableKey, "0", null, cancellationToken);
            }

            var input = response.Usage?.InputTokenCount ?? 0;
            var output = response.Usage?.OutputTokenCount ?? 0;
            inputTokens += input;
            outputTokens += output;
            used += input + output;
            await storage.SetValueAsync(scope, TokensKey, used.ToString(CultureInfo.InvariantCulture), null, cancellationToken);
            await AccountAsync(storage, model, rateLimitKey, context.Queue, now, input, output, reserved, cancellationToken);
            await RecordUsageAsync(logger, () => LlmSpend.AddCallAsync(
                storage, job.Name, alias, now, input, output, model.Price?.Currency, model.Price is { } callPrice ? Cost(callPrice, input, output) : 0, cancellationToken));

            AttemptMetadata.Set(context, "llm.alias", alias);
            AttemptMetadata.Set(context, "llm.model", response.ModelId ?? alias);
            AttemptMetadata.Set(context, "llm.input_tokens", inputTokens.ToString(CultureInfo.InvariantCulture));
            AttemptMetadata.Set(context, "llm.output_tokens", outputTokens.ToString(CultureInfo.InvariantCulture));
            if (model.Price is { } price)
            {
                AttemptMetadata.Set(context, LlmSpend.CostKey, LlmSpend.Format(Cost(price, inputTokens, outputTokens)));
                AttemptMetadata.Set(context, LlmSpend.CurrencyKey, price.Currency);
            }

            string error;
            try
            {
                if (JsonSerializer.Deserialize(response.Text, typeInfo) is { } result)
                {
                    await storage.SetValueAsync(scope, OutputKey, response.Text, null, cancellationToken);
                    return result;
                }

                error = "the answer is null.";
            }
            catch (JsonException exception)
            {
                error = exception.Message;
            }

            if (call >= job.Options.StructuredOutputRetries)
            {
                throw new CronlynException(
                    CronlynErrorCodes.LlmInvalidOutput,
                    $"Job '{job.Name}': the model's output did not match the {typeof(TOutput).Name} schema after {call + 1} calls. Last error: {error}",
                    "Make the prompt describe the expected JSON, simplify the output type, or raise job.StructuredOutputRetries.");
            }

            messages.Add(new ChatMessage(ChatRole.Assistant, response.Text));
            messages.Add(new ChatMessage(ChatRole.User, $"{InvalidOutputPrefix} {error} Answer again with JSON only."));
        }
    }

    /// <summary>
    /// Batch mode: the first run joins the batch of the current window (aligned on the UTC clock) and waits for it to close; after it closes,
    /// one job submits the batch, and every job waits (one window at a time) for the results. Null: call the provider directly.
    /// </summary>
    private async Task<ChatResponse?> FromBatchAsync(
        IChatBatchClient batches, IJobStorage storage, string scope, JobContext context, JobDefinition job, List<ChatMessage> messages, ChatOptions options, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var window = job.Options.BatchWindow;
        if (await storage.GetValueAsync(scope, BatchKey, cancellationToken) is not { } batch)
        {
            var closes = new DateTimeOffset(now.UtcTicks - now.UtcTicks % window.Ticks, TimeSpan.Zero) + window;
            batch = $"{SharedScope}:batch:{job.Name}:{closes.UtcTicks}";
            var number = await storage.IncrementCounterAsync($"{batch}:count", 1, closes.AddDays(2), cancellationToken);
            await storage.SetValueAsync(batch, $"request:{number}", JsonSerializer.Serialize(
                new BatchEntry(context.JobId.ToString(), messages, options.MaxOutputTokens), AIJsonUtilities.DefaultOptions), closes.AddDays(2), cancellationToken);
            await storage.SetValueAsync(scope, BatchKey, batch, null, cancellationToken);
            throw new JobThrottledException(closes, $"Job '{job.Name}' waits for its batch window to close at {closes:O}.") { Reason = BatchReason };
        }

        var closesAt = new DateTimeOffset(long.Parse(batch[(batch.AsSpan().LastIndexOf(':') + 1)..], CultureInfo.InvariantCulture), TimeSpan.Zero);
        if (now < closesAt)
        {
            throw new JobThrottledException(closesAt, $"Job '{job.Name}' waits for its batch window to close at {closesAt:O}.") { Reason = BatchReason };
        }

        var expires = closesAt.AddDays(2);
        var batchId = await storage.GetValueAsync(batch, "id", cancellationToken);
        if (batchId is null)
        {
            // ponytail: a counter as a lock; a node that dies while submitting leaves it taken, and the batch's jobs wait until it expires.
            var submitting = $"{batch}:submitting";
            if (await storage.IncrementCounterAsync(submitting, 1, expires, cancellationToken) != 1)
            {
                await storage.IncrementCounterAsync(submitting, -1, expires, cancellationToken);
                throw new JobThrottledException(now.AddSeconds(1), $"Another job is submitting the batch of '{job.Name}'.") { Reason = BatchReason };
            }

            try
            {
                // Checked again under the lock: a job that read no id just before another one submitted the batch and released the lock
                // would otherwise submit a second batch.
                batchId = await storage.GetValueAsync(batch, "id", cancellationToken) ?? await SubmitBatchAsync();
            }
            finally
            {
                await storage.IncrementCounterAsync(submitting, -1, expires, CancellationToken.None);
            }
        }

        return await batches.GetBatchResultsAsync(batchId, cancellationToken) is { } results
            ? results.GetValueOrDefault(context.JobId.ToString())
            : throw new JobThrottledException(now + window, $"The batch of '{job.Name}' has not finished; checking again at {now + window:O}.") { Reason = BatchReason };

        async Task<string> SubmitBatchAsync()
        {
            var count = await storage.IncrementCounterAsync($"{batch}:count", 0, expires, cancellationToken);
            var requests = new List<ChatBatchRequest>();
            for (var i = 1; i <= count; i++)
            {
                if (await storage.GetValueAsync(batch, $"request:{i}", cancellationToken) is { } json
                    && JsonSerializer.Deserialize<BatchEntry>(json, AIJsonUtilities.DefaultOptions) is { } entry)
                {
                    var requestOptions = options.Clone();
                    requestOptions.MaxOutputTokens = entry.MaxOutputTokens;
                    requests.Add(new ChatBatchRequest(entry.Id, entry.Messages, requestOptions));
                }
            }

            var id = await batches.SubmitBatchAsync(requests, cancellationToken);
            await storage.SetValueAsync(batch, "id", id, expires, cancellationToken);
            return id;
        }
    }

    private sealed record BatchEntry(string Id, List<ChatMessage> Messages, int? MaxOutputTokens);

    internal static IChatClient? ResolveClient(IServiceProvider services, LlmModelOptions model) => model.ChatClientKey is null
        ? services.GetService<IChatClient>()
        : services.GetKeyedService<IChatClient>(model.ChatClientKey);

    internal static DateTimeOffset UtcDay(DateTimeOffset now) => LlmSpend.UtcDay(now);

    internal static string CostKey(string queue, DateTimeOffset day) => $"{SharedScope}:cost:{queue}:{day:yyyyMMdd}";

    internal static long ToMicros(decimal amount) => LlmSpend.ToMicros(amount);

    /// <summary>Recognizes HTTP 429 from the exceptions chat clients throw, and reads <c>Retry-After</c> when the response has one.</summary>
    internal static bool IsRateLimited(Exception exception, DateTimeOffset now, out TimeSpan? retryAfter)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            switch (current)
            {
                case ClientResultException { Status: 429 } clientResult:
                    retryAfter = clientResult.GetRawResponse() is { } response && response.Headers.TryGetValue("Retry-After", out var value)
                        ? ParseRetryAfter(value, now)
                        : null;
                    return true;
                case HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests }:
                    retryAfter = null;
                    return true;
            }
        }

        retryAfter = null;
        return false;
    }

    private static TimeSpan? ParseRetryAfter(string? value, DateTimeOffset now)
    {
        if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
        {
            return TimeSpan.FromSeconds(seconds);
        }

        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
            ? at > now ? at - now : TimeSpan.Zero
            : null;
    }

    private LlmModelOptions GetModel(string alias) => ai.Models.TryGetValue(alias, out var model)
        ? model
        : throw new InvalidOperationException($"Unknown model alias '{alias}'. Register it with ai.AddModel(\"{alias}\", ...).");

    private async Task<Exception> OnRateLimitedAsync(
        IJobStorage storage, string scope, LlmModelOptions model, TimeSpan? retryAfter, JobContext context, JobDefinition job, Exception error, CancellationToken cancellationToken)
    {
        var delay = retryAfter ?? await NextRetryDelayAsync(storage, context, job, error, cancellationToken);
        if (delay < MinThrottle)
        {
            delay = MinThrottle;
        }

        var throttled = TimeSpan.FromTicks(await GetLongAsync(storage, scope, ThrottledKey, cancellationToken)) + delay;
        if (throttled > MaxThrottled)
        {
            return new CronlynException(
                CronlynErrorCodes.LlmRateLimited,
                $"Job '{job.Name}' was throttled by the provider (HTTP 429) for more than {MaxThrottled.TotalHours} hour in total.",
                "Lower the load on this model (TokensPerMinute, MaxConcurrency) or raise the provider's rate limit, then replay the job.",
                error);
        }

        await storage.SetValueAsync(scope, ThrottledKey, throttled.Ticks.ToString(CultureInfo.InvariantCulture), null, cancellationToken);
        var until = time.GetUtcNow() + delay;
        await storage.SetValueAsync(SharedScope, HoldKey(model), until.ToString("O", CultureInfo.InvariantCulture), until, cancellationToken);
        return new JobThrottledException(until, $"The provider answered HTTP 429; job '{job.Name}' retries at {until:O}.") { Reason = ProviderRateLimitReason };
    }

    /// <summary>Without <c>Retry-After</c>: the next delay of the retry policy (the provider's, else the job's), the attempt still not counted.</summary>
    [SuppressMessage("Security", "CA5394:Do not use insecure randomness", Justification = "Retry jitter spreads load; it protects nothing.")]
    private async Task<TimeSpan> NextRetryDelayAsync(IJobStorage storage, JobContext context, JobDefinition job, Exception error, CancellationToken cancellationToken)
    {
        var execution = await storage.GetJobAsync(context.JobId, cancellationToken);
        var attempts = await storage.GetAttemptsAsync(context.JobId, cancellationToken);
        var counted = 1 + attempts.Count(a => a.Number > (execution?.RetryBudgetStart ?? 0) && a.Number != context.Attempt && a.CountsTowardRetries);
        var policy = await RetryPolicies.ResolveAsync(context.Services.GetRequiredService<IServiceScopeFactory>(), job, execution?.RecurringJobName, context.Attempt, error, logger, cancellationToken);
        return policy.GetDelay(counted, Random.Shared.NextDouble());
    }

    /// <summary>Throttles the job, without calling the provider, while its chat client is held back or its tokens-per-minute limit is reached.</summary>
    private async Task WaitForLimitsAsync(IJobStorage storage, LlmModelOptions model, string rateLimitKey, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        if (await storage.GetValueAsync(SharedScope, HoldKey(model), cancellationToken) is { } held
            && DateTimeOffset.Parse(held, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind) is var until
            && until > now)
        {
            throw new JobThrottledException(until, $"Chat client '{model.ChatClientKey}' is held back after an HTTP 429 until {until:O}.") { Reason = ProviderRateLimitReason };
        }

        if (model.TokensPerMinute is { } limit)
        {
            var minute = RateLimiter.WindowStart(now, OneMinute);
            var used = await RateLimiter.AddAsync(storage, TokensPerMinuteKey(model, rateLimitKey, minute), 0, minute, OneMinute, cancellationToken);
            if (used >= limit)
            {
                throw new JobThrottledException(minute + OneMinute, $"Model '{model.Alias}' used {used} of its {limit} tokens this minute (key '{rateLimitKey}').")
                {
                    Reason = TokensPerMinuteReason,
                };
            }
        }
    }

    private async Task AccountAsync(
        IJobStorage storage, LlmModelOptions model, string rateLimitKey, string queue, DateTimeOffset now, long input, long output, long reserved,
        CancellationToken cancellationToken)
    {
        if (model.TokensPerMinute is not null && input + output > 0)
        {
            var minute = RateLimiter.WindowStart(now, OneMinute);
            await RateLimiter.AddAsync(storage, TokensPerMinuteKey(model, rateLimitKey, minute), input + output, minute, OneMinute, cancellationToken);
        }

        if (model.Price is not { } price)
        {
            return;
        }

        var amount = Cost(price, input, output);
        if (amount > 0)
        {
            await LlmSpend.AddAsync(storage, price.Currency, now, amount, cancellationToken);
        }

        if (ai.CostLimits.FirstOrDefault(l => l.Queue == queue) is not { } limit)
        {
            return;
        }

        // Settles the reservation: the queue's counter now holds the real cost of this call (a call that cost nothing gives it all back).
        var cost = ToMicros(amount);
        if (cost == reserved)
        {
            return;
        }

        var day = UtcDay(now);
        var spent = await storage.IncrementCounterAsync(CostKey(queue, day), cost - reserved, day.AddDays(2), cancellationToken);
        if (spent >= ToMicros(limit.PerUtcDay))
        {
            await CostLimitReachedAsync(storage, logger, limit, day);
        }
    }

    /// <summary>
    /// Reserves the estimated cost of the next call in the queue's daily counter, in one atomic increment: the call may go only if the
    /// counter (real costs plus the reservations of the calls in flight) was below the limit before it. Otherwise the reservation is taken
    /// back and the job waits until the next UTC day. Returns the reservation, in micro units; 0 without a price or a limit.
    /// </summary>
    private async Task<long> ReserveAsync(
        IJobStorage storage, LlmModelOptions model, string queue, DateTimeOffset now, IReadOnlyList<ChatMessage> messages, ChatOptions options, CancellationToken cancellationToken)
    {
        if (model.Price is not { } price || ai.CostLimits.FirstOrDefault(l => l.Queue == queue) is not { } limit)
        {
            return 0;
        }

        var (input, output) = EstimateTokens(messages, options);
        var estimate = ToMicros(Cost(price, input, output));
        var day = UtcDay(now);
        var spent = await storage.IncrementCounterAsync(CostKey(queue, day), estimate, day.AddDays(2), cancellationToken);
        if (spent - estimate < ToMicros(limit.PerUtcDay))
        {
            return estimate;
        }

        await storage.IncrementCounterAsync(CostKey(queue, day), -estimate, day.AddDays(2), CancellationToken.None);
        await CostLimitReachedAsync(storage, logger, limit, day);
        throw new JobThrottledException(day.AddDays(1), $"Queue '{queue}' reached its daily cost limit of {limit.PerUtcDay} {limit.Currency}.") { Reason = CostLimitReason };
    }

    /// <summary>Gives a reservation back when its call failed before the provider reported any usage.</summary>
    private static async Task ReleaseAsync(IJobStorage storage, string queue, DateTimeOffset now, long reserved)
    {
        if (reserved > 0)
        {
            var day = UtcDay(now);
            await storage.IncrementCounterAsync(CostKey(queue, day), -reserved, day.AddDays(2), CancellationToken.None);
        }
    }

    /// <summary>
    /// The tokens a call is reserved for: the prompt's characters / 4 (rounded up) as input, and the call's <c>MaxOutputTokens</c> (what is
    /// left of the job's token budget) as output, or as many output tokens as input tokens without a budget.
    /// </summary>
    internal static (long Input, long Output) EstimateTokens(IEnumerable<ChatMessage> messages, ChatOptions options)
    {
        var input = (messages.Sum(m => (long)m.Text.Length) + 3) / 4;
        return (input, options.MaxOutputTokens ?? input);
    }

    /// <summary>Logs <c>CostLimitReached</c> and records it for the dashboard, once per queue and UTC day, across nodes.</summary>
    internal static async Task CostLimitReachedAsync(IJobStorage storage, ILogger logger, QueueCostLimit limit, DateTimeOffset day)
    {
        if (await storage.IncrementCounterAsync(CostKey(limit.Queue, day) + ":reached", 1, day.AddDays(2), CancellationToken.None) == 1)
        {
            LogCostLimitReached(logger, limit.Queue, limit.PerUtcDay, limit.Currency, day.AddDays(1));
            await RecordUsageAsync(logger, () => LlmSpend.CostLimitReachedAsync(storage, limit.Queue, day, limit.PerUtcDay, limit.Currency, CancellationToken.None));
        }
    }

    /// <summary>
    /// Writes what only the dashboard's LLM usage page reads. A failure is logged and the attempt goes on: failing it after a paid call would
    /// bill the call again on the retry.
    /// </summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Whatever the storage throws, the usage is only shown; the attempt must not fail for it.")]
    internal static async Task RecordUsageAsync(ILogger logger, Func<Task> write)
    {
        try
        {
            await write();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogUsageNotRecorded(logger, exception);
        }
    }

    /// <summary>The estimated cost of <paramref name="input"/> and <paramref name="output"/> tokens at <paramref name="price"/>.</summary>
    private static decimal Cost(ModelPrice price, long input, long output)
        => (input * price.InputPerMillionTokens + output * price.OutputPerMillionTokens) / 1_000_000m;

    private static readonly TimeSpan OneMinute = TimeSpan.FromMinutes(1);

    /// <summary>The reasons of throttled LLM attempts, in their metadata (<see cref="Engine.RateLimiter.ThrottledKey"/>).</summary>
    internal const string CostLimitReason = RateLimiter.CostLimitReason, TokensPerMinuteReason = RateLimiter.TokensPerMinuteReason,
        ProviderRateLimitReason = RateLimiter.ProviderRateLimitReason, BatchReason = RateLimiter.BatchReason;

    private static string HoldKey(LlmModelOptions model) => $"hold:{model.ChatClientKey}";

    private static string TokensPerMinuteKey(LlmModelOptions model, string rateLimitKey, DateTimeOffset minute)
        => RateLimiter.Counter($"tpm:{model.Alias}", rateLimitKey, minute);

    private static async Task<long> GetLongAsync(IJobStorage storage, string scope, string key, CancellationToken cancellationToken)
        => await storage.GetValueAsync(scope, key, cancellationToken) is { } value ? long.Parse(value, CultureInfo.InvariantCulture) : 0;

    [LoggerMessage(EventId = 1, EventName = "CostLimitReached", Level = LogLevel.Warning,
        Message = "Queue '{Queue}' reached its daily cost limit of {Limit} {Currency}; its jobs that have not started wait until {Until:O}.")]
    internal static partial void LogCostLimitReached(ILogger logger, string queue, decimal limit, string currency, DateTimeOffset until);

    [LoggerMessage(EventId = 2, EventName = "LlmUsageNotRecorded", Level = LogLevel.Warning,
        Message = "The LLM usage of a call could not be recorded for the dashboard; the job goes on.")]
    internal static partial void LogUsageNotRecorded(ILogger logger, Exception exception);
}

/// <summary>Every provider call goes through here, so it produces a span that follows the OpenTelemetry GenAI conventions.</summary>
internal static class LlmCalls
{
    public static async Task<ChatResponse> GetResponseAsync(
        IChatClient client, LlmModelOptions model, IList<ChatMessage> messages, ChatOptions options, bool recordContent, JobId? jobId, SecretRedactor redactor,
        CancellationToken cancellationToken)
    {
        var requestModel = options.ModelId ?? client.GetService<ChatClientMetadata>()?.DefaultModelId ?? model.Alias;
        using var activity = CronlynTelemetry.ActivitySource.StartActivity($"chat {requestModel}", ActivityKind.Client);
        activity?.SetTag("gen_ai.operation.name", "chat");
        activity?.SetTag("gen_ai.request.model", requestModel);
        if (jobId is { } id)
        {
            activity?.SetTag("cronlyn.job.id", id.ToString());
        }

        if (recordContent)
        {
            activity?.SetTag("gen_ai.input.messages", ToJson(messages));
        }

        try
        {
            var response = await client.GetResponseAsync(messages, options, cancellationToken);
            activity?.SetTag("gen_ai.response.model", response.ModelId);
            activity?.SetTag("gen_ai.usage.input_tokens", response.Usage?.InputTokenCount);
            activity?.SetTag("gen_ai.usage.output_tokens", response.Usage?.OutputTokenCount);
            if (recordContent)
            {
                activity?.SetTag("gen_ai.output.messages", ToJson(response.Messages));
            }

            return response;
        }
        catch (Exception exception)
        {
            activity?.SetTag("error.type", exception.GetType().FullName);
            activity?.SetStatus(ActivityStatusCode.Error, redactor.Redact(exception.Message));
            throw;
        }
    }

    private static string ToJson(IEnumerable<ChatMessage> messages)
        => new JsonArray([.. messages.Select(m => new JsonObject { ["role"] = m.Role.Value, ["content"] = m.Text })]).ToJsonString();
}
