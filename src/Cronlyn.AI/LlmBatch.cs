using Microsoft.Extensions.AI;

namespace Cronlyn.AI;

/// <summary>How an <see cref="LlmJob{TPayload, TOutput}"/> calls the provider (v2).</summary>
public enum LlmJobMode
{
    /// <summary>Each execution calls the provider at once.</summary>
    Realtime,

    /// <summary>Executions are grouped and sent as one provider batch when the batch window closes, if the chat client supports batches.</summary>
    Batch,
}

/// <summary>
/// A provider batch API (v2). <see cref="IChatClient"/> has none, so a chat client that supports batches exposes this through
/// <see cref="IChatClient.GetService(Type, object?)"/>. Without it, jobs in <see cref="LlmJobMode.Batch"/> run one by one.
/// </summary>
public interface IChatBatchClient
{
    /// <summary>Submits the requests as one provider batch and returns the batch id.</summary>
    Task<string> SubmitBatchAsync(IReadOnlyList<ChatBatchRequest> requests, CancellationToken cancellationToken = default);

    /// <summary>The responses by <see cref="ChatBatchRequest.Id"/> once the batch has finished; null while it runs. A request missing from a finished batch is called again on its own.</summary>
    Task<IReadOnlyDictionary<string, ChatResponse>?> GetBatchResultsAsync(string batchId, CancellationToken cancellationToken = default);
}

/// <summary>One request of a provider batch.</summary>
/// <param name="Id">The job id.</param>
/// <param name="Messages">The prompt.</param>
/// <param name="Options">The call options (structured output schema, MaxOutputTokens).</param>
public sealed record ChatBatchRequest(string Id, IReadOnlyList<ChatMessage> Messages, ChatOptions Options);
