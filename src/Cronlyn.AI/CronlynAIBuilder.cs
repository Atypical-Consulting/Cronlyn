namespace Cronlyn.AI;

/// <summary>Configures <c>Cronlyn.AI</c> inside <c>cronlyn.AddAI(ai => ...)</c>.</summary>
public sealed class CronlynAIBuilder
{
    private readonly Dictionary<string, LlmModelOptions> _models = [];
    private readonly List<QueueCostLimit> _costLimits = [];

    internal CronlynAIBuilder()
    {
    }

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

public sealed class LlmModelOptions(string alias, object? chatClientKey)
{
    public string Alias { get; } = alias;
    public object? ChatClientKey { get; } = chatClientKey;

    /// <summary>Input plus output tokens per clock minute, per rate-limit key when the job sets one.</summary>
    public int? TokensPerMinute { get; set; }

    /// <summary>The alias used after <see cref="FallbackAfter"/> consecutive attempts with the provider unavailable.</summary>
    public string? FallbackTo { get; set; }

    public int FallbackAfter { get; set; } = 3;

    /// <summary>Without a price, the model counts as free.</summary>
    public ModelPrice? Price { get; set; }
}

public sealed record ModelPrice(decimal InputPerMillionTokens, decimal OutputPerMillionTokens, string Currency);

internal sealed record QueueCostLimit(string Queue, decimal PerUtcDay, string Currency);
