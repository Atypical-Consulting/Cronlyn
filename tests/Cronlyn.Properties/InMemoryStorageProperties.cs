using Cronlyn.Storage;

namespace Cronlyn.Properties;

/// <summary>docs/execution.md: concurrency limits and idempotency keys, as properties of the claim and enqueue operations.</summary>
public class InMemoryStorageProperties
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

    [Fact]
    public async Task Claims_never_exceed_the_limits_and_stop_only_when_every_waiting_job_is_blocked_by_one() =>
        await Gen.Select(Gen.Int[0, 12], Gen.Int[0, 6], Gen.Int[1, 5].Nullable(), Gen.Int[1, 3].Nullable(), Gen.Int[0, 3].Array[0, 12])
            .SampleAsync(async (countA, countB, max, perKey, keys) =>
            {
                var storage = new InMemoryJobStorage();
                for (var i = 0; i < countA; i++)
                {
                    await storage.EnqueueAsync(Job("a", i < keys.Length && keys[i] > 0 ? $"k{keys[i]}" : null));
                }

                for (var i = 0; i < countB; i++)
                {
                    await storage.EnqueueAsync(Job("b", "k1"));
                }

                var limits = new Dictionary<string, ConcurrencyLimit> { ["a"] = new(max, perKey) };
                var claimed = new List<JobExecution>();
                while (await storage.TryAcquireAsync(Acquire(limits)) is { } lease)
                {
                    claimed.Add(lease.Job);
                    claimed.Count.ShouldBeLessThanOrEqualTo(countA + countB);
                }

                var runningA = claimed.Where(j => j.JobName == "a").ToList();
                claimed.Count(j => j.JobName == "b").ShouldBe(countB); // no limit on b
                runningA.Count.ShouldBeLessThanOrEqualTo(max ?? int.MaxValue);
                if (perKey is { } limit)
                {
                    runningA.Where(j => j.ConcurrencyKey is not null).GroupBy(j => j.ConcurrencyKey).ShouldAllBe(g => g.Count() <= limit);
                }

                // Maximal: every job of 'a' still waiting is blocked by the global or the per-key limit.
                var waiting = (await storage.QueryJobsAsync(new JobQuery { JobName = "a", States = [JobState.Enqueued], Limit = 100 })).Items;
                foreach (var job in waiting)
                {
                    var blocked = runningA.Count >= (max ?? int.MaxValue)
                        || (job.ConcurrencyKey is not null && runningA.Count(r => r.ConcurrencyKey == job.ConcurrencyKey) >= (perKey ?? int.MaxValue));
                    blocked.ShouldBeTrue();
                }

                (waiting.Count + runningA.Count).ShouldBe(countA);
            }, iter: 200);

    [Fact]
    public async Task An_idempotency_key_deduplicates_within_its_window_and_per_job_name() =>
        await Gen.Select(Gen.Int[0, 120], Gen.Int[0, 120], Gen.Bool, Gen.Bool).SampleAsync(async (firstMinute, windowMinute, sameName, sameKey) =>
        {
            var storage = new InMemoryJobStorage();
            var first = Job("a", createdAt: T0.AddMinutes(firstMinute), idempotencyKey: "order-1");
            (await storage.EnqueueAsync(first)).Created.ShouldBeTrue();

            var second = Job(sameName ? "a" : "b", createdAt: T0.AddMinutes(200), idempotencyKey: sameKey ? "order-1" : "order-2", window: T0.AddMinutes(windowMinute));
            var result = await storage.EnqueueAsync(second);

            var duplicate = sameName && sameKey && firstMinute >= windowMinute;
            result.Created.ShouldBe(!duplicate);
            result.Id.ShouldBe(duplicate ? first.Id : second.Id);
            (await storage.CountJobsAsync(new JobQuery())).ShouldBe(duplicate ? 1 : 2);
        }, iter: 200);
}
