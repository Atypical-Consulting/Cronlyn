using System.Globalization;
using Cronlyn.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Tests;

/// <summary>docs/scheduling.md "Misfires": how many catch-up runs each policy creates after downtime.</summary>
public class MisfireTests
{
    [Theory]
    [InlineData(MisfirePolicy.Skip, 0)]
    [InlineData(MisfirePolicy.RunOnce, 1)]
    [InlineData(MisfirePolicy.RunAll, 3)]
    public async Task The_documented_example_from_10_05_to_13_05(MisfirePolicy policy, int runs)
    {
        var start = new DateTimeOffset(2026, 12, 4, 10, 5, 0, TimeSpan.Zero);
        await using var host = await TestHost.StartAsync(cronlyn => cronlyn.AddHourlyJob(job => job.RunOn("0 * * * *").Misfire = policy), now: start);
        await host.RunUntilDoneAsync(maxClockMoves: 0);
        host.Clock.SetUtcNow(start.AddHours(3));
        await host.RunUntilDoneAsync(maxClockMoves: 0);

        var jobs = (await host.Storage.QueryJobsAsync(new JobQuery { JobName = "hourly", Limit = 100 })).Items;
        jobs.Count.ShouldBe(runs);
        if (policy == MisfirePolicy.RunAll)
        {
            jobs.Select(j => j.OccurrenceKey).Order().ShouldBe(["hourly@2026-12-04T11:00:00.0000000Z", "hourly@2026-12-04T12:00:00.0000000Z", "hourly@2026-12-04T13:00:00.0000000Z"]);
        }
    }

    /// <summary>
    /// 60 days of an hourly schedule missed: 1,440 occurrences, more than a node reads in one cycle (1,000). RunOnce still creates one run,
    /// for the last missed occurrence, and a wait until idle covers every cycle the scan needs.
    /// </summary>
    [Theory]
    [InlineData(MisfirePolicy.Skip, new string[0])]
    [InlineData(MisfirePolicy.RunOnce, new[] { "hourly@2027-02-02T10:00:00.0000000Z" })]
    public async Task A_downtime_longer_than_one_cycle_of_occurrences_gets_the_documented_catch_up(MisfirePolicy policy, string[] occurrences)
    {
        var start = new DateTimeOffset(2026, 12, 4, 10, 5, 0, TimeSpan.Zero);
        await using var host = await TestHost.StartAsync(cronlyn => cronlyn.AddHourlyJob(job => job.RunOn("0 * * * *").Misfire = policy), now: start);
        await host.RunUntilDoneAsync(maxClockMoves: 0);
        host.Clock.SetUtcNow(start.AddDays(60));
        await host.RunUntilDoneAsync(maxClockMoves: 0);

        var jobs = (await host.Storage.QueryJobsAsync(new JobQuery { JobName = "hourly", Limit = 100 })).Items;
        jobs.Select(j => j.OccurrenceKey).ShouldBe(occurrences);
        (await host.Storage.GetRecurringJobAsync("hourly"))!.NextDueAt.ShouldBe(new DateTimeOffset(2027, 2, 2, 11, 0, 0, TimeSpan.Zero));
    }

