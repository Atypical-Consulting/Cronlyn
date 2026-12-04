using Cronlyn.Tests.Payloads;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Properties;

/// <summary>docs/execution.md "Idempotency keys" and "Time-to-live", docs/scheduling.md "Run later", through IJobScheduler.</summary>
public class SchedulerProperties
{
    [Fact]
    public async Task The_same_key_returns_the_existing_job_within_the_window_whatever_its_state()
    {
        foreach (var (windowHours, gapMinutes, runFirst) in Gen.Select(Gen.Int[1, 48], Gen.Int[0, 60 * 60], Gen.Bool).Array[15].Single())
        {
            await using var host = await TestHost.StartAsync(cronlyn =>
            {
                cronlyn.IdempotencyWindow = TimeSpan.FromHours(windowHours);
                cronlyn.AddPingJob().AddFlakyJob();
            });

            var options = new EnqueueOptions { IdempotencyKey = "order-981" };
            var first = await host.Jobs.EnqueueAsync<Ping>(new Ticket("T"), options);
            if (runFirst)
            {
                await host.RunUntilDoneAsync(maxClockMoves: 0);
            }

            host.Clock.Advance(TimeSpan.FromMinutes(gapMinutes));
            var second = await host.Jobs.EnqueueAsync<Ping>(new Ticket("T"), options);
            var other = await host.Jobs.EnqueueAsync<Flaky>(new Ticket("T"), options);

            (second == first).ShouldBe(gapMinutes <= windowHours * 60, $"window {windowHours}h, gap {gapMinutes}min");
            other.ShouldNotBe(first);
        }
    }

    [Fact]
    public async Task A_scheduled_job_waits_for_its_time_and_a_time_to_live_counts_from_it()
    {
        foreach (var (delayMinutes, ttlMinutes) in Gen.Select(Gen.Int[-5, 600], Gen.Int[1, 120].Nullable()).Array[15].Single())
        {
            await using var host = await TestHost.StartAsync(cronlyn => cronlyn.AddPingJob());
            var now = host.Clock.GetUtcNow();
            var options = new EnqueueOptions { TimeToLive = ttlMinutes is { } t ? TimeSpan.FromMinutes(t) : null };
            var id = await host.Jobs.ScheduleAsync<Ping>(new Ticket("T"), now.AddMinutes(delayMinutes), options);

            var job = (await host.Storage.GetJobAsync(id))!;
            var due = delayMinutes > 0 ? now.AddMinutes(delayMinutes) : now;
            job.State.ShouldBe(delayMinutes > 0 ? JobState.Scheduled : JobState.Enqueued);
            job.DueAt.ShouldBe(due);
            job.ExpiresAt.ShouldBe(ttlMinutes is { } ttl ? due.AddMinutes(ttl) : null);

            await host.RunUntilDoneAsync(maxClockMoves: 0);
            (await host.Storage.GetJobAsync(id))!.State.ShouldBe(delayMinutes > 0 ? JobState.Scheduled : JobState.Succeeded);
            await host.RunUntilDoneAsync();
            var done = (await host.Storage.GetJobAsync(id))!;
            done.State.ShouldBe(JobState.Succeeded);
            done.StartedAt.ShouldBe(due);
        }
    }
}
