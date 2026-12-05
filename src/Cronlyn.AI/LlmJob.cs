using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.AI;

/// <summary>
/// A job that calls an LLM through <see cref="IChatClient"/> and parses its output into <typeparamref name="TOutput"/> (JSON matching its schema).
/// It is an <see cref="IJob{TPayload, TResult}"/>, so it can feed a later job in a chain. Usage (tokens, model) is stored in the job result.
/// </summary>
public abstract class LlmJob<TPayload, TOutput> : IJob<TPayload, TOutput>
{
    /// <summary>The prompt for this payload.</summary>
    protected abstract IEnumerable<ChatMessage> BuildPrompt(TPayload payload);

    /// <summary>Runs after the valid output has been stored, so a retry after a failure here reuses it without calling the provider again.</summary>
    protected virtual Task HandleOutputAsync(TPayload payload, TOutput output, CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Calls the model with <see cref="BuildPrompt"/>, parses and validates its output against the schema of <typeparamref name="TOutput"/>, then runs <see cref="HandleOutputAsync"/>.</summary>
    public async Task<TOutput> ExecuteAsync(TPayload payload, JobContext context, CancellationToken cancellationToken)
    {
        var runtime = context.Services.GetService<LlmRuntime>()
            ?? throw new InvalidOperationException("LLM jobs need Cronlyn.AI: call cronlyn.AddAI(...) in AddCronlyn.");
        var output = await runtime.RunAsync<TPayload, TOutput>(payload, () => BuildPrompt(payload), context, cancellationToken);
        await HandleOutputAsync(payload, output, cancellationToken);
        return output;
    }
}
