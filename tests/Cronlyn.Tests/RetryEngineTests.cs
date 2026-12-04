using Cronlyn.Tests.Payloads;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Tests;

/// <summary>docs/execution.md "Retries": attempt counting and backoff, through the engine.</summary>
public class RetryEngineTests
{
    [Theory]
    [InlineData(0, JobState.Succeeded, 1)]
    [InlineData(2, JobState.Succeeded, 3)]
    [InlineData(3, JobState.DeadLettered, 3)]
    [InlineData(7, JobState.DeadLettered, 3)]
    public async Task A_failing_job_gets_exactly_its_attempts_then_is_dead_lettered(int failures, JobState state, int attempts)
    {
        await using var host = await TestHost.StartAsync(cronlyn => cronlyn.AddFlakyJob(job => job.Retry = RetryPolicy.Exponential(3, TimeSpan.FromSeconds(10))));
        var id = await host.Jobs.EnqueueAsync<Flaky>(new Ticket("x", level: failures));
        await host.RunUntilDoneAsync();

        var job = (await host.Storage.GetJobAsync(id))!;
        var history = await host.Storage.GetAttemptsAsync(id);
        (job.State, job.Attempt).ShouldBe((state, attempts));
        history.Select(a => (a.Number, a.Outcome)).ShouldBe(Enumerable.Range(1, attempts)
            .Select(n => (n, (AttemptOutcome?)(n <= failures ? AttemptOutcome.Failed : AttemptOutcome.Succeeded))));
    }

    [Fact]
    public async Task Without_jitter_the_backoff_doubles_from_the_initial_delay()
    {
        await using var host = await TestHost.StartAsync(cronlyn => cronlyn.AddFlakyJob(job => job.Retry = RetryPolicy.Exponential(4, TimeSpan.FromSeconds(10))));
        var id = await host.Jobs.EnqueueAsync<Flaky>(new Ticket("x", level: 9));
        await host.RunUntilDoneAsync();

        var history = await host.Storage.GetAttemptsAsync(id);
        history.Zip(history.Skip(1)).Select(p => p.Second.StartedAt - p.First.FinishedAt!.Value)
            .ShouldBe([TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(40)]);
    }

    [Fact]
    public async Task A_non_retryable_exception_dead_letters_at_once_and_a_replay_starts_a_new_budget()
    {
        await using var host = await TestHost.StartAsync(cronlyn => cronlyn.AddFlakyJob(job => job.Retry = RetryPolicy.Exponential(3, TimeSpan.FromSeconds(1)).DoNotRetry<ArgumentException>()));
        var id = await host.Jobs.EnqueueAsync<Flaky>(new Ticket("arg", level: 100));
        await host.RunUntilDoneAsync();
        ((await host.Storage.GetJobAsync(id))!.State).ShouldBe(JobState.DeadLettered);
        (await host.Storage.GetAttemptsAsync(id)).ShouldHaveSingleItem();

        var retried = await host.Jobs.EnqueueAsync<Flaky>(new Ticket("x", level: 100));
        await host.RunUntilDoneAsync();
        ((await host.Storage.GetAttemptsAsync(retried)).Count).ShouldBe(3);

        await host.Jobs.RetryAsync(retried);
        await host.RunUntilDoneAsync();
        var history = await host.Storage.GetAttemptsAsync(retried);
        history.Count.ShouldBe(6);
        ((await host.Storage.GetJobAsync(retried))!.State).ShouldBe(JobState.DeadLettered);
    }
}
