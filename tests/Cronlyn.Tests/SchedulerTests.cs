using Cronlyn.Tests.Payloads;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Tests;

/// <summary>docs/execution.md "Idempotency keys" and "Time-to-live", docs/scheduling.md "Run later", through IJobScheduler.</summary>
public class SchedulerTests
{
    [Theory]
    [InlineData(0, false, true)]
    [InlineData(120, true, true)]
    [InlineData(120, false, true)]
    [InlineData(121, false, false)]
    public async Task The_same_key_returns_the_existing_job_within_the_window_whatever_its_state(int gapMinutes, bool runFirst, bool same)
    {
        await using var host = await TestHost.StartAsync(cronlyn =>
        {
            cronlyn.IdempotencyWindow = TimeSpan.FromHours(2);
            cronlyn.AddPingJob().AddFlakyJob();
        });

        var options = new EnqueueOptions { IdempotencyKey = "order-981" };
        var first = await host.Jobs.EnqueueAsync<Ping>(new Ticket("T"), options);
        if (runFirst)
        {
            await host.RunUntilDoneAsync(maxClockMoves: 0);
            (await host.Storage.GetJobAsync(first))!.State.ShouldBe(JobState.Succeeded);
        }

        host.Clock.Advance(TimeSpan.FromMinutes(gapMinutes));
        (await host.Jobs.EnqueueAsync<Ping>(new Ticket("T"), options) == first).ShouldBe(same);
        (await host.Jobs.EnqueueAsync<Flaky>(new Ticket("T"), options)).ShouldNotBe(first);
    }

    [Theory]
    [InlineData(30, 10, JobState.Scheduled)]
    [InlineData(30, null, JobState.Scheduled)]
    [InlineData(0, 10, JobState.Enqueued)]
    [InlineData(-5, null, JobState.Enqueued)]
    public async Task A_scheduled_job_waits_for_its_time_and_a_time_to_live_counts_from_it(int delayMinutes, int? ttlMinutes, JobState state)
    {
        // The node starts after the stored job is read: a running node claims a due job as soon as it is enqueued.
        await using var host = await TestHost.StartAsync(cronlyn => cronlyn.AddPingJob(), start: false);
        var now = host.Clock.GetUtcNow();
        var options = new EnqueueOptions { TimeToLive = ttlMinutes is { } t ? TimeSpan.FromMinutes(t) : null };
        var id = await host.Jobs.ScheduleAsync<Ping>(new Ticket("T"), now.AddMinutes(delayMinutes), options);

        var due = delayMinutes > 0 ? now.AddMinutes(delayMinutes) : now;
        var job = (await host.Storage.GetJobAsync(id))!;
        (job.State, job.DueAt, job.ExpiresAt).ShouldBe((state, due, ttlMinutes is { } ttl ? due.AddMinutes(ttl) : (DateTimeOffset?)null));

        await host.StartNodeAsync();
        await host.RunUntilDoneAsync(maxClockMoves: 0);
        (await host.Storage.GetJobAsync(id))!.State.ShouldBe(state == JobState.Scheduled ? JobState.Scheduled : JobState.Succeeded);
        await host.RunUntilDoneAsync();
        var done = (await host.Storage.GetJobAsync(id))!;
        (done.State, done.StartedAt).ShouldBe((JobState.Succeeded, (DateTimeOffset?)due));
    }

    [Fact]
    public async Task The_tenant_of_an_enqueue_is_stored_on_the_job_and_cannot_be_empty()
    {
        await using var host = await TestHost.StartAsync(cronlyn => cronlyn.AddPingJob());

        var id = await host.Jobs.EnqueueAsync<Ping>(new Ticket("T"), new EnqueueOptions { Tenant = "acme" });

        (await host.Storage.GetJobAsync(id))!.Tenant.ShouldBe("acme");
        await Should.ThrowAsync<ArgumentException>(() => host.Jobs.EnqueueAsync<Ping>(new Ticket("T"), new EnqueueOptions { Tenant = " " }));
    }
}
