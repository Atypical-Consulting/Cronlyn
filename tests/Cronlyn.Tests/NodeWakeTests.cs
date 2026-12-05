using System.Collections.Concurrent;
using System.Reflection;
using Cronlyn.Engine;
using Cronlyn.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Tests;

/// <summary>
/// What a node's loop does when it is woken: an enqueue wakes it to a claim alone; the time-driven work (occurrences, promotion, expiry) and
/// the read of the paused queues run once per poll interval, or at once when a run ends while missed occurrences are being caught up (the
/// work) or a queue is paused or resumed in this process (the read).
/// </summary>
public class NodeWakeTests
{
    private static readonly string[] OncePerPoll =
        [nameof(IJobStorage.GetDueRecurringJobsAsync), nameof(IJobStorage.PromoteDueJobsAsync), nameof(IJobStorage.ExpireJobsAsync), nameof(IJobStorage.GetValueAsync)];

    [Fact]
    public async Task An_enqueue_wakes_the_node_to_a_claim_alone()
    {
        var recorder = (CallRecorder)(object)DispatchProxy.Create<IJobStorage, CallRecorder>();
        await using var host = await TestHost.StartAsync(
            cronlyn => cronlyn.AddHourlyJob(),
            services => services.AddSingleton<IJobStorage>(sp => (IJobStorage)(object)recorder.Wrap(ActivatorUtilities.CreateInstance<InMemoryJobStorage>(sp))));
        var ct = TestContext.Current.CancellationToken;

        // Full cycles at the start time, then the loop waits for its poll: the next full cycle is due a poll interval later, and the fake
        // clock stays put.
        await host.Jobs.WaitUntilIdleAsync(ct);
        await host.Clock.TimerAsync(t => t.Due == TimeSpan.FromSeconds(1) && !t.Disposed, "the loop waits for its next poll");
        recorder.Calls.Clear();

        var id = await host.Jobs.EnqueueAsync<Hourly>(cancellationToken: ct);
        await host.Clock.UntilAsync(async () => (await host.Storage.GetJobAsync(id, ct))?.State == JobState.Succeeded, "the woken node runs the job");

        recorder.Calls.ShouldContain(nameof(IJobStorage.AcquireBatchAsync));
        recorder.Calls.Where(OncePerPoll.Contains).ShouldBeEmpty();

        // The poll interval passes: the next cycle runs the time-driven work again.
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        await host.Clock.UntilAsync(() => Task.FromResult(recorder.Calls.Contains(nameof(IJobStorage.PromoteDueJobsAsync))), "the poll runs a full cycle");
        recorder.Calls.ShouldContain(nameof(IJobStorage.GetDueRecurringJobsAsync));
        recorder.Calls.ShouldContain(nameof(IJobStorage.ExpireJobsAsync));
        recorder.Calls.ShouldContain(nameof(IJobStorage.GetValueAsync));
    }

    [Fact]
    public async Task A_queue_paused_in_this_process_holds_at_once_for_the_woken_node()
    {
        await using var host = await TestHost.StartAsync(cronlyn => cronlyn.AddHourlyJob());
        var ct = TestContext.Current.CancellationToken;
        await host.Jobs.WaitUntilIdleAsync(ct); // the node knows no queue is paused, and reads it again only at the next poll
        await host.Clock.TimerAsync(t => t.Due == TimeSpan.FromSeconds(1) && !t.Disposed, "the loop waits for its next poll");

        await host.Jobs.PauseQueueAsync("default", "maintenance", ct); // a pause with a reason invalidates the cache too
        var timers = host.Clock.Timers.Count;
        var id = await host.Jobs.EnqueueAsync<Hourly>(cancellationToken: ct);
        await host.Clock.UntilAsync(() => Task.FromResult(host.Clock.Timers.Count > timers), "the woken node ran a cycle and waits again");

        (await host.Storage.GetJobAsync(id, ct))!.State.ShouldBe(JobState.Enqueued);

        await host.Jobs.ResumeQueueAsync("default", ct);
        await host.Clock.UntilAsync(async () => (await host.Storage.GetJobAsync(id, ct))?.State == JobState.Succeeded, "the resume wakes the node, which runs the job");
    }

    [Fact]
    public async Task Catch_up_runs_follow_one_another_without_waiting_for_the_poll()
    {
        var start = new DateTimeOffset(2026, 12, 4, 10, 5, 0, TimeSpan.Zero);
        await using var host = await TestHost.StartAsync(
            cronlyn => cronlyn.AddHourlyJob(job =>
            {
                job.Misfire = MisfirePolicy.RunAll;
                job.RunOn("0 * * * *");
            }), now: start, start: false);
        var ct = TestContext.Current.CancellationToken;

        // Registered at 10:05, node down until 13:05; the fake clock never moves again, so the loop's poll never fires: only the end of each
        // catch-up run can wake the node to the cycle that creates the next one.
        // Stored as a 0.1 node seeded it (the legacy fingerprint keeps the row and its cursor), with no next due time yet.
        var schedule = new RecurringSchedule { Cron = "0 * * * *" };
        await host.Storage.SaveRecurringJobAsync(new RecurringJobWrite
        {
            Job = new RecurringJob
            {
                Name = "hourly", JobName = "hourly", Schedule = schedule, Source = RecurringJobSource.Code, CreatedAt = start, UpdatedAt = start,
                SeedFingerprint = ScheduleMath.LegacyFingerprint(schedule.Cron, schedule.TimeZone),
            },
            ExpectedRevision = 0,
        }, ct);
        host.Clock.SetUtcNow(start.AddHours(3));
        await host.StartNodeAsync();

        await host.Clock.UntilAsync(
            async () => (await host.Storage.CountJobsAsync(new JobQuery { JobName = "hourly", States = [JobState.Succeeded] }, ct)) == 3,
            "the three catch-up runs succeed one after another");
        var jobs = (await host.Storage.QueryJobsAsync(new JobQuery { JobName = "hourly", Limit = 100 }, ct)).Items;
        jobs.Select(j => j.OccurrenceKey).Order().ShouldBe(["hourly@2026-12-04T11:00:00.0000000Z", "hourly@2026-12-04T12:00:00.0000000Z", "hourly@2026-12-04T13:00:00.0000000Z"]);
    }

    /// <summary>Forwards every call to a storage and records the name of each method called.</summary>
    public class CallRecorder : DispatchProxy
    {
        private IJobStorage _inner = null!;

        public ConcurrentQueue<string> Calls { get; } = new();

        internal CallRecorder Wrap(IJobStorage inner)
        {
            _inner = inner;
            return this;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            Calls.Enqueue(targetMethod!.Name);
            return targetMethod.Invoke(_inner, args);
        }
    }
}
