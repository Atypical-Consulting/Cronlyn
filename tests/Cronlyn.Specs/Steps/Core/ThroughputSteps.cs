using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Cronlyn.Specs.Steps.Core;

/// <summary>
/// CORE: Throughput.feature, on the in-memory storage under the fake clock. Every step that names a time moves the clock there first; the
/// throughput is always read through <see cref="IJobScheduler.GetThroughputAsync"/>, the counter calls observed on <see cref="StorageProbe"/>.
/// The client-mode scenario's steps are in <c>HttpApiSteps</c>.
/// </summary>
[Binding]
[Scope(Feature = "Throughput")]
public sealed class ThroughputSteps(CronlynTestContext context, LifecycleProbe probe)
{
    private const string ImportOrder = "import-order";

    private readonly SkippedJobs _skipped = new();
    private readonly List<DateTimeOffset> _named = [];

    private StorageProbe Probe => (StorageProbe)(object)context.ProbedStorage;

    private IReadOnlyList<ThroughputBucket> Buckets
    {
        get => field ?? throw new InvalidOperationException("No step read the throughput.");
        set;
    }

    /// <summary>
    /// Jobs are registered before the nodes start, and these scenarios start them early (the first step that names a time): every job the
    /// feature runs, the skipping middleware and the log capture are set up here. "import-order" retries once after 1 minute, and a
    /// <see cref="NotRetriedException"/> dead-letters it at once.
    /// </summary>
    [BeforeScenario]
    public void RegisterJobs()
    {
        context.RegisterJob(ImportOrder, job => job.Retry = RetryPolicy.Exponential(2, TimeSpan.FromMinutes(1)).DoNotRetry<NotRetriedException>());
        foreach (var name in new[] { "send-otp", "sync-stock", "rebuild-index" })
        {
            context.RegisterJob(name);
        }

        context.CronlynConfiguration.Add(c => c.UseMiddleware<NamedSkipMiddleware>());
        context.ServiceConfiguration.Add(s => s.AddSingleton(_skipped).AddSingleton<ILoggerProvider>(probe.Logs));
    }

    // ------------------------------------------------------------ executions

    [Given(@"^(\d+) executions? of ""([^""]+)"" succeeds? at (\S+)$")]
    public async Task GivenExecutionsSucceedAt(int count, string name, string at)
    {
        await AdvanceToAsync(Time(at));
        context.Runs.SetBehaviour(name, _ => Task.CompletedTask);
        await ShouldAllBeAsync(await EnqueueAsync(name, count), JobState.Succeeded);
    }

    [Given(@"^(\d+) executions? of ""([^""]+)"" (?:is|are) dead-lettered at (\S+)$")]
    public async Task GivenExecutionsAreDeadLetteredAt(int count, string name, string at)
    {
        await AdvanceToAsync(Time(at));
        context.Runs.Throw(name, () => new NotRetriedException());
        await EnqueueAsync(name, count);
        context.Runs.SetBehaviour(name, _ => Task.CompletedTask);
        (await context.Scheduler.GetJobAsync(context.LastJobId!.Value))!.State.ShouldBe(JobState.DeadLettered);
    }

    [Given(@"^""([^""]+)"" fails its first attempt at (\S+) and succeeds on its retry at (\S+)$")]
    public async Task GivenFailsThenSucceeds(string name, string failsAt, string succeedsAt)
    {
        await AdvanceToAsync(Time(failsAt));
        context.Runs.SetBehaviour(name, run => run.Attempt == 1 ? Task.FromException(new InvalidOperationException("Simulated failure.")) : Task.CompletedTask);
        await EnqueueAsync(name, 1);
        await AdvanceToAsync(Time(succeedsAt));
        context.Runs.Of(name).Select(r => r.StartedAt).ShouldBe([Time(failsAt), Time(succeedsAt)]);
        (await context.Scheduler.GetJobAsync(context.LastJobId!.Value))!.State.ShouldBe(JobState.Succeeded);
    }

    [Given(@"^it is replayed at (\S+) and succeeds at (\S+)$")]
    public async Task GivenItIsReplayed(string replayedAt, string succeedsAt)
    {
        await AdvanceToAsync(Time(replayedAt));
        var end = Time(succeedsAt);
        context.WakeUps.Add(end);
        context.Runs.SetBehaviour(ImportOrder, run => run.BlockOn(Task.Delay(end - run.StartedAt, context.Clock)));
        (await context.Scheduler.RetryAsync(context.LastJobId!.Value)).ShouldBeTrue();
        await AdvanceToAsync(end);
        (await context.Scheduler.GetJobAsync(context.LastJobId!.Value))!.State.ShouldBe(JobState.Succeeded);
    }

