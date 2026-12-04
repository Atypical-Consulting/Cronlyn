namespace Cronlyn.AI;

/// <summary>Configures <c>Cronlyn.AI</c> inside <c>cronlyn.AddAI(ai => ...)</c>.</summary>
public sealed class CronlynAIBuilder
{
    private readonly Dictionary<string, LlmModelOptions> _models = [with(StringComparer.Ordinal)];
    private readonly List<QueueCostLimit> _costLimits = [];

    internal CronlynAIBuilder()
    {
    }

    /// <summary>The models registered with <see cref="AddModel"/>, by alias.</summary>
    public IReadOnlyDictionary<string, LlmModelOptions> Models => _models;

    internal IReadOnlyList<QueueCostLimit> CostLimits => _costLimits;

    /// <summary>Records prompt and response content in LLM spans. Off by default.</summary>
    public bool RecordContent { get; set; }

    /// <summary>Gives a model alias to the chat client registered with <paramref name="chatClientKey"/> (<c>AddKeyedChatClient</c>), or to the unkeyed one.</summary>
    public CronlynAIBuilder AddModel(string alias, object? chatClientKey = null, Action<LlmModelOptions>? configure = null)
    {
        var model = new LlmModelOptions(alias, chatClientKey);
        configure?.Invoke(model);
        _models[alias] = model;
        return this;
    }

    /// <summary>Holds the queue's jobs that have not started until the next UTC day once its estimated cost since 00:00 UTC reaches the limit.</summary>
    public CronlynAIBuilder CostLimit(string queue, decimal perUtcDay, string currency)
    {
        _costLimits.Add(new QueueCostLimit(queue, perUtcDay, currency));
        return this;
    }
}

/// <summary>A model alias registered with <see cref="CronlynAIBuilder.AddModel"/>: the chat client it resolves to, its rate limit, fallback and price.</summary>
/// <param name="alias">The name jobs use to pick the model (<c>job.Model</c>).</param>
/// <param name="chatClientKey">The key of the chat client registered with <c>AddKeyedChatClient</c>, or <see langword="null"/> for the unkeyed one.</param>
public sealed class LlmModelOptions(string alias, object? chatClientKey)
{
    /// <summary>The name jobs use to pick the model (<c>job.Model</c>).</summary>
    public string Alias { get; } = alias;

    /// <summary>The key of the chat client registered with <c>AddKeyedChatClient</c>; <see langword="null"/> for the unkeyed one.</summary>
    public object? ChatClientKey { get; } = chatClientKey;

    /// <summary>Input plus output tokens per clock minute, per rate-limit key when the job sets one.</summary>
    public int? TokensPerMinute { get; set; }

    /// <summary>The alias used after <see cref="FallbackAfter"/> consecutive attempts with the provider unavailable.</summary>
    public string? FallbackTo { get; set; }

    /// <summary>Consecutive attempts with the provider unavailable before the job switches to <see cref="FallbackTo"/>. 3 by default.</summary>
    public int FallbackAfter { get; set; } = 3;

    /// <summary>Without a price, the model counts as free.</summary>
    public ModelPrice? Price { get; set; }
}

/// <summary>The price of a model, used to estimate the cost of each call from the token counts the provider reports.</summary>
/// <param name="InputPerMillionTokens">The price of one million input tokens.</param>
/// <param name="OutputPerMillionTokens">The price of one million output tokens.</param>
/// <param name="Currency">The currency of both prices; it must match the currency of every queue cost limit.</param>
public sealed record ModelPrice(decimal InputPerMillionTokens, decimal OutputPerMillionTokens, string Currency);

internal sealed record QueueCostLimit(string Queue, decimal PerUtcDay, string Currency);
