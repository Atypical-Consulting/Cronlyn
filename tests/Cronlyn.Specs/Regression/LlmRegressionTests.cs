using Cronlyn.Specs.Steps.AI;
using Cronlyn.Specs.Support;

namespace Cronlyn.Specs.Regression;

/// <summary>Regressions found by the HTTP chaos suite (tests/Cronlyn.Chaos.Http); each test fails on the code before its fix.</summary>
public sealed class LlmRegressionTests
{
    [Theory]
    [InlineData("0")]
    [InlineData("Thu, 03 Dec 2026 10:00:00 GMT")] // a date already past
    public async Task A_429_whose_Retry_After_has_already_elapsed_reschedules_the_job_1_second_later(string retryAfter)
    {
        await using var context = new CronlynTestContext();
        context.RegisterSummarizeTicket();
        context.ChatClient!.Then((_, _) => throw ProviderErrors.TooManyRequests(retryAfter));
        var throttledAt = context.Clock.GetUtcNow();

        var id = await context.EnqueueTicketAsync();
        await context.WaitUntilIdleAsync();

        // Before the fix, the job was due again at once: it called the provider in a loop and its throttled total never grew.
        context.ChatClient.Calls.Count.ShouldBe(1);
        var job = await context.GetJobOrThrowAsync(id);
        job.State.ShouldBe(JobState.Scheduled);
        job.DueAt.ShouldBe(throttledAt.AddSeconds(1));
    }
}
