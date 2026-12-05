using Cronlyn;
using Cronlyn.AI;
using Microsoft.Extensions.AI;

namespace CronlynApp;

/// <summary>The input of <see cref="LlmJobName"/>.</summary>
public sealed record LlmJobNameInput(string Text);

/// <summary>The structured output of <see cref="LlmJobName"/>: the model is asked for JSON matching this record.</summary>
public sealed record LlmJobNameOutput(string Summary, string[] Tags);

/// <summary>
/// The source generator turns this class into <c>cronlyn.AddLlmJobNameJob()</c>. Register it with its token budget:
/// <c>cronlyn.AddLlmJobNameJob(job => job.TokenBudget = LlmJobName.TokenBudget);</c> (Cronlyn.AI and <c>cronlyn.AddAI(...)</c> required).
/// </summary>
[CronlynJob("llm-job-name")]
public sealed class LlmJobName : LlmJob<LlmJobNameInput, LlmJobNameOutput>
{
    /// <summary>Input and output tokens of every call of one execution, retries included. Past it, the job is dead-lettered (CRN-LLM-BUDGET-EXCEEDED).</summary>
    public const int TokenBudget = 2_000;

    protected override IEnumerable<ChatMessage> BuildPrompt(LlmJobNameInput payload) =>
    [
        new(ChatRole.System, "Summarize the text in one sentence and give up to five tags."),
        new(ChatRole.User, payload.Text),
    ];

    // Runs once the valid output is stored: a retry after a failure here reuses it without calling the model again.
    protected override Task HandleOutputAsync(LlmJobNameInput payload, LlmJobNameOutput output, CancellationToken cancellationToken)
        => Task.CompletedTask;
}
