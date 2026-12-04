using System.ClientModel;
using System.ClientModel.Primitives;
using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using OpenAI;

namespace Cronlyn.Demo;

/// <summary>
/// The chat clients behind the demo's model aliases.
/// <list type="bullet">
/// <item><c>primary</c>: a real OpenAI-compatible endpoint when <c>Llm:Endpoint</c> and <c>Llm:Model</c> are set, otherwise <see cref="ScriptedChatClient"/>.
/// Either way it is wrapped in <see cref="ScriptedFaults"/>, which turns <c>[demo:...]</c> markers in a prompt into a provider failure.</item>
/// <item><c>unstable</c>: <see cref="OutageChatClient"/>, a provider that is always down, to show the model fallback.</item>
/// </list>
/// </summary>
public static class DemoChatClients
{
    public static bool UsesRealModel(IConfiguration configuration)
        => !string.IsNullOrWhiteSpace(configuration["Llm:Endpoint"]) && !string.IsNullOrWhiteSpace(configuration["Llm:Model"]);

    public static void AddDemoChatClients(this WebApplicationBuilder builder)
    {
        var configuration = builder.Configuration;
        builder.Services.AddKeyedChatClient("primary", _ => UsesRealModel(configuration) ? Real(configuration) : new ScriptedChatClient())
            .Use(inner => new ScriptedFaults(inner));
        builder.Services.AddKeyedChatClient("unstable", _ => new OutageChatClient());
    }

    /// <summary>Any OpenAI-compatible endpoint: OpenAI, Azure OpenAI's v1 endpoint, Ollama, LM Studio, vLLM...</summary>
    private static IChatClient Real(IConfiguration configuration)
        => new OpenAIClient(
                new ApiKeyCredential(configuration["Llm:Key"] is { Length: > 0 } key ? key : "unused"),
                new OpenAIClientOptions
                {
                    Endpoint = new Uri(configuration["Llm:Endpoint"]!),
                    RetryPolicy = new ClientRetryPolicy(maxRetries: 0), // Cronlyn handles HTTP 429 itself.
                })
            .GetChatClient(configuration["Llm:Model"]!)
            .AsIChatClient();
}

/// <summary>
/// A deterministic stand-in for an LLM, so the demo runs without a key. It answers each schema the demo asks for with JSON built from the
/// prompt, reports token usage (about 4 characters per token, like real tokenizers on English text), honours <c>MaxOutputTokens</c> by
/// cutting the answer short (as a real model does), and calls a tool when it is offered one. Everything Cronlyn does with its answers is real.
/// </summary>
public sealed partial class ScriptedChatClient : IChatClient
{
    public const string ModelId = "scripted-demo-model";

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var conversation = messages.ToList();
        var input = Tokens(string.Concat(conversation.Select(m => m.Text)));

        if (options?.Tools?.OfType<AIFunction>().FirstOrDefault() is { } tool && !conversation.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Any())
        {
            var call = new FunctionCallContent("call-1", tool.Name, new Dictionary<string, object?> { ["region"] = "EU", ["month"] = "2026-11" });
            return Task.FromResult(Usage(new ChatResponse(new ChatMessage(ChatRole.Assistant, [call])), input, 20));
        }

        var text = Answer(conversation, options);
        var output = Tokens(text);
        if (options?.MaxOutputTokens is { } max && output > max)
        {
            text = text[..(max * 4)];
            output = max;
        }

        return Task.FromResult(Usage(new ChatResponse(new ChatMessage(ChatRole.Assistant, text)), input, output));
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        foreach (var update in (await GetResponseAsync(messages, options, cancellationToken)).ToChatResponseUpdates())
        {
            yield return update;
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose()
    {
    }

    internal static long Tokens(string text) => Math.Max(1, text.Length / 4);

    internal static ChatResponse Usage(ChatResponse response, long input, long output)
    {
        response.ModelId = ModelId;
        response.Usage = new UsageDetails { InputTokenCount = input, OutputTokenCount = output, TotalTokenCount = input + output };
        return response;
    }

    private static string Answer(List<ChatMessage> conversation, ChatOptions? options)
    {
        var user = conversation.LastOrDefault(m => m.Role == ChatRole.User)?.Text ?? "";
        if (conversation.SelectMany(m => m.Contents).OfType<FunctionResultContent>().LastOrDefault() is { } result)
        {
            return $"I queued the monthly sales report for EU as job {result.Result}. It will be ready in the dashboard in a few seconds.";
        }

        var schema = (options?.ResponseFormat as ChatResponseFormatJson)?.SchemaName;
        return schema switch
        {
            "TicketSummary" => Json(new
            {
                title = FirstSentence(user),
                category = Category(user),
                actionItems = new[] { "Reply to the customer within 4 hours", Category(user) == "bug" ? "Open an issue for the product team" : "Update the help-centre article" },
            }),
            "ThreadSummary" => Json(new
            {
                headline = FirstSentence(user),
                points = user.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => $"Someone said: {line.Trim()}").ToArray(),
            }),
            "FeedbackLabel" => Json(new { sentiment = "mixed", topic = "dashboard filters" }),
            "InvoiceFields" => Json(new { vendor = "Acme Supplies", amount = 1249.50m, currency = "EUR" }),
            "ReleaseNotes" => Json(new { language = "fr", text = "Cronlyn 1.1 : les tâches LLM respectent désormais les limites de coût par file d'attente." }),
            "MarketingCopy" => Json(new { headline = "Background jobs that budget their own LLM calls", body = FirstSentence(user) }),
            "WrittenExplanation" => Explain(user),
            "WrittenSchedule" => Json(user.Contains("stand-up", StringComparison.OrdinalIgnoreCase)
                ? new { cron = "45 8 * * 1-5", timeZone = "Europe/Brussels" }
                : new { cron = "0 9 * * *", timeZone = "UTC" }),
            _ => Json(new { answer = FirstSentence(user) }),
        };
    }

