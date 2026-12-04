using Cronlyn.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Properties;

/// <summary>
/// Model-based check of the <see cref="IJobStorage"/> contract: random operation sequences run against the in-memory provider (the model) and
/// the EF Core provider on SQLite, and every answer and every job must be the same. No Docker; the other providers run the contract suite.
/// </summary>
public class StorageModelProperties
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);
    private static readonly string[] Names = ["a", "b"];
    private static readonly string[] Queues = ["default", "low"];

    private sealed class ModelContext(DbContextOptions<ModelContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.ApplyCronlynConfiguration();
    }

    /// <summary>One operation; indexes pick among the jobs or leases created so far, modulo their count.</summary>
    public abstract record Op;
    public sealed record Enqueue(int Name, int Queue, bool Scheduled, int DueIn, int? TtlMinutes, int? Idempotency, int WindowMinutes, int? Occurrence, int? ConcurrencyKey) : Op;
    public sealed record Acquire(int Node, bool BothQueues, bool OnlyA, int? MaxConcurrency, int? MaxPerKey) : Op;
    public sealed record Complete(int Lease, AttemptOutcome Outcome, JobState NewState, int? RetryIn) : Op;
    public sealed record Cancel(int Job) : Op;
    public sealed record Replay(int Job) : Op;
    public sealed record Delete(int Job) : Op;
    public sealed record Promote : Op;
    public sealed record Expire : Op;
    public sealed record Purge(int AgeMinutes, bool OnlySucceeded) : Op;
    public sealed record Tick(int Minutes) : Op;
    public sealed record Query(int? Name, int? Queue, JobState[]? States, int? DueWithin, bool OldestFirst, int Limit) : Op;

    private static readonly Gen<int?> SmallKey = Gen.Int[0, 1].Nullable();

    private static readonly Gen<Op> Ops = Gen.Frequency(
        (6, Gen.Select(Gen.Int[0, 1], Gen.Int[0, 1], Gen.Bool, Gen.Int[-5, 5], Gen.Int[1, 10].Nullable(), Gen.Select(SmallKey, Gen.Int[0, 15], SmallKey, SmallKey))
            .Select(t => (Op)new Enqueue(t.Item1, t.Item2, t.Item3, t.Item4, t.Item5, t.Item6.Item1, t.Item6.Item2, t.Item6.Item3, t.Item6.Item4))),
        (5, Gen.Select(Gen.Int[0, 1], Gen.Bool, Gen.Bool, Gen.Int[1, 2].Nullable(), Gen.Int[1, 2].Nullable(), (n, q, a, c, k) => (Op)new Acquire(n, q, a, c, k))),
        (4, Gen.Select(Gen.Int[0, 50], Gen.OneOf(AttemptOutcome.Succeeded, AttemptOutcome.Failed, AttemptOutcome.Released, AttemptOutcome.Cancelled),
            Gen.OneOf(JobState.Succeeded, JobState.Scheduled, JobState.Enqueued, JobState.DeadLettered, JobState.Cancelled), Gen.Int[0, 5].Nullable(),
            (l, o, s, r) => (Op)new Complete(l, o, s, r))),
        (1, Gen.Int[0, 50].Select(i => (Op)new Cancel(i))),
        (1, Gen.Int[0, 50].Select(i => (Op)new Replay(i))),
        (1, Gen.Int[0, 50].Select(i => (Op)new Delete(i))),
        (1, Gen.Const((Op)new Promote())),
        (1, Gen.Const((Op)new Expire())),
        (1, Gen.Select(Gen.Int[0, 30], Gen.Bool, (a, s) => (Op)new Purge(a, s))),
        (3, Gen.Int[0, 4].Select(m => (Op)new Tick(m))),
        (3, Gen.Select(SmallKey, SmallKey, Gen.Enum<JobState>().Array[1, 3].Null(), Gen.Int[-5, 5].Nullable(), Gen.Bool, Gen.Int[1, 4],
            (n, q, s, d, o, l) => (Op)new Query(n, q, s, d, o, l))));

    [Fact]
    public async Task The_EF_Core_provider_answers_like_the_in_memory_model() =>
        await Ops.Array[1, 40].SampleAsync(async ops =>
        {
            var file = Path.Combine(Path.GetTempPath(), $"cronlyn-model-{Guid.NewGuid():N}.db");
            var services = new ServiceCollection();
            services.AddDbContext<ModelContext>(o => o.UseSqlite($"Data Source={file};Pooling=False"));
            services.AddCronlyn(c => c.UseEntityFrameworkCore<ModelContext>());
            await using var provider = services.BuildServiceProvider();
            await using (var scope = provider.CreateAsyncScope())
            {
                await scope.ServiceProvider.GetRequiredService<ModelContext>().Database.EnsureCreatedAsync();
            }

            try
            {
                await using var scope = provider.CreateAsyncScope();
                await RunAsync(ops, new InMemoryJobStorage(), scope.ServiceProvider.GetRequiredService<IJobStorage>());
            }
            finally
            {
                File.Delete(file);
            }
        }, iter: 60, threads: 1);

    private static async Task RunAsync(Op[] ops, IJobStorage model, IJobStorage real)
    {
        var now = T0;
        var ids = new List<JobId>();
        var leases = new List<(JobLease Model, JobLease Real)>();
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(T0);

        foreach (var (op, step) in ops.Select((o, i) => (o, i)))
        {
            var at = $"step {step}: {op}\nafter:\n  {string.Join("\n  ", ops.Take(step))}";
            JobId Pick(int i) => ids[i % ids.Count];
            switch (op)
            {
                case Enqueue e:
                    // Strictly increasing creation times: the providers order equal times differently, which the contract allows.
                    now = now.AddSeconds(1);
                    clock.SetUtcNow(now);
                    var job = new NewJob
                    {
                        Id = JobId.New(clock), JobName = Names[e.Name], Queue = Queues[e.Queue], State = e.Scheduled ? JobState.Scheduled : JobState.Enqueued,
                        CreatedAt = now, DueAt = now.AddMinutes(e.DueIn), ExpiresAt = e.TtlMinutes is { } ttl ? now.AddMinutes(ttl) : null,
                        IdempotencyKey = e.Idempotency is { } k ? $"key{k}" : null, IdempotencyWindowStart = e.Idempotency is null ? null : now.AddMinutes(-WindowOf(e)),
                        // Never both keys: the engine sets one or the other, and the contract does not say which wins (EF Core checks the occurrence first).
                        OccurrenceKey = e.Occurrence is { } o && e.Idempotency is null ? $"occ{o}" : null, ConcurrencyKey = e.ConcurrencyKey is { } ck ? $"ck{ck}" : null,
                    };
                    var (m, r) = (await model.EnqueueAsync(job), await real.EnqueueAsync(job));
                    r.ShouldBe(m, at);
                    if (m.Created)
                    {
                        ids.Add(m.Id);
                    }

                    break;
                case Acquire a:
                    var request = new AcquireRequest
                    {
                        NodeId = $"node{a.Node}", Queues = a.BothQueues ? Queues : ["default"], JobNames = a.OnlyA ? ["a"] : Names, Now = now,
                        Limits = new Dictionary<string, ConcurrencyLimit> { ["a"] = new(a.MaxConcurrency, a.MaxPerKey) },
                    };
                    var (ml, rl) = (await model.TryAcquireAsync(request), await real.TryAcquireAsync(request));
                    (rl?.Job.Id, rl?.Attempt, rl?.NodeId).ShouldBe((ml?.Job.Id, ml?.Attempt, ml?.NodeId), at);
                    if (ml is not null)
                    {
                        leases.Add((ml, rl!));
                    }

                    break;
                case Complete c when leases.Count > 0:
                    var lease = leases[c.Lease % leases.Count];
                    var completion = new AttemptCompletion
                    {
                        Outcome = c.Outcome, NewState = c.NewState, FinishedAt = now, NextDueAt = c.RetryIn is { } ri ? now.AddMinutes(ri) : null,
                        CountsTowardRetries = c.Outcome == AttemptOutcome.Failed, ErrorCode = c.NewState == JobState.DeadLettered ? "CRN-TEST" : null,
                    };
                    (await real.CompleteAttemptAsync(lease.Real, completion)).ShouldBe(await model.CompleteAttemptAsync(lease.Model, completion), at);
                    break;
                case Cancel x when ids.Count > 0:
                    (await real.RequestCancellationAsync(Pick(x.Job), now)).ShouldBe(await model.RequestCancellationAsync(Pick(x.Job), now), at);
                    break;
                case Replay x when ids.Count > 0:
                    (await real.ReplayAsync(Pick(x.Job), now)).ShouldBe(await model.ReplayAsync(Pick(x.Job), now), at);
                    break;
                case Delete x when ids.Count > 0:
                    (await real.DeleteJobAsync(Pick(x.Job))).ShouldBe(await model.DeleteJobAsync(Pick(x.Job)), at);
                    break;
                case Promote:
                    (await real.PromoteDueJobsAsync(now)).ShouldBe(await model.PromoteDueJobsAsync(now), at);
                    break;
                case Expire:
                    (await real.ExpireJobsAsync(now)).OrderBy(i => i.ToString()).ShouldBe((await model.ExpireJobsAsync(now)).OrderBy(i => i.ToString()), at);
                    break;
                case Purge p:
                    JobState[] states = p.OnlySucceeded ? [JobState.Succeeded] : [JobState.Succeeded, JobState.Cancelled, JobState.Expired, JobState.DeadLettered, JobState.Skipped];
                    (await real.PurgeFinishedJobsAsync(now.AddMinutes(-p.AgeMinutes), states)).ShouldBe(await model.PurgeFinishedJobsAsync(now.AddMinutes(-p.AgeMinutes), states), at);
                    break;
                case Tick t:
                    now = now.AddMinutes(t.Minutes);
                    break;
                case Query q:
                    var query = new JobQuery
                    {
                        JobName = q.Name is { } n ? Names[n] : null, Queue = q.Queue is { } qu ? Queues[qu] : null, States = q.States,
                        DueAtOrBefore = q.DueWithin is { } d ? now.AddMinutes(d) : null, OldestFirst = q.OldestFirst, Limit = q.Limit,
                    };
                    (await real.CountJobsAsync(query)).ShouldBe(await model.CountJobsAsync(query), at);
                    (await AllPagesAsync(real, query)).ShouldBe(await AllPagesAsync(model, query), at);
                    break;
            }

            foreach (var id in ids)
            {
                Snapshot(await real.GetJobAsync(id)).ShouldBe(Snapshot(await model.GetJobAsync(id)), $"{at}, job {id}");
                (await real.GetAttemptsAsync(id)).Select(x => (x.Number, x.Outcome, x.NodeId)).ShouldBe((await model.GetAttemptsAsync(id)).Select(x => (x.Number, x.Outcome, x.NodeId)), $"{at}, attempts of {id}");
            }
        }
    }

    /// <summary>
    /// One window per job name, as the engine does: then at most one job matches. With windows that vary between calls, several can match and the
    /// providers return different ones (the contract does not say which).
    /// </summary>
    private static int WindowOf(Enqueue e) => 3 + 5 * e.Name;

    private static async Task<List<JobId>> AllPagesAsync(IJobStorage storage, JobQuery query)
    {
        var all = new List<JobId>();
        for (var page = await storage.QueryJobsAsync(query); ; page = await storage.QueryJobsAsync(query with { Cursor = page.NextCursor }))
        {
            all.AddRange(page.Items.Select(j => j.Id));
            if (page.NextCursor is null)
            {
                return all;
            }
        }
    }

    /// <summary>The fields the contract fixes. NodeId only while running: after a release the in-memory provider clears it, the others keep the last node.</summary>
    private static string Snapshot(JobExecution? j) => j is null ? "(none)" : string.Join(" | ",
        j.State, j.Queue, j.Attempt, j.RetryBudgetStart, j.State == JobState.Running ? j.NodeId : "", j.CancelRequested, j.ErrorCode, j.IdempotencyKey, j.OccurrenceKey, j.ConcurrencyKey,
        j.CreatedAt.UtcDateTime.ToString("O"), j.DueAt.UtcDateTime.ToString("O"), j.ExpiresAt?.UtcDateTime.ToString("O"), j.StartedAt?.UtcDateTime.ToString("O"),
        j.FinishedAt?.UtcDateTime.ToString("O"));
}
