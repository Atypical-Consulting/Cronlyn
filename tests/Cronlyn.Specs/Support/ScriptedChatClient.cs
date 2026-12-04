using Microsoft.Extensions.AI;

namespace Cronlyn.Specs.Support;

/// <summary>A fake <see cref="IChatClient"/>: scripted responses or exceptions, token usage, and every call recorded. No scenario calls a real provider.</summary>
public sealed class ScriptedChatClient : IChatClient
{
    private readonly Queue<Func<IReadOnlyList<ChatMessage>, ChatOptions?, ChatResponse>> _script = new();
    private readonly List<ChatCall> _calls = [];

    /// <summary>The response when the script is empty.</summary>
    public Func<IReadOnlyList<ChatMessage>, ChatOptions?, ChatResponse> Default { get; set; } = (_, _) => Respond("{}");

    public IReadOnlyList<ChatCall> Calls
    {
        get
        {
            lock (_calls)
            {
                return [.. _calls];
            }
        }
    }

    /// <summary>Queues the next response (or throw inside the function to simulate a provider error).</summary>
    public ScriptedChatClient Then(Func<IReadOnlyList<ChatMessage>, ChatOptions?, ChatResponse> response)
    {
        lock (_script)
        {
            _script.Enqueue(response);
        }

        return this;
    }

    public static ChatResponse Respond(string text, long inputTokens = 10, long outputTokens = 10, string model = "fake-model") =>
        new(new ChatMessage(ChatRole.Assistant, text))
        {
            ModelId = model,
            Usage = new UsageDetails { InputTokenCount = inputTokens, OutputTokenCount = outputTokens, TotalTokenCount = inputTokens + outputTokens },
        };

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var list = messages.ToList();
        lock (_calls)
        {
            _calls.Add(new ChatCall(list, options));
        }

        Func<IReadOnlyList<ChatMessage>, ChatOptions?, ChatResponse> next;
        lock (_script)
        {
            next = _script.TryDequeue(out var scripted) ? scripted : Default;
        }

        try
        {
            return Task.FromResult(next(list, options));
        }
        catch (Exception exception)
        {
            return Task.FromException<ChatResponse>(exception);
        }
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("The scripted chat client does not stream.");

    public object? GetService(Type serviceType, object? serviceKey = null) => serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose()
    {
    }
}

public sealed record ChatCall(IReadOnlyList<ChatMessage> Messages, ChatOptions? Options);