    /// <summary>
    /// The node's own loop claims the 11:00 catch-up run; it finishes while the cycle of <see cref="IJobScheduler.WaitUntilIdleAsync"/> is
    /// looking for work, after that cycle counted it as pending. The wait must not return before the 12:00 and 13:00 runs it makes due.
    /// </summary>
    [Fact]
    public async Task Waiting_until_idle_covers_the_catch_up_runs_that_a_run_finishing_during_the_wait_makes_due()
    {
        var gate = new FirstRunGate();
        var hook = (AcquireHook)(object)System.Reflection.DispatchProxy.Create<IJobStorage, AcquireHook>();
        var start = new DateTimeOffset(2026, 12, 4, 10, 5, 0, TimeSpan.Zero);
        await using var host = await TestHost.StartAsync(
            cronlyn => cronlyn.AddHourlyJob(job => job.RunOn("0 * * * *").Misfire = MisfirePolicy.RunAll),
            services =>
            {
                services.AddSingleton<IJobMiddleware>(gate);
                services.AddSingleton<IJobStorage>(sp => (IJobStorage)(object)hook.Wrap(ActivatorUtilities.CreateInstance<InMemoryJobStorage>(sp)));
            },
            now: start,
            start: false);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        // Registered at 10:05, node down until 13:05: the loop's first cycle claims the 11:00 run, which waits on the gate, then the loop idles.
        var recurring = new RecurringJob
        {
            Name = "hourly",
            JobName = "hourly",
            Schedule = new RecurringSchedule { Cron = "0 * * * *" },
            CreatedAt = start,
            UpdatedAt = start,
            NextDueAt = start.AddMinutes(55),
        };
        await host.Storage.SaveRecurringJobAsync(new RecurringJobWrite { Job = recurring, ExpectedRevision = 0 }, timeout.Token);
        host.Clock.SetUtcNow(start.AddHours(3));
        await host.StartNodeAsync();
        await gate.Started.Task.WaitAsync(timeout.Token);
        var poll = await host.Clock.TimerAsync(t => t.Due == TimeSpan.FromSeconds(1) && !t.Disposed, "the loop waits for its next poll");

        // Once the wait's cycle has found nothing to claim, the 11:00 run finishes, and its end wakes the loop (after leaving the node's running
        // set): the woken loop drops its poll timer.
        hook.AfterEmptyAcquire = () =>
        {
            gate.Release.SetResult();
            host.Clock.Until(() => poll.Disposed, "the run's end wakes the loop");
        };
        await host.Jobs.WaitUntilIdleAsync(timeout.Token);

        hook.AfterEmptyAcquire.ShouldBeNull();
        var jobs = (await host.Storage.QueryJobsAsync(new JobQuery { JobName = "hourly", Limit = 100 }, timeout.Token)).Items;
        jobs.Select(j => (j.OccurrenceKey, j.State)).OrderBy(j => j.OccurrenceKey).ShouldBe(
        [
            ("hourly@2026-12-04T11:00:00.0000000Z", JobState.Succeeded),
            ("hourly@2026-12-04T12:00:00.0000000Z", JobState.Succeeded),
            ("hourly@2026-12-04T13:00:00.0000000Z", JobState.Succeeded),
        ]);
    }

    /// <summary>Holds the first execution until the test releases it.</summary>
    private sealed class FirstRunGate : IJobMiddleware
    {
        private int _runs;

        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task InvokeAsync(JobContext context, JobDelegate next)
        {
            if (Interlocked.Increment(ref _runs) == 1)
            {
                Started.SetResult();
                await Release.Task;
            }

            await next(context);
        }
    }

    /// <summary>Forwards every call to a storage; runs <see cref="AfterEmptyAcquire"/> once, after the first claim that finds nothing.</summary>
    public class AcquireHook : System.Reflection.DispatchProxy
    {
        private IJobStorage _inner = null!;

        public Action? AfterEmptyAcquire { get; set; }

        internal AcquireHook Wrap(IJobStorage inner)
        {
            _inner = inner;
            return this;
        }

        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args)
        {
            var result = targetMethod!.Invoke(_inner, args);
            return targetMethod.Name == nameof(IJobStorage.AcquireBatchAsync) ? ThenAsync((Task<IReadOnlyList<JobLease>>)result!) : result;
        }

        private async Task<IReadOnlyList<JobLease>> ThenAsync(Task<IReadOnlyList<JobLease>> acquire)
        {
            var leases = await acquire;
            if (leases.Count == 0 && AfterEmptyAcquire is { } hook)
            {
                AfterEmptyAcquire = null;
                hook();
            }

            return leases;
        }
    }

    /// <summary>
    /// RunOnce makes one run per downtime: a restart within the threshold of an occurrence runs that occurrence, not a catch-up next to it,
    /// also when the missed occurrences fill a whole cycle (1,000) and the one after them is the on-time one.
    /// </summary>
    [Theory]
    [InlineData("2026-12-04T13:00:30Z", "hourly@2026-12-04T13:00:00.0000000Z")]
    [InlineData("2027-01-15T03:00:30Z", "hourly@2027-01-15T03:00:00.0000000Z")]
    public async Task RunOnce_runs_the_on_time_occurrence_instead_of_a_catch_up(string restart, string occurrence)
    {
        var start = new DateTimeOffset(2026, 12, 4, 10, 5, 0, TimeSpan.Zero);
        await using var host = await TestHost.StartAsync(cronlyn => cronlyn.AddHourlyJob(job => job.RunOn("0 * * * *").Misfire = MisfirePolicy.RunOnce), now: start);
        await host.RunUntilDoneAsync(maxClockMoves: 0);
        host.Clock.SetUtcNow(DateTimeOffset.Parse(restart, CultureInfo.InvariantCulture));
        await host.RunUntilDoneAsync(maxClockMoves: 0);

        var jobs = (await host.Storage.QueryJobsAsync(new JobQuery { JobName = "hourly", Limit = 100 })).Items;
        jobs.Select(j => j.OccurrenceKey).ShouldBe([occurrence]);
    }
}
