using Cronlyn.AI;
using Microsoft.Extensions.AI;

namespace Cronlyn.Demo.Demos;

// Shows: model fallback. "translate-release-notes" uses the "unstable" model alias, whose provider is always down (HTTP 503, simulated),
// with FallbackTo = "default". Attempts 1 to 3 fail and go through the retry policy; after 3 consecutive attempts with the provider
// unavailable, attempt 4 runs on the default model and succeeds. Its metadata carries llm.fallback = "unstable -> default".
// Visible: the Attempts table of a translate-release-notes execution.

public sealed record ReleaseNotesPayload(string Version, string Text);

public sealed record ReleaseNotes(string Language, string Text);

[CronlynJob("translate-release-notes")]
public sealed class TranslateReleaseNotes : LlmJob<ReleaseNotesPayload, ReleaseNotes>
{
    protected override IEnumerable<ChatMessage> BuildPrompt(ReleaseNotesPayload payload) =>
    [
        new(ChatRole.System, "Translate the release notes into French."),
        new(ChatRole.User, payload.Text),
    ];
}

public sealed class LlmFallbackDemo : IDemo
{
    public DemoInfo Info { get; } = new(
        "LLM model fallback",
        "translate-release-notes on the unstable alias (provider always down, simulated) with FallbackTo = \"default\": after 3 failed attempts, attempt 4 runs on the default model.",
        "Attempts 1-3 Failed (HttpRequestException 503), attempt 4 Succeeded with llm.fallback = unstable -> default.",
        "translate-release-notes");

    public void Register(CronlynBuilder cronlyn) => cronlyn.AddTranslateReleaseNotesJob(job =>
    {
        job.Queue = "ai";
        job.Model = "unstable";
        job.Retry = RetryPolicy.Exponential(attempts: 5, initialDelay: TimeSpan.FromSeconds(1));
    });

    public async Task RunAsync(DemoRound round, CancellationToken cancellationToken)
        => await round.Jobs.EnqueueAsync<TranslateReleaseNotes>(
            new ReleaseNotesPayload($"1.{round.Number}", "LLM jobs now respect cost limits per queue."), cancellationToken: cancellationToken);
}