    [Given(@"^each node runs (\d+) executions of ""([^""]+)"" that succeed at (\S+)$")]
    public async Task GivenEachNodeRuns(int perNode, string name, string at)
    {
        // Each node holds at most perNode runs, and no run ends before all are running: every node runs exactly perNode of them.
        context.CronlynConfiguration.Add(c => c.Node.Workers = perNode);
        var total = perNode * context.NodeCount;
        var allRunning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        context.Runs.SetBehaviour(name, run =>
        {
            if (context.Runs.Of(name).Count >= total)
            {
                allRunning.TrySetResult();
            }

            return run.BlockOn(allRunning.Task);
        });
        await AdvanceToAsync(Time(at));
        await ShouldAllBeAsync(await EnqueueAsync(name, total), JobState.Succeeded);
        context.Runs.Of(name).GroupBy(r => r.Node).Select(g => g.Count()).ShouldBe(Enumerable.Repeat(perNode, context.NodeCount));
    }

    [Given(@"^the first node runs (\d+) executions of ""([^""]+)"" and the second node (\d+), from (\S+) until (\S+)$")]
    public async Task GivenTwoNodesRun(int first, string name, int second, string from, string until)
    {
        context.NodeConfiguration.Add((index, c) => c.Node.Workers = index == 0 ? first : second);
        var end = Time(until);
        context.WakeUps.Add(end);
        context.Runs.SetBehaviour(name, run => run.BlockOn(Task.Delay(end - run.StartedAt, context.Clock)));
        await AdvanceToAsync(Time(from));
        await EnqueueAsync(name, first + second);
        context.Runs.Of(name).Count(r => r.Node == "node-1").ShouldBe(first);
        context.Runs.Of(name).Count(r => r.Node == "node-2").ShouldBe(second);
    }

    [Given(@"^""([^""]+)"" has a time-to-live of 1 minute$")]
    public void GivenATimeToLiveOfOneMinute(string name) => context.RegisterJob(name, job => job.TimeToLive = TimeSpan.FromMinutes(1));

    [Given(@"^""([^""]+)"" is enqueued in the queue ""([^""]+)"" at (\S+)$")]
    public async Task GivenEnqueuedInTheQueueAt(string name, string queue, string at)
    {
        await AdvanceToAsync(Time(at));
        await context.EnqueueAsync(name, options: new EnqueueOptions { Queue = queue });
        if ((await context.Scheduler.GetJobAsync(context.LastJobId!.Value))!.ExpiresAt is { } expiresAt)
        {
            context.WakeUps.Add(expiresAt);
        }
    }

    [Given(@"^a middleware skips ""([^""]+)"", which runs at (\S+)$")]
    public async Task GivenAMiddlewareSkips(string name, string at)
    {
        _skipped.Names.Add(name);
        await AdvanceToAsync(Time(at));
        await ShouldAllBeAsync(await EnqueueAsync(name, 1), JobState.Skipped);
    }

    [Given(@"^""([^""]+)"" is scheduled for (\S+) and cancelled at (\S+)$")]
    public async Task GivenScheduledAndCancelled(string name, string runAt, string cancelledAt)
    {
        await context.EnsureStartedAsync();
        var id = await context.Scheduler.ScheduleAsync(name, null, Time(runAt));
        await AdvanceToAsync(Time(cancelledAt));
        (await context.Scheduler.CancelAsync(id)).ShouldBe(CancelResult.Cancelled);
    }

    [Given(@"^the (\d\d:\d\d) run of ""([^""]+)"" needs until (\S+)$")]
    public async Task GivenTheRunNeedsUntil(string runAt, string name, string until)
    {
        var end = Time(until);
        context.Runs.SetBehaviour(name, run =>
        {
            if (context.Runs.Of(name)[0] != run)
            {
                return Task.CompletedTask;
            }

            context.WakeUps.Add(end);
            return run.BlockOn(Task.Delay(end - run.StartedAt, context.Clock));
        });
        await AdvanceToAsync(Time(runAt));
        context.Runs.Of(name).ShouldHaveSingleItem().IsRunning.ShouldBeTrue();
    }

    // ------------------------------------------------------------ storage

    [Given(@"^the storage refuses every counter write$")]
    public void GivenTheStorageRefusesCounterWrites() => Probe.RefuseCounterWrites = true;

    [When(@"^the storage accepts counter writes again$")]
    public void WhenTheStorageAcceptsCounterWrites() => Probe.RefuseCounterWrites = false;

    [Then(@"^the node has added (\d+) to the counter ""([^""]+)"" with the expiry (\S+)$")]
    public void ThenTheNodeHasAdded(long delta, string key, string expiresAt)
    {
        var write = Probe.Counters.Where(c => c.Key == key && c.Delta != 0).ShouldHaveSingleItem();
        write.Delta.ShouldBe(delta);
        write.ExpiresAt.ShouldBe(CronlynTestContext.ParseTime(expiresAt));
    }

    // ------------------------------------------------------------ reads

    [Given(@"^the throughput of the last (hour|day|week) is read at (\S+)$")]
    [When(@"^the throughput of the last (hour|day|week) is read at (\S+)$")]
    public async Task WhenTheThroughputIsRead(string range, string at)
    {
        await AdvanceToAsync(Time(at));
        Buckets = await context.Scheduler.GetThroughputAsync(range switch
        {
            "hour" => ThroughputRange.LastHour,
            "day" => ThroughputRange.LastDay,
            _ => ThroughputRange.LastWeek,
        });
    }

