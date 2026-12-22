using Cronlyn.Storage;

namespace Cronlyn.Tests;

/// <summary>docs/execution.md: concurrency limits and idempotency keys, as properties of the claim and enqueue operations.</summary>
public class InMemoryStorageTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);

    private static NewJob Job(string name, string? key = null, DateTimeOffset? createdAt = null, string? idempotencyKey = null, DateTimeOffset? window = null) => new()
    {
        Id = JobId.New(TimeProvider.System),
        JobName = name,
        State = JobState.Enqueued,
        CreatedAt = createdAt ?? T0,
        DueAt = createdAt ?? T0,
        ConcurrencyKey = key,
        IdempotencyKey = idempotencyKey,
        IdempotencyWindowStart = window,
    };

    private static AcquireRequest Acquire(IReadOnlyDictionary<string, ConcurrencyLimit> limits) => new()
    {
        NodeId = "node-1",
        Queues = ["default"],
        JobNames = ["a", "b"],
        Limits = limits,
        Now = T0,
    };

    /// <summary>Jobs of 'a' with keys k1, k1, k1, k2, k2, none, none, and two of 'b' (no limit); claims until nothing is claimable.</summary>
    [Theory]
    [InlineData(null, null, 7)]
    [InlineData(3, null, 3)]
    [InlineData(null, 1, 4)]
    [InlineData(null, 2, 6)]
    [InlineData(5, 1, 4)]
    [InlineData(3, 2, 3)]
    public async Task Claims_stop_at_the_global_and_per_key_limits(int? max, int? perKey, int claimedA)
    {
        var storage = new InMemoryJobStorage();
        foreach (var key in new[] { "k1", "k1", "k1", "k2", "k2", null, null })
        {
            await storage.EnqueueAsync(Job("a", key));
        }

        await storage.EnqueueAsync(Job("b", "k1"));
        await storage.EnqueueAsync(Job("b", "k1"));
        var limits = new Dictionary<string, ConcurrencyLimit> { ["a"] = new(max, perKey) };
        var claimed = new List<JobExecution>();
        while (await storage.TryAcquireAsync(Acquire(limits)) is { } lease)
        {
            claimed.Add(lease.Job);
        }

        claimed.Count(j => j.JobName == "b").ShouldBe(2);
        var runningA = claimed.Where(j => j.JobName == "a").ToList();
        runningA.Count.ShouldBe(claimedA);
        if (perKey is { } limit)
        {
            runningA.Where(j => j.ConcurrencyKey is not null).GroupBy(j => j.ConcurrencyKey).ShouldAllBe(g => g.Count() <= limit);
        }
    }

    [Theory]
    [InlineData("a", "order-1", 30, 30, false)]
    [InlineData("a", "order-1", 30, 31, true)]
    [InlineData("a", "order-2", 30, 0, true)]
    [InlineData("b", "order-1", 30, 0, true)]
    public async Task An_idempotency_key_deduplicates_within_its_window_and_per_job_name(string name, string key, int firstMinute, int windowMinute, bool created)
    {
        var storage = new InMemoryJobStorage();
        var first = Job("a", createdAt: T0.AddMinutes(firstMinute), idempotencyKey: "order-1");
        (await storage.EnqueueAsync(first)).Created.ShouldBeTrue();

        var second = Job(name, createdAt: T0.AddMinutes(200), idempotencyKey: key, window: T0.AddMinutes(windowMinute));
        (await storage.EnqueueAsync(second)).ShouldBe(new EnqueueResult(created ? second.Id : first.Id, created));
        (await storage.CountJobsAsync(new JobQuery())).ShouldBe(created ? 2 : 1);
    }

    [Fact]
    public async Task A_limit_frees_up_when_a_running_job_finishes()
    {
        var storage = new InMemoryJobStorage();
        await storage.EnqueueAsync(Job("a"));
        await storage.EnqueueAsync(Job("a"));
        var limits = new Dictionary<string, ConcurrencyLimit> { ["a"] = new(1, null) };

        var first = (await storage.TryAcquireAsync(Acquire(limits)))!;
        (await storage.TryAcquireAsync(Acquire(limits))).ShouldBeNull();
        (await storage.CompleteAttemptAsync(first, new AttemptCompletion { Outcome = AttemptOutcome.Succeeded, NewState = JobState.Succeeded, FinishedAt = T0 })).ShouldBeTrue();
        (await storage.TryAcquireAsync(Acquire(limits))).ShouldNotBeNull();
    }

    [Fact]
    public async Task An_occurrence_key_creates_one_execution_whatever_the_job()
    {
        var storage = new InMemoryJobStorage();
        var first = Job("a") with { OccurrenceKey = "a@2026-12-04T10:00:00Z" };
        (await storage.EnqueueAsync(first)).Created.ShouldBeTrue();
        var again = await storage.EnqueueAsync(Job("a") with { OccurrenceKey = "a@2026-12-04T10:00:00Z" });
        (again.Created, again.Id).ShouldBe((false, first.Id));
        (await storage.EnqueueAsync(Job("a") with { OccurrenceKey = "a@2026-12-04T11:00:00Z" })).Created.ShouldBeTrue();
    }

    /// <summary>
    /// Found by Cronlyn.Properties/StorageModelProperties: the in-memory provider forgot a cancellation request when the job was released or
    /// retried, so the next attempt ran to the end; the EF Core and Redis providers keep it, and docs/execution.md says the job ends Cancelled.
    /// </summary>
    [Theory]
    [InlineData("released by a dead node")]
    [InlineData("released by its node")]
    [InlineData("retried")]
    public async Task A_cancellation_request_outlives_a_release_or_a_retry_but_not_a_replay(string how)
    {
        var storage = new InMemoryJobStorage();
        var job = Job("a") with { CreatedAt = T0, DueAt = T0 };
        await storage.EnqueueAsync(job);
        static AcquireRequest On(string node, DateTimeOffset now) => new() { NodeId = node, Queues = ["default"], JobNames = ["a"], Now = now };

        await storage.HeartbeatAsync(new NodeInfo { NodeId = "n1" }, T0);
        var lease = (await storage.TryAcquireAsync(On("n1", T0)))!;
        (await storage.RequestCancellationAsync(job.Id, T0)).ShouldBe(CancelResult.Requested);
        var later = T0.AddMinutes(5);
        switch (how)
        {
            case "released by a dead node":
                (await storage.MarkDeadNodesAsync(new Dictionary<string, DateTimeOffset> { ["n1"] = T0 }, later)).ShouldBe([job.Id]);
                break;
            default:
                var retried = how == "retried";
                (await storage.CompleteAttemptAsync(lease, new AttemptCompletion
                {
                    Outcome = retried ? AttemptOutcome.Failed : AttemptOutcome.Released, NewState = retried ? JobState.Scheduled : JobState.Enqueued,
                    FinishedAt = later, NextDueAt = later, CountsTowardRetries = retried,
                })).ShouldBeTrue();
                break;
        }

        (await storage.GetJobAsync(job.Id))!.CancelRequested.ShouldBeTrue();
        await storage.HeartbeatAsync(new NodeInfo { NodeId = "n2" }, later);
        var next = (await storage.TryAcquireAsync(On("n2", later)))!;
        next.Job.Id.ShouldBe(job.Id);
        (await storage.HeartbeatAsync(new NodeInfo { NodeId = "n2" }, later)).ShouldBe([job.Id]);

        (await storage.CompleteAttemptAsync(next, new AttemptCompletion { Outcome = AttemptOutcome.Failed, NewState = JobState.DeadLettered, FinishedAt = later })).ShouldBeTrue();
        (await storage.ReplayAsync(job.Id, later)).ShouldBeTrue();
        (await storage.GetJobAsync(job.Id))!.CancelRequested.ShouldBeFalse();
    }
}
