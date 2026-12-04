using System.ClientModel;
using System.Diagnostics;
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
internal sealed partial class LlmRuntime(CronlynAIBuilder ai, JobRegistry registry, TimeProvider time, ILogger<LlmRuntime> logger)
{
    internal const string SharedScope = "cronlyn.ai";
    internal const string InvalidOutputPrefix = "Your previous answer does not match the JSON schema:";

    private const string OutputKey = "llm.output";
    private const string TokensKey = "llm.tokens";
    private const string UnavailableKey = "llm.unavailable";
    private const string ThrottledKey = "llm.throttled";

    private static readonly TimeSpan MaxThrottled = TimeSpan.FromHours(1);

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
        var rateLimitKey = job.Options.Properties.TryGetValue(CronlynAIExtensions.Keys.RateLimitKey, out var selector) && selector is Func<object?, string> key
            ? key(payload)
            : "*";
        var budget = job.Options.TokenBudget;
        var used = await GetLongAsync(storage, scope, TokensKey, cancellationToken);
        var messages = prompt().ToList();
        long inputTokens = 0, outputTokens = 0;

        for (var call = 0; ; call++)
        {
            await WaitForLimitsAsync(storage, model, rateLimitKey, cancellationToken);
            if (budget is { } limit && used >= limit)
            {
                throw new CronlynException(
                    CronlynErrorCodes.LlmBudgetExceeded,
                    $"Job '{job.Name}' used {used} of its {limit} tokens; no further call is made for this execution.",
                    "Raise job.TokenBudget, or shorten the prompt.");
            }

            var options = new ChatOptions
            {
                ResponseFormat = ChatResponseFormat.ForJsonSchema(typeof(TOutput), typeInfo.Options, typeof(TOutput).Name),
                MaxOutputTokens = budget is { } total ? (int)(total - used) : null,
            };

            var now = time.GetUtcNow();
            ChatResponse response;
            try
            {
                response = await LlmCalls.GetResponseAsync(client, model, messages, options, ai.RecordContent, context.JobId, cancellationToken);
            }
            catch (Exception exception) when (IsRateLimited(exception, now, out var retryAfter))
            {
                throw await OnRateLimitedAsync(storage, scope, model, retryAfter, context, job, exception, cancellationToken);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                // The provider is unavailable (timeout, HTTP 5xx...): counts toward the model fallback, then the retry policy decides.
                await storage.SetValueAsync(scope, UnavailableKey, (unavailable + 1).ToString(CultureInfo.InvariantCulture), null, cancellationToken);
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
            await AccountAsync(storage, model, rateLimitKey, context.Queue, now, input, output, cancellationToken);

            AttemptMetadata.Set(context, "llm.alias", alias);
            AttemptMetadata.Set(context, "llm.model", response.ModelId ?? alias);
            AttemptMetadata.Set(context, "llm.input_tokens", inputTokens.ToString(CultureInfo.InvariantCulture));
            AttemptMetadata.Set(context, "llm.output_tokens", outputTokens.ToString(CultureInfo.InvariantCulture));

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

    internal static IChatClient? ResolveClient(IServiceProvider services, LlmModelOptions model) => model.ChatClientKey is null
        ? services.GetService<IChatClient>()
        : services.GetKeyedService<IChatClient>(model.ChatClientKey);

    internal static DateTimeOffset UtcDay(DateTimeOffset now) => new(now.UtcDateTime.Date, TimeSpan.Zero);

    internal static string CostKey(string queue, DateTimeOffset day) => $"{SharedScope}:cost:{queue}:{day:yyyyMMdd}";

    internal static long ToMicros(decimal amount) => (long)Math.Round(amount * 1_000_000m);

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
        var delay = retryAfter ?? await NextRetryDelayAsync(storage, context, job, cancellationToken);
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
        return new JobThrottledException(until, $"The provider answered HTTP 429; job '{job.Name}' retries at {until:O}.");
    }

    /// <summary>Without <c>Retry-After</c>: the next delay of the job's retry policy, the attempt still not counted.</summary>
    private static async Task<TimeSpan> NextRetryDelayAsync(IJobStorage storage, JobContext context, JobDefinition job, CancellationToken cancellationToken)
    {
        var execution = await storage.GetJobAsync(context.JobId, cancellationToken);
        var attempts = await storage.GetAttemptsAsync(context.JobId, cancellationToken);
        var counted = 1 + attempts.Count(a => a.Number > (execution?.RetryBudgetStart ?? 0) && a.Number != context.Attempt && a.CountsTowardRetries);
        return job.Options.Retry.GetDelay(counted, Random.Shared.NextDouble());
    }

    /// <summary>Throttles the job, without calling the provider, while its chat client is held back or its tokens-per-minute limit is reached.</summary>
    private async Task WaitForLimitsAsync(IJobStorage storage, LlmModelOptions model, string rateLimitKey, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        if (await storage.GetValueAsync(SharedScope, HoldKey(model), cancellationToken) is { } held
            && DateTimeOffset.Parse(held, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind) is var until
            && until > now)
        {
            throw new JobThrottledException(until, $"Chat client '{model.ChatClientKey}' is held back after an HTTP 429 until {until:O}.");
        }

        if (model.TokensPerMinute is { } limit)
        {
            var minute = Minute(now);
            var used = await storage.IncrementCounterAsync(TokensPerMinuteKey(model, rateLimitKey, minute), 0, minute.AddMinutes(2), cancellationToken);
            if (used >= limit)
            {
                throw new JobThrottledException(minute.AddMinutes(1), $"Model '{model.Alias}' used {used} of its {limit} tokens this minute (key '{rateLimitKey}').");
            }
        }
    }

    private async Task AccountAsync(
        IJobStorage storage, LlmModelOptions model, string rateLimitKey, string queue, DateTimeOffset now, long input, long output, CancellationToken cancellationToken)
    {
        if (model.TokensPerMinute is not null && input + output > 0)
        {
            var minute = Minute(now);
            await storage.IncrementCounterAsync(TokensPerMinuteKey(model, rateLimitKey, minute), input + output, minute.AddMinutes(2), cancellationToken);
        }

        if (model.Price is not { } price || ai.CostLimits.FirstOrDefault(l => l.Queue == queue) is not { } limit)
        {
            return;
        }

        var cost = ToMicros((input * price.InputPerMillionTokens + output * price.OutputPerMillionTokens) / 1_000_000m);
        if (cost <= 0)
        {
            return;
        }

        var day = UtcDay(now);
        var spent = await storage.IncrementCounterAsync(CostKey(queue, day), cost, day.AddDays(2), cancellationToken);
        var max = ToMicros(limit.PerUtcDay);
        if (spent >= max && spent - cost < max)
        {
            LogCostLimitReached(logger, queue, limit.PerUtcDay, limit.Currency, day.AddDays(1));
        }
    }

    private static DateTimeOffset Minute(DateTimeOffset now) => new(now.UtcTicks - now.UtcTicks % TimeSpan.TicksPerMinute, TimeSpan.Zero);

    private static string HoldKey(LlmModelOptions model) => $"hold:{model.ChatClientKey}";

    private static string TokensPerMinuteKey(LlmModelOptions model, string rateLimitKey, DateTimeOffset minute)
        => $"{SharedScope}:tpm:{model.Alias}:{rateLimitKey}:{minute:yyyyMMddHHmm}";

    private static async Task<long> GetLongAsync(IJobStorage storage, string scope, string key, CancellationToken cancellationToken)
        => await storage.GetValueAsync(scope, key, cancellationToken) is { } value ? long.Parse(value, CultureInfo.InvariantCulture) : 0;

    [LoggerMessage(EventId = 1, EventName = "CostLimitReached", Level = LogLevel.Warning,
        Message = "Queue '{Queue}' reached its daily cost limit of {Limit} {Currency}; its jobs that have not started wait until {Until:O}.")]
    private static partial void LogCostLimitReached(ILogger logger, string queue, decimal limit, string currency, DateTimeOffset until);
}

/// <summary>Every provider call goes through here, so it produces a span that follows the OpenTelemetry GenAI conventions.</summary>
internal static class LlmCalls
{
    public static async Task<ChatResponse> GetResponseAsync(
        IChatClient client, LlmModelOptions model, IList<ChatMessage> messages, ChatOptions options, bool recordContent, JobId? jobId, CancellationToken cancellationToken)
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
            activity?.SetStatus(ActivityStatusCode.Error, exception.Message);
            throw;
        }
    }

    private static string ToJson(IEnumerable<ChatMessage> messages)
        => new JsonArray([.. messages.Select(m => new JsonObject { ["role"] = m.Role.Value, ["content"] = m.Text })]).ToJsonString();
}
