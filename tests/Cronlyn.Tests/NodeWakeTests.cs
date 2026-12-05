using System.Collections.Concurrent;
using System.Reflection;
using Cronlyn.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Tests;

/// <summary>
/// What a node's loop does when it is woken: an enqueue wakes it to a claim alone; the time-driven work (occurrences, promotion, expiry) runs
/// once per poll interval, or at once when a run ends while missed occurrences are being caught up.
/// </summary>
public class NodeWakeTests
{
    private static readonly string[] TimeDriven = [nameof(IJobStorage.GetRecurringJobsAsync), nameof(IJobStorage.PromoteDueJobsAsync), nameof(IJobStorage.ExpireJobsAsync)];

    [Fact]
    public async Task An_enqueue_wakes_the_node_to_a_claim_alone()
    {
        var recorder = (CallRecorder)(object)DispatchProxy.Create<IJobStorage, CallRecorder>();
        await using var host = await TestHost.StartAsync(
            cronlyn => cronlyn.AddHourlyJob(),
            services => services.AddSingleton<IJobStorage>(sp => (IJobStorage)(object)recorder.Wrap(ActivatorUtilities.CreateInstance<InMemoryJobStorage>(sp))));
        var ct = TestContext.Current.CancellationToken;

        // A full cycle at the start time: the next one is due a poll interval later, and the fake clock stays put.
        await host.Jobs.WaitUntilIdleAsync(ct);
        recorder.Calls.Clear();

        var id = await host.Jobs.EnqueueAsync<Hourly>(cancellationToken: ct);
        await host.Clock.UntilAsync(async () => (await host.Storage.GetJobAsync(id, ct))?.State == JobState.Succeeded, "the woken node runs the job");

        recorder.Calls.ShouldContain(nameof(IJobStorage.AcquireBatchAsync));
        recorder.Calls.Where(TimeDriven.Contains).ShouldBeEmpty();

        // The poll interval passes: the next cycle runs the time-driven work again.
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        await host.Clock.UntilAsync(() => Task.FromResult(recorder.Calls.Contains(nameof(IJobStorage.PromoteDueJobsAsync))), "the poll runs a full cycle");
        recorder.Calls.ShouldContain(nameof(IJobStorage.GetRecurringJobsAsync));
        recorder.Calls.ShouldContain(nameof(IJobStorage.ExpireJobsAsync));
    }

    [Fact]
    public async Task Catch_up_runs_follow_one_another_without_waiting_for_the_poll()
    {
        var start = new DateTimeOffset(2026, 12, 4, 10, 5, 0, TimeSpan.Zero);
        await using var host = await TestHost.StartAsync(
            cronlyn => cronlyn.AddHourlyJob(job => job.RunOn("0 * * * *").Misfire(MisfirePolicy.RunAll)), now: start, start: false);
        var ct = TestContext.Current.CancellationToken;

        // Registered at 10:05, node down until 13:05; the fake clock never moves again, so the loop's poll never fires: only the end of each
        // catch-up run can wake the node to the cycle that creates the next one.
        await host.Storage.SeedRecurringJobAsync(new RecurringJobSeed { Name = "hourly", Cron = "0 * * * *", Now = start }, ct);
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