    /// <summary>A diagnosis built only from the facts Cronlyn sends (attempts, error groups, redacted log lines).</summary>
    private static string Explain(string facts)
    {
        var lines = facts.Split('\n', StringSplitOptions.TrimEntries);
        var attempts = lines.Count(l => l.StartsWith('#', StringComparison.Ordinal));
        var group = lines.FirstOrDefault(l => l.StartsWith("- ", StringComparison.Ordinal))?[2..] ?? "an unknown error";
        var cause = lines.FirstOrDefault(l => l.StartsWith("Rule-based probable cause:", StringComparison.Ordinal))?["Rule-based probable cause:".Length..].Trim();
        return Json(new
        {
            summary = $"The job failed on all {attempts} attempts (#1 to #{attempts}) with the same error: {group.TrimEnd('.')}.",
            probableCause = $"{cause} The log lines show a call to a remote dependency right before each failure.",
            suggestedFixes = RemoteDependencyFixes,
        });
    }

    private static readonly string[] RemoteDependencyFixes =
    [
        "Check that the remote service is up and reachable from this node.",
        "Raise the call's timeout or put it behind a circuit breaker, then replay the job.",
    ];

    private static string FirstSentence(string text)
    {
        var clean = Whitespace().Replace(text, " ").Trim();
        var end = clean.IndexOfAny(['.', '!', '?']);
        var sentence = end > 0 ? clean[..end] : clean;
        return sentence.Length > 80 ? sentence[..80] : sentence;
    }

    private static string Category(string text)
        => BillingWords().IsMatch(text) ? "billing"
            : BugWords().IsMatch(text) ? "bug"
            : "question";

    private static string Json<T>(T value) => JsonSerializer.Serialize(value, JsonSerializerOptions.Web);

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex("invoice|charged|refund|payment", RegexOptions.IgnoreCase)]
    private static partial Regex BillingWords();

    [GeneratedRegex("error|crash|broken|fails", RegexOptions.IgnoreCase)]
    private static partial Regex BugWords();
}

/// <summary>
/// Turns a marker in the last user message into the provider failure it names, then removes the marker and calls the real client:
/// <c>[demo:429:id]</c> answers HTTP 429 once per id; <c>[demo:invalid-once]</c> returns text that is not JSON on the first call of an
/// execution (no correction message in the conversation yet); <c>[demo:always-invalid]</c> never returns JSON.
/// </summary>
public sealed partial class ScriptedFaults(IChatClient inner) : DelegatingChatClient(inner)
{
    private static readonly ConcurrentDictionary<string, bool> Throttled = new();

    public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var conversation = messages.ToList();
        var last = conversation.LastOrDefault(m => m.Role == ChatRole.User)?.Text ?? "";
        var input = ScriptedChatClient.Tokens(string.Concat(conversation.Select(m => m.Text)));
        foreach (Match marker in Marker().Matches(string.Concat(conversation.Where(m => m.Role == ChatRole.User).Select(m => m.Text))))
        {
            switch (marker.Groups["kind"].Value)
            {
                case "429" when Throttled.TryAdd(marker.Groups["id"].Value, true):
                    throw new HttpRequestException("Too Many Requests (simulated by the demo).", null, HttpStatusCode.TooManyRequests);
                case "invalid-once" when !conversation.Any(m => m.Role == ChatRole.Assistant):
                case "always-invalid":
                    return ScriptedChatClient.Usage(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Sorry, I could not find the total on this invoice.")), input, 12);
            }
        }

        var cleaned = conversation.Select(m => m.Role == ChatRole.User && Marker().IsMatch(m.Text) ? new ChatMessage(m.Role, Marker().Replace(m.Text, "")) : m);
        return await base.GetResponseAsync(cleaned, options, cancellationToken);
    }

    [GeneratedRegex(@"\[demo:(?<kind>[a-z0-9-]+)(?::(?<id>[^\]]+))?\]")]
    private static partial Regex Marker();
}

/// <summary>A provider that is always down (HTTP 503), behind the <c>unstable</c> model alias.</summary>
public sealed class OutageChatClient : IChatClient
{
    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        => throw new HttpRequestException("Service Unavailable (simulated by the demo).", null, HttpStatusCode.ServiceUnavailable);

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        => throw new HttpRequestException("Service Unavailable (simulated by the demo).", null, HttpStatusCode.ServiceUnavailable);

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }
}
