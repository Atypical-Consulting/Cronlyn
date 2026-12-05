using Cronlyn.Engine;
using Cronlyn.Storage;
using Cronlyn.Tests.Payloads;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Tests;

/// <summary>The fixed-window counters behind <c>RateLimit</c> (docs/execution.md "Rate limits"): aligned on the UTC clock, never over the limit.</summary>
public class RateLimiterTests
{
    [Fact]
    public void A_window_starts_on_the_utc_clock()
        => RateLimiter.WindowStart(new DateTimeOffset(2026, 12, 4, 11, 7, 42, TimeSpan.FromHours(1)), TimeSpan.FromMinutes(5))
            .ShouldBe(new DateTimeOffset(2026, 12, 4, 10, 5, 0, TimeSpan.Zero));

    [Fact]
    public async Task A_unit_over_the_limit_is_given_back_and_throttled_until_the_window_ends()
    {
        IJobStorage storage = new InMemoryJobStorage();
        var start = new DateTimeOffset(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);
        var counter = RateLimiter.Counter("job:report", "*", start);

        await RateLimiter.TakeAsync(storage, counter, 2, start, TimeSpan.FromMinutes(1), "held back");
        await RateLimiter.TakeAsync(storage, counter, 2, start, TimeSpan.FromMinutes(1), "held back");
        var throttled = await Should.ThrowAsync<JobThrottledException>(() => RateLimiter.TakeAsync(storage, counter, 2, start, TimeSpan.FromMinutes(1), "held back"));

        (counter, throttled.RetryAt, throttled.Reason, throttled.Message).ShouldBe(($"cronlyn:rate:job:report:*:{start.UtcTicks}", start.AddMinutes(1), "rate-limit", "held back"));
        (await RateLimiter.AddAsync(storage, counter, 0, start, TimeSpan.FromMinutes(1))).ShouldBe(2);
    }

    [Fact]
    public async Task Each_rate_limit_key_has_its_own_window()
    {
        await using var host = await TestHost.StartAsync(
            cronlyn => cronlyn.AddFlakyJob(job => job.RateLimit(1, TimeSpan.FromMinutes(1)).RateLimitKey(ticket => ticket.Code)), start: false);
        string[] codes = ["eu", "us", "eu"];
        foreach (var code in codes)
        {
            await host.Jobs.EnqueueAsync<Flaky>(new Ticket(code, level: 0), cancellationToken: TestContext.Current.CancellationToken);
        }

        await host.StartNodeAsync();
        await host.RunUntilDoneAsync(maxClockMoves: 0);

        var jobs = (await host.Storage.QueryJobsAsync(new JobQuery { JobName = "flaky", Limit = 10 })).Items;
        jobs.Count(j => j.State == JobState.Succeeded).ShouldBe(2);
        jobs.Single(j => j.State == JobState.Scheduled).DueAt.ShouldBe(TestHost.Start.AddMinutes(1));
    }

    [Fact]
    public async Task A_counter_outlives_its_window_by_one_more_window()
    {
        var recorder = (ExpiryRecorder)(object)System.Reflection.DispatchProxy.Create<IJobStorage, ExpiryRecorder>();
        var start = new DateTimeOffset(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);

        await RateLimiter.AddAsync((IJobStorage)(object)recorder.Wrap(new InMemoryJobStorage()), "c", 1, start, TimeSpan.FromMinutes(1));

        recorder.ExpiresAt.ShouldBe(start.AddMinutes(2));
    }

    [Fact]
    public async Task An_execution_over_its_job_rate_limit_waits_for_the_next_window_without_using_a_retry()
    {
        await using var host = await TestHost.StartAsync(cronlyn => cronlyn.AddHourlyJob(job => job.RateLimit(1, TimeSpan.FromMinutes(1))), start: false);
        var first = await host.Jobs.EnqueueAsync<Hourly>(cancellationToken: TestContext.Current.CancellationToken);
        var second = await host.Jobs.EnqueueAsync<Hourly>(cancellationToken: TestContext.Current.CancellationToken);
        await host.StartNodeAsync();
        await host.RunUntilDoneAsync(maxClockMoves: 0);

        var jobs = await Task.WhenAll(host.Storage.GetJobAsync(first), host.Storage.GetJobAsync(second));
        var throttled = jobs.Single(j => j!.State != JobState.Succeeded)!;
        var attempt = (await host.Storage.GetAttemptsAsync(throttled.Id)).Single();

        (jobs.Count(j => j!.State == JobState.Succeeded), throttled.State, throttled.DueAt).ShouldBe((1, JobState.Scheduled, TestHost.Start.AddMinutes(1)));
        (attempt.Outcome, attempt.CountsTowardRetries, attempt.Metadata[RateLimiter.ThrottledKey]).ShouldBe((AttemptOutcome.Throttled, false, "rate-limit"));
    }

    /// <summary>Forwards every call to a storage and records the expiry of the last counter increment.</summary>
    public class ExpiryRecorder : System.Reflection.DispatchProxy
    {
        private IJobStorage _inner = null!;

        public DateTimeOffset? ExpiresAt { get; private set; }

        internal ExpiryRecorder Wrap(IJobStorage inner)
        {
            _inner = inner;
            return this;
        }

        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == nameof(IJobStorage.IncrementCounterAsync))
            {
                ExpiresAt = (DateTimeOffset)args![2]!;
            }

            return targetMethod.Invoke(_inner, args);
        }
    }
}