    [Then(@"^it has (\d+) buckets of 1 (minute|hour|day), the first starting at (\S+) and the last at (\S+)$")]
    public void ThenItHasBuckets(int count, string unit, string first, string last)
    {
        var size = CronlynTestContext.ParseDuration(1, unit);
        Buckets.Count.ShouldBe(count);
        Buckets[0].Start.ShouldBe(CronlynTestContext.ParseTime(first));
        Buckets[^1].Start.ShouldBe(CronlynTestContext.ParseTime(last));
        Buckets.Zip(Buckets.Skip(1), (a, b) => b.Start - a.Start).ShouldAllBe(step => step == size);
    }

    [Then(@"^the (\S+) bucket has (.+)$")]
    public void ThenTheBucketHas(string start, string counts)
    {
        var at = Time(start);
        _named.Add(at);
        var bucket = Buckets.Where(b => b.Start == at).ShouldHaveSingleItem();
        foreach (var item in counts.Replace(" and ", ", ", StringComparison.Ordinal).Split(", "))
        {
            var parts = item.Split(' ');
            var expected = long.Parse(parts[0], CultureInfo.InvariantCulture);
            switch (parts[1])
            {
                case "executions":
                    new[] { bucket.Succeeded, bucket.Skipped, bucket.Expired, bucket.Cancelled, bucket.DeadLettered }.ShouldAllBe(c => c == expected, $"bucket {start}");
                    break;
                case "Running":
                    bucket.Running.ShouldBe(expected, $"Running in bucket {start}");
                    break;
                default:
                    Count(bucket, Enum.Parse<JobState>(parts[1])).ShouldBe(expected, $"{parts[1]} in bucket {start}");
                    break;
            }
        }
    }

    [Then(@"^every other bucket has 0 executions$")]
    public void ThenEveryOtherBucketIsEmpty()
        => Buckets.Where(b => !_named.Contains(b.Start)).ShouldAllBe(b => b.Succeeded == 0 && b.Skipped == 0 && b.Expired == 0 && b.Cancelled == 0 && b.DeadLettered == 0);

    [Then(@"^no bucket has a Running value$")]
    public void ThenNoBucketHasARunningValue() => Buckets.ShouldAllBe(b => b.Running == null);

    // ------------------------------------------------------------ helpers

    private static long Count(ThroughputBucket bucket, JobState state) => state switch
    {
        JobState.Succeeded => bucket.Succeeded,
        JobState.Skipped => bucket.Skipped,
        JobState.Expired => bucket.Expired,
        JobState.Cancelled => bucket.Cancelled,
        JobState.DeadLettered => bucket.DeadLettered,
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, null),
    };

    /// <summary>
    /// Moves the clock to <paramref name="target"/>, stopping at each whole minute of the last 2 hours on the way: a real node runs a cycle every
    /// second, so it samples the running attempts in every minute; the scenario's clock jumps, and only needs a cycle in each minute it checks.
    /// </summary>
    private async Task AdvanceToAsync(DateTimeOffset target)
    {
        var minute = TimeSpan.FromMinutes(1);
        var now = context.Clock.GetUtcNow();
        for (var at = new DateTimeOffset(Math.Max(now.UtcTicks, (target - TimeSpan.FromHours(2)).UtcTicks) / minute.Ticks * minute.Ticks, TimeSpan.Zero) + minute; at < target; at += minute)
        {
            context.WakeUps.Add(at);
        }

        await context.AdvanceToAsync(target);
    }

    private async Task<List<JobId>> EnqueueAsync(string name, int count)
    {
        var ids = new List<JobId>();
        for (var i = 0; i < count; i++)
        {
            ids.Add(await context.EnqueueAsync(name));
        }

        await context.WaitUntilIdleAsync();
        return ids;
    }

    private async Task ShouldAllBeAsync(List<JobId> ids, JobState state)
    {
        foreach (var id in ids)
        {
            (await context.Scheduler.GetJobAsync(id))!.State.ShouldBe(state);
        }
    }

    /// <summary>A time of day on the scenario's current day (UTC), or a full ISO 8601 time.</summary>
    private DateTimeOffset Time(string text) => text.Contains('T', StringComparison.Ordinal)
        ? CronlynTestContext.ParseTime(text)
        : new DateTimeOffset(DateOnly.FromDateTime(context.Clock.GetUtcNow().UtcDateTime).ToDateTime(TimeOnly.Parse(text, CultureInfo.InvariantCulture)), TimeSpan.Zero);
}

/// <summary>The job names <see cref="NamedSkipMiddleware"/> skips.</summary>
public sealed class SkippedJobs
{
    public HashSet<string> Names { get; } = [];
}

/// <summary>Does not call the job for the names in <see cref="SkippedJobs"/>, so their executions end <see cref="JobState.Skipped"/>.</summary>
public sealed class NamedSkipMiddleware(SkippedJobs skipped) : IJobMiddleware
{
    public Task InvokeAsync(JobContext context, JobDelegate next) => skipped.Names.Contains(context.JobName) ? Task.CompletedTask : next(context);
}

/// <summary>Dead-letters "import-order" at once (its retry policy does not retry it).</summary>
public sealed class NotRetriedException() : Exception("Simulated failure, not retried.");
