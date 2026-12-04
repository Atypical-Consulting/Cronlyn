using Cronlyn;
using Cronlyn.AI;
using Microsoft.Extensions.AI;

namespace CronlynWorker.Jobs;

public sealed record TextToSummarize(string Text);

public sealed record TextSummary(string Title, string[] KeyPoints);

/// <summary>
/// A sample LLM job. The model is asked for JSON matching <see cref="TextSummary"/>; its token budget is set in Program.cs.
/// The source generator turns it into <c>cronlyn.AddSummarizeTextJob()</c>.
/// </summary>
[CronlynJob("summarize-text")]
public sealed class SummarizeText(ILogger<SummarizeText> logger) : LlmJob<TextToSummarize, TextSummary>
{
    protected override IEnumerable<ChatMessage> BuildPrompt(TextToSummarize payload) =>
    [
        new(ChatRole.System, "Summarize the text: a short title and at most five key points."),
        new(ChatRole.User, payload.Text),
    ];

    protected override Task HandleOutputAsync(TextToSummarize payload, TextSummary output, CancellationToken cancellationToken)
    {
        logger.LogInformation("Summary: {Title}", output.Title);
        return Task.CompletedTask;
    }
}
