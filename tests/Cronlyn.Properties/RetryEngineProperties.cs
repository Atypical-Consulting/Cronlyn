using Cronlyn.Tests.Payloads;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Properties;

/// <summary>docs/execution.md "Retries": attempt counting and backoff, through the engine.</summary>
public class RetryEngineProperties
{
    [Fact]
    public async Task A_failing_job_gets_exactly_its_attempts_with_exponential_backoff_then_is_dead_lettered()
    {
        foreach (var (attempts, delaySeconds, jitter, failures) in Gen.Select(Gen.Int[1, 6], Gen.Int[1, 120], Gen.OneOf(0.0, 0.2, 0.5), Gen.Int[0, 8]).Array[15].Single())
        {
            var policy = RetryPolicy.Exponential(attempts, TimeSpan.FromSeconds(delaySeconds), jitter);
            await using var host = await TestHost.StartAsync(cronlyn => cronlyn.AddFlakyJob(job => job.Retry = policy));

            var id = await host.Jobs.EnqueueAsync<Flaky>(new Ticket("x", level: failures));
            await host.RunUntilDoneAsync();

            var job = (await host.Storage.GetJobAsync(id))!;
            var history = await host.Storage.GetAttemptsAsync(id);
            var succeeded = failures < attempts;
            job.State.ShouldBe(succeeded ? JobState.Succeeded : JobState.DeadLettered);
            history.Count.ShouldBe(succeeded ? failures + 1 : attempts);
            (history.Select(a => a.Number)).ShouldBe(Enumerable.Range(1, history.Count));
            foreach (var a in history.SkipLast(succeeded ? 1 : 0)) { a.Outcome.ShouldBe((AttemptOutcome?)AttemptOutcome.Failed); }

            for (var i = 1; i < history.Count; i++)
            {
                var gap = history[i].StartedAt - history[i - 1].FinishedAt!.Value;
                var baseDelay = TimeSpan.FromSeconds(delaySeconds * Math.Pow(2, i - 1));
                gap.ShouldBeInRange(baseDelay * (1 - jitter) - TimeSpan.FromMilliseconds(1), baseDelay * (1 + jitter) + TimeSpan.FromMilliseconds(1));
            }
        }
    }
}
