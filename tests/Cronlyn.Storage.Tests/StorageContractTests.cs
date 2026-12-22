using System.Globalization;

namespace Cronlyn.Storage.Tests;

/// <summary>
/// The <see cref="IJobStorage"/> contract (see its XML docs), run against every provider. Each test starts from an empty storage; tests that
/// talk about several nodes use one storage client per node, concurrently.
/// </summary>
public abstract class StorageContractTests
{
    protected static readonly DateTimeOffset T0 = new(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);
    private static readonly string[] Names = ["job", "other", "pdf", "sync"];

    protected abstract Task<StorageHarness> CreateAsync();

    /// <summary>False for single-node providers whose concurrency is not part of the contract (none so far: SQLite serializes writers).</summary>
    protected virtual bool SupportsConcurrentNodes => true;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    internal static NewJob Job(string name = "job", JobState state = JobState.Enqueued, DateTimeOffset? due = null, DateTimeOffset? created = null) => new()
    {
        Id = new JobId(Guid.CreateVersion7(created ?? T0)),
        JobName = name,
        State = state,
        CreatedAt = created ?? T0,
        DueAt = due ?? created ?? T0,
    };

    internal static AcquireRequest Acquire(string node = "node-1", DateTimeOffset? now = null, IReadOnlyList<string>? queues = null,
        IReadOnlyList<string>? roles = null, IReadOnlyDictionary<string, ConcurrencyLimit>? limits = null, IReadOnlyCollection<string>? names = null) => new()
        {
            NodeId = node,
            Now = now ?? T0,
            Queues = queues ?? ["default"],
            JobNames = names ?? Names,
            Roles = roles ?? [],
            Limits = limits ?? new Dictionary<string, ConcurrencyLimit>(),
        };

    private static AttemptCompletion Completion(JobState state, DateTimeOffset? at = null, AttemptOutcome? outcome = null) => new()
    {
        Outcome = outcome ?? (state == JobState.Succeeded ? AttemptOutcome.Succeeded : AttemptOutcome.Failed),
        NewState = state,
        FinishedAt = at ?? T0,
    };

    /// <summary>Inserts a job and drives it to <paramref name="state"/> (through one attempt for final states).</summary>
    private static async Task<JobId> JobInStateAsync(IJobStorage storage, JobState state, DateTimeOffset at, string name = "job")
    {
        var job = Job(name, created: at);
        await storage.EnqueueAsync(job, Ct);
        if (state is JobState.Enqueued)
        {
            return job.Id;
        }

        var lease = await AcquireAsync(storage, job.Id, at);
        if (state is not JobState.Running)
        {
            (await storage.CompleteAttemptAsync(lease, Completion(state, at), Ct)).ShouldBeTrue();
        }

        return job.Id;
    }

    private static async Task<JobLease> AcquireAsync(IJobStorage storage, JobId id, DateTimeOffset at, string node = "node-1")
    {
        var lease = await storage.TryAcquireAsync(Acquire(node, at), Ct);
        lease.ShouldNotBeNull();
        lease.Job.Id.ShouldBe(id);
        return lease;
    }

    // ---------------------------------------------------------------- jobs

    [Fact]
    public async Task Ping_succeeds()
    {
        await using var h = await CreateAsync();
        await h.Storage.PingAsync(Ct);
    }

    [Fact]
    public async Task A_job_round_trips_with_every_field()
    {
        await using var h = await CreateAsync();
        var job = Job() with
        {
            Queue = "critical",
            Payload = """{"orderId":42}""",
            PayloadVersion = 3,
            DueAt = T0.AddMinutes(5),
            State = JobState.Scheduled,
            ExpiresAt = T0.AddHours(1),
            IdempotencyKey = "order-42",
            IdempotencyWindowStart = T0.AddDays(-1),
            OccurrenceKey = "job@2026-12-04T10:00:00Z",
            RecurringJobName = "job",
            ConcurrencyKey = "customer-7",
            RequiredRoles = ["worker", "pdf"],
            Metadata = new Dictionary<string, string> { ["traceparent"] = "00-abc-01" },
        };

        var result = await h.Storage.EnqueueAsync(job, Ct);
        var stored = await h.Storage.GetJobAsync(job.Id, Ct);

        result.ShouldBe(new EnqueueResult(job.Id, true));
        stored.ShouldNotBeNull();
        stored.State.ShouldBe(JobState.Scheduled);
        stored.Queue.ShouldBe("critical");
        stored.Payload.ShouldBe(job.Payload);
        stored.PayloadVersion.ShouldBe(3);
        stored.CreatedAt.ShouldBe(T0);
        stored.DueAt.ShouldBe(T0.AddMinutes(5));
        stored.ExpiresAt.ShouldBe(T0.AddHours(1));
        stored.IdempotencyKey.ShouldBe("order-42");
        stored.OccurrenceKey.ShouldBe(job.OccurrenceKey);
        stored.RecurringJobName.ShouldBe("job");
        stored.ConcurrencyKey.ShouldBe("customer-7");
        stored.RequiredRoles.ShouldBe(["worker", "pdf"]);
        stored.Metadata["traceparent"].ShouldBe("00-abc-01");
        stored.Attempt.ShouldBe(0);
        stored.StartedAt.ShouldBeNull();
        stored.FinishedAt.ShouldBeNull();
        (await h.Storage.GetJobAsync(new JobId(Guid.NewGuid()), Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task An_idempotency_key_deduplicates_within_the_window_and_per_job_name()
    {
        await using var h = await CreateAsync();
        var first = Job() with { IdempotencyKey = "order-981", IdempotencyWindowStart = T0.AddDays(-1) };
        await h.Storage.EnqueueAsync(first, Ct);

        // Same name and key, created within the window: the existing job, whatever its state.
        await h.Storage.RequestCancellationAsync(first.Id, T0, Ct);
        var again = await h.Storage.EnqueueAsync(Job(created: T0.AddHours(23)) with { IdempotencyKey = "order-981", IdempotencyWindowStart = T0.AddHours(-1) }, Ct);
        again.ShouldBe(new EnqueueResult(first.Id, false));

        // Another job name: not deduplicated.
        var other = Job("other") with { IdempotencyKey = "order-981", IdempotencyWindowStart = T0.AddDays(-1) };
        (await h.Storage.EnqueueAsync(other, Ct)).Created.ShouldBeTrue();

        // The first job was created before the window: a new job, which now holds the key.
        var later = Job(created: T0.AddHours(25)) with { IdempotencyKey = "order-981", IdempotencyWindowStart = T0.AddHours(1) };
        (await h.Storage.EnqueueAsync(later, Ct)).ShouldBe(new EnqueueResult(later.Id, true));
        var latest = await h.Storage.EnqueueAsync(Job(created: T0.AddHours(26)) with { IdempotencyKey = "order-981", IdempotencyWindowStart = T0.AddHours(2) }, Ct);
        latest.ShouldBe(new EnqueueResult(later.Id, false));
        (await h.Storage.CountJobsAsync(new JobQuery { JobName = "job" }, Ct)).ShouldBe(2);
    }

    [Fact]
    public async Task A_job_with_both_keys_returns_the_occurrence_match_before_the_idempotency_match()
    {
        await using var h = await CreateAsync();
        var occurrence = Job() with { OccurrenceKey = "job@1", RecurringJobName = "job" };
        var keyed = Job(created: T0.AddSeconds(1)) with { IdempotencyKey = "k", IdempotencyWindowStart = T0.AddDays(-1) };
        await h.Storage.EnqueueAsync(occurrence, Ct);
        await h.Storage.EnqueueAsync(keyed, Ct);

        var both = await h.Storage.EnqueueAsync(Job(created: T0.AddSeconds(2)) with { OccurrenceKey = "job@1", IdempotencyKey = "k", IdempotencyWindowStart = T0.AddDays(-1) }, Ct);
        var newOccurrence = await h.Storage.EnqueueAsync(Job(created: T0.AddSeconds(3)) with { OccurrenceKey = "job@2", IdempotencyKey = "k", IdempotencyWindowStart = T0.AddDays(-1) }, Ct);

        both.ShouldBe(new EnqueueResult(occurrence.Id, false));
        newOccurrence.ShouldBe(new EnqueueResult(keyed.Id, false));
        (await h.Storage.CountJobsAsync(new JobQuery(), Ct)).ShouldBe(2);
    }

    [Fact]
    public async Task The_idempotency_key_is_held_by_the_last_job_inserted_with_it_whatever_the_windows()
    {
        await using var h = await CreateAsync();
        var first = Job() with { IdempotencyKey = "k", IdempotencyWindowStart = T0.AddDays(-1) };
        var second = Job(created: T0.AddMinutes(10)) with { IdempotencyKey = "k", IdempotencyWindowStart = T0.AddMinutes(5) };
        await h.Storage.EnqueueAsync(first, Ct);
        (await h.Storage.EnqueueAsync(second, Ct)).ShouldBe(new EnqueueResult(second.Id, true));

        // A wider window covers both jobs: the holder answers, not the older job.
        var wide = await h.Storage.EnqueueAsync(Job(created: T0.AddMinutes(11)) with { IdempotencyKey = "k", IdempotencyWindowStart = T0.AddHours(-1) }, Ct);
        wide.ShouldBe(new EnqueueResult(second.Id, false));

        // Deleting the holder frees the key: the older job does not take it back.
        await h.Storage.DeleteJobAsync(second.Id, Ct);
        var afterDelete = Job(created: T0.AddMinutes(12)) with { IdempotencyKey = "k", IdempotencyWindowStart = T0.AddHours(-1) };
        (await h.Storage.EnqueueAsync(afterDelete, Ct)).ShouldBe(new EnqueueResult(afterDelete.Id, true));
    }

    [Fact]
    public async Task Debounce_replaces_the_payload_and_due_time_of_a_holder_that_has_not_started()
    {
        await using var h = await CreateAsync();
        var first = Job(state: JobState.Scheduled, due: T0.AddSeconds(30)) with
        {
            Payload = """{"v":1}""",
            IdempotencyKey = "doc-42",
            IdempotencyWindowStart = T0.AddDays(-1),
            Debounce = true,
            ConcurrencyKey = "a",
        };
        await h.Storage.EnqueueAsync(first, Ct);

        var again = Job(state: JobState.Scheduled, created: T0.AddSeconds(10), due: T0.AddSeconds(40)) with
        {
            Payload = """{"v":2}""",
            PayloadVersion = 2,
            ExpiresAt = T0.AddMinutes(5),
            IdempotencyKey = "doc-42",
            IdempotencyWindowStart = T0.AddDays(-1),
            Debounce = true,
            ConcurrencyKey = "b",
        };
        (await h.Storage.EnqueueAsync(again, Ct)).ShouldBe(new EnqueueResult(first.Id, false));

        var stored = await h.Storage.GetJobAsync(first.Id, Ct);
        (stored!.State, stored.Payload, stored.PayloadVersion, stored.DueAt, stored.ExpiresAt, stored.ConcurrencyKey, stored.CreatedAt)
            .ShouldBe((JobState.Scheduled, """{"v":2}""", 2, T0.AddSeconds(40), (DateTimeOffset?)T0.AddMinutes(5), "b", T0));

        // Not yet due: the promoted job is claimed at its new due time only.
        (await h.Storage.TryAcquireAsync(Acquire(now: T0.AddSeconds(39)), Ct)).ShouldBeNull();
        (await h.Storage.TryAcquireAsync(Acquire(now: T0.AddSeconds(40)), Ct))!.Job.Id.ShouldBe(first.Id);
    }

    [Fact]
    public async Task Debounce_inserts_a_new_job_once_the_holder_has_started()
    {
        await using var h = await CreateAsync();
        var first = Job() with { Payload = """{"v":1}""", IdempotencyKey = "doc-42", IdempotencyWindowStart = T0.AddDays(-1), Debounce = true };
        await h.Storage.EnqueueAsync(first, Ct);
        await AcquireAsync(h.Storage, first.Id, T0);

        var second = Job(created: T0.AddSeconds(1)) with { Payload = """{"v":2}""", IdempotencyKey = "doc-42", IdempotencyWindowStart = T0.AddDays(-1), Debounce = true };
        (await h.Storage.EnqueueAsync(second, Ct)).ShouldBe(new EnqueueResult(second.Id, true));

        // The new job holds the key: a plain enqueue with the key now returns it.
        var plain = await h.Storage.EnqueueAsync(Job(created: T0.AddSeconds(2)) with { IdempotencyKey = "doc-42", IdempotencyWindowStart = T0.AddDays(-1) }, Ct);
        plain.ShouldBe(new EnqueueResult(second.Id, false));
        (await h.Storage.GetJobAsync(first.Id, Ct))!.Payload.ShouldBe("""{"v":1}""");
    }

    [Fact]
    public async Task Concurrent_enqueues_with_the_same_idempotency_key_insert_one_job()
    {
        await using var h = await CreateAsync();
        var nodes = Enumerable.Range(0, 8).Select(_ => h.NewNode()).ToList();

        var results = await Task.WhenAll(nodes.Select(n => n.EnqueueAsync(Job() with { IdempotencyKey = "k", IdempotencyWindowStart = T0.AddDays(-1) }, Ct)));

        results.Where(r => r.Created).ShouldHaveSingleItem();
        results.Select(r => r.Id).Distinct().ShouldHaveSingleItem();
        (await h.Storage.CountJobsAsync(new JobQuery(), Ct)).ShouldBe(1);
    }

    [Fact]
    public async Task Concurrent_enqueues_of_one_occurrence_insert_one_job()
    {
        await using var h = await CreateAsync();
        var nodes = Enumerable.Range(0, 8).Select(_ => h.NewNode()).ToList();

        var results = await Task.WhenAll(nodes.Select(n => n.EnqueueAsync(Job() with { OccurrenceKey = "nightly@2026-12-05T01:00:00Z", RecurringJobName = "job" }, Ct)));

        results.Where(r => r.Created).ShouldHaveSingleItem();
        results.Select(r => r.Id).Distinct().ShouldHaveSingleItem();

        // Still deduplicated after the execution finished.
        var lease = await AcquireAsync(h.Storage, results[0].Id, T0);
        await h.Storage.CompleteAttemptAsync(lease, Completion(JobState.Succeeded), Ct);
        (await h.Storage.EnqueueAsync(Job() with { OccurrenceKey = "nightly@2026-12-05T01:00:00Z" }, Ct)).Created.ShouldBeFalse();
    }

    [Fact]
    public async Task An_enqueue_that_loses_the_race_for_its_occurrence_leaves_its_idempotency_key_free()
    {
        await using var h = await CreateAsync();
        var nodes = Enumerable.Range(0, 8).Select(_ => h.NewNode()).ToList();
        for (var round = 0; round < 10; round++)
        {
            var occurrence = $"nightly@2026-12-05T{round:00}:00:00Z";
            await Task.WhenAll(nodes.Select((n, i) =>
                n.EnqueueAsync(Job() with { OccurrenceKey = occurrence, IdempotencyKey = $"{round}-{i}", IdempotencyWindowStart = T0.AddDays(-1) }, Ct)));

            // Every key is free or held by a job that exists: a key left pointing at the job that lost the race would deduplicate to nothing.
            for (var i = 0; i < nodes.Count; i++)
            {
                var again = await h.Storage.EnqueueAsync(Job() with { IdempotencyKey = $"{round}-{i}", IdempotencyWindowStart = T0.AddDays(-1) }, Ct);
                (again.Created || await h.Storage.GetJobAsync(again.Id, Ct) is not null).ShouldBeTrue($"key {round}-{i} holds the missing job {again.Id}");
            }
        }
    }

    [Fact]
    public async Task Concurrent_BufferOne_occurrences_leave_one_waiting_job_while_their_recurring_job_runs()
    {
        await using var h = await CreateAsync();
        var running = Job() with { RecurringJobName = "job", OccurrenceKey = "job@0", Overlap = OverlapPolicy.BufferOne };
        await h.Storage.EnqueueAsync(running, Ct);
        await AcquireAsync(h.Storage, running.Id, T0);
        var nodes = Enumerable.Range(0, 8).Select(_ => h.NewNode()).ToList();

        for (var round = 1; round <= 5; round++)
        {
            await Task.WhenAll(nodes.Select((n, i) =>
                n.EnqueueAsync(Job() with { RecurringJobName = "job", OccurrenceKey = $"job@{round}-{i}", Overlap = OverlapPolicy.BufferOne }, Ct)));
            (await h.Storage.CountJobsAsync(new JobQuery { RecurringJobName = "job", States = [JobState.Enqueued] }, Ct)).ShouldBe(1);
        }
    }

    [Fact]
    public async Task An_overlapping_occurrence_is_inserted_as_skipped_while_its_recurring_job_runs()
    {
        await using var h = await CreateAsync();
        var running = Job() with { RecurringJobName = "job", OccurrenceKey = "job@1" };
        await h.Storage.EnqueueAsync(running, Ct);
        await AcquireAsync(h.Storage, running.Id, T0);

        var overlapping = Job() with { RecurringJobName = "job", OccurrenceKey = "job@2", Overlap = OverlapPolicy.Skip };
        var allowed = Job() with { RecurringJobName = "job", OccurrenceKey = "job@3" };
        await h.Storage.EnqueueAsync(overlapping, Ct);
        await h.Storage.EnqueueAsync(allowed, Ct);

        (await h.Storage.GetJobAsync(overlapping.Id, Ct))!.State.ShouldBe(JobState.Skipped);
        (await h.Storage.GetJobAsync(allowed.Id, Ct))!.State.ShouldBe(JobState.Enqueued);
    }

    [Fact]
    public async Task A_BufferOne_occurrence_waits_once_while_its_recurring_job_runs()
    {
        await using var h = await CreateAsync();
        var running = Job() with { RecurringJobName = "job", OccurrenceKey = "job@1", Overlap = OverlapPolicy.BufferOne };
        await h.Storage.EnqueueAsync(running, Ct);
        await AcquireAsync(h.Storage, running.Id, T0);

        var buffered = Job() with { RecurringJobName = "job", OccurrenceKey = "job@2", Overlap = OverlapPolicy.BufferOne };
        var extra = Job() with { RecurringJobName = "job", OccurrenceKey = "job@3", Overlap = OverlapPolicy.BufferOne };
        var otherRecurringJob = Job() with { RecurringJobName = "job-2", OccurrenceKey = "job-2@1", Overlap = OverlapPolicy.BufferOne };
        foreach (var job in (NewJob[])[buffered, extra, otherRecurringJob])
        {
            await h.Storage.EnqueueAsync(job, Ct);
        }

        (await h.Storage.GetJobAsync(buffered.Id, Ct))!.State.ShouldBe(JobState.Enqueued);
        var skipped = await h.Storage.GetJobAsync(extra.Id, Ct);
        (skipped!.State, skipped.FinishedAt).ShouldBe((JobState.Skipped, (DateTimeOffset?)T0));
        (await h.Storage.GetJobAsync(otherRecurringJob.Id, Ct))!.State.ShouldBe(JobState.Enqueued);
    }

    [Fact]
    public async Task A_CancelPrevious_occurrence_cancels_the_waiting_jobs_counts_them_and_asks_the_running_one_to_stop()
    {
        await using var h = await CreateAsync();
        var running = Job() with { RecurringJobName = "job", OccurrenceKey = "job@1", Overlap = OverlapPolicy.CancelPrevious };
        await h.Storage.EnqueueAsync(running, Ct);
        await AcquireAsync(h.Storage, running.Id, T0);
        var scheduled = Job(state: JobState.Scheduled, due: T0.AddHours(1)) with { RecurringJobName = "job", OccurrenceKey = "job@2" };
        var enqueued = Job() with { RecurringJobName = "job", OccurrenceKey = "job@3" };
        var finished = Job(state: JobState.Skipped) with { RecurringJobName = "job", OccurrenceKey = "job@4" };
        var otherRecurringJob = Job() with { RecurringJobName = "job-2", OccurrenceKey = "job-2@1" };
        foreach (var job in (NewJob[])[scheduled, enqueued, finished, otherRecurringJob])
        {
            await h.Storage.EnqueueAsync(job, Ct);
        }

        var next = Job(created: T0.AddMinutes(5)) with { RecurringJobName = "job", OccurrenceKey = "job@5", Overlap = OverlapPolicy.CancelPrevious };
        (await h.Storage.EnqueueAsync(next, Ct)).ShouldBe(new EnqueueResult(next.Id, true, 2)); // the 2 waiting jobs, for the throughput

        foreach (var id in (JobId[])[scheduled.Id, enqueued.Id])
        {
            var cancelled = await h.Storage.GetJobAsync(id, Ct);
            (cancelled!.State, cancelled.FinishedAt).ShouldBe((JobState.Cancelled, (DateTimeOffset?)T0.AddMinutes(5)));
        }

        var stopping = await h.Storage.GetJobAsync(running.Id, Ct);
        (stopping!.State, stopping.CancelRequested).ShouldBe((JobState.Running, true));
        (await h.Storage.GetJobAsync(finished.Id, Ct))!.State.ShouldBe(JobState.Skipped);
        (await h.Storage.GetJobAsync(otherRecurringJob.Id, Ct))!.State.ShouldBe(JobState.Enqueued);
        var inserted = await h.Storage.GetJobAsync(next.Id, Ct);
        (inserted!.State, inserted.CancelRequested).ShouldBe((JobState.Enqueued, false));
    }

    /// <summary>
    /// Enqueues jobs of one recurring job that all wait: a CancelPrevious insert cancels the waiting ones, so those are run again (as a crashed
    /// run requeued next to the next occurrence would wait).
    /// </summary>
    private static async Task EnqueueWaitingAsync(IJobStorage storage, IReadOnlyList<NewJob> jobs)
    {
        foreach (var job in jobs)
        {
            await storage.EnqueueAsync(job, Ct);
        }

        foreach (var job in jobs)
        {
            if ((await storage.GetJobAsync(job.Id, Ct))!.State == JobState.Cancelled)
            {
                (await storage.ReplayAsync(job.Id, T0, Ct)).ShouldBeTrue();
            }
        }
    }

    [Theory]
    [InlineData(OverlapPolicy.BufferOne)]
    [InlineData(OverlapPolicy.CancelPrevious)]
    public async Task Concurrent_claims_run_one_job_of_a_recurring_job_at_a_time(OverlapPolicy overlap)
    {
        await using var h = await CreateAsync();
        var waiting = Enumerable.Range(1, 2).Select(i => Job(due: T0.AddMilliseconds(i)) with { RecurringJobName = "job", OccurrenceKey = $"job@{i}", Overlap = overlap }).ToList();
        await EnqueueWaitingAsync(h.Storage, waiting);

        var nodes = Enumerable.Range(1, SupportsConcurrentNodes ? 4 : 1).Select(i => (Name: $"node-{i}", Storage: h.NewNode())).ToList();
        var claims = await Task.WhenAll(nodes.Select(async node =>
        {
            var mine = new List<JobLease>();
            while (await node.Storage.TryAcquireAsync(Acquire(node.Name, T0.AddSeconds(1)), Ct) is { } lease)
            {
                mine.Add(lease);
            }

            return mine;
        }));

        var lease = claims.SelectMany(c => c).ShouldHaveSingleItem();
        var other = waiting.Single(j => j.Id != lease.Job.Id).Id;
        (await h.Storage.GetJobAsync(other, Ct))!.State.ShouldBe(JobState.Enqueued);

        // Once it has stopped, the next one runs.
        (await h.Storage.CompleteAttemptAsync(lease, Completion(JobState.Succeeded), Ct)).ShouldBeTrue();
        (await h.Storage.TryAcquireAsync(Acquire(now: T0.AddSeconds(2)), Ct))!.Job.Id.ShouldBe(other);
    }

    [Theory]
    [InlineData(OverlapPolicy.BufferOne)]
    [InlineData(OverlapPolicy.CancelPrevious)]
    public async Task A_batch_claims_one_job_of_a_recurring_job_and_lets_jobs_without_a_policy_run_alongside(OverlapPolicy overlap)
    {
        await using var h = await CreateAsync();
        var waiting = Enumerable.Range(1, 3).Select(i => Job(due: T0.AddMilliseconds(i)) with { RecurringJobName = "job", OccurrenceKey = $"job@{i}", Overlap = overlap }).ToList();
        var trigger = Job(due: T0.AddMilliseconds(4)) with { RecurringJobName = "job" };
        var otherRecurringJob = Job(due: T0.AddMilliseconds(5)) with { RecurringJobName = "job-2", OccurrenceKey = "job-2@1", Overlap = overlap };
        await EnqueueWaitingAsync(h.Storage, waiting);
        await h.Storage.EnqueueAsync(trigger, Ct);
        await h.Storage.EnqueueAsync(otherRecurringJob, Ct);

        var leases = await h.Storage.AcquireBatchAsync(Acquire(now: T0.AddSeconds(1)), 10, Ct);

        leases.Count.ShouldBe(3);
        leases.Select(l => l.Job.Id).ShouldContain(trigger.Id);
        leases.Select(l => l.Job.Id).ShouldContain(otherRecurringJob.Id);
        leases.Count(l => waiting.Any(w => w.Id == l.Job.Id)).ShouldBe(1);
        (await h.Storage.AcquireBatchAsync(Acquire("node-2", T0.AddSeconds(1)), 10, Ct)).ShouldBeEmpty();
    }

    [Fact]
    public async Task Jobs_are_paged_newest_first_with_a_cursor_that_is_stable_under_inserts()
    {
        await using var h = await CreateAsync();
        var ids = new List<JobId>();
        for (var i = 0; i < 25; i++)
        {
            var job = Job(i % 2 == 0 ? "job" : "other", created: T0.AddSeconds(i / 3)); // inserted in creation order, with ties
            ids.Add(job.Id);
            await h.Storage.EnqueueAsync(job, Ct);
        }

        var seen = new List<JobExecution>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var page = await h.Storage.QueryJobsAsync(new JobQuery { Limit = 10, Cursor = cursor }, Ct);
            seen.AddRange(page.Items);
            cursor = page.NextCursor;
            pages++;
            await h.Storage.EnqueueAsync(Job(created: T0.AddHours(1)), Ct); // newer jobs do not shift the next pages
        }
        while (cursor is not null);

        pages.ShouldBe(3);
        seen.Select(j => j.Id.Value).Order().ShouldBe(ids.Select(i => i.Value).Order());
        seen.Select(j => j.CreatedAt).ShouldBe(seen.Select(j => j.CreatedAt).OrderDescending());

        var oldest = await h.Storage.QueryJobsAsync(new JobQuery { OldestFirst = true, Limit = 30 }, Ct);
        oldest.Items.Select(j => j.CreatedAt).ShouldBe(oldest.Items.Select(j => j.CreatedAt).Order());
        oldest.NextCursor.ShouldBeNull();

        var oldestPaged = new List<JobId>();
        cursor = null;
        do
        {
            var page = await h.Storage.QueryJobsAsync(new JobQuery { OldestFirst = true, Limit = 7, Cursor = cursor }, Ct);
            oldestPaged.AddRange(page.Items.Select(j => j.Id));
            cursor = page.NextCursor;
        }
        while (cursor is not null);

        oldestPaged.ShouldBe(oldest.Items.Select(j => j.Id));
    }

    [Fact]
    public async Task Jobs_are_filtered_and_counted()
    {
        await using var h = await CreateAsync();
        await JobInStateAsync(h.Storage, JobState.Succeeded, T0, "other");
        await h.Storage.EnqueueAsync(Job("job") with { Queue = "critical" }, Ct);
        await h.Storage.EnqueueAsync(Job("job", JobState.Scheduled, due: T0.AddHours(1)), Ct);
        await h.Storage.EnqueueAsync(Job("other") with { RecurringJobName = "other" }, Ct);

        (await h.Storage.CountJobsAsync(new JobQuery(), Ct)).ShouldBe(4);
        (await h.Storage.CountJobsAsync(new JobQuery { JobName = "job" }, Ct)).ShouldBe(2);
        (await h.Storage.CountJobsAsync(new JobQuery { States = [JobState.Enqueued, JobState.Scheduled] }, Ct)).ShouldBe(3);
        (await h.Storage.CountJobsAsync(new JobQuery { JobName = "job", States = [JobState.Scheduled] }, Ct)).ShouldBe(1);
        (await h.Storage.CountJobsAsync(new JobQuery { Queue = "critical" }, Ct)).ShouldBe(1);
        (await h.Storage.CountJobsAsync(new JobQuery { RecurringJobName = "other" }, Ct)).ShouldBe(1);
        (await h.Storage.CountJobsAsync(new JobQuery { DueAtOrBefore = T0 }, Ct)).ShouldBe(3);
        var scheduled = await h.Storage.QueryJobsAsync(new JobQuery { States = [JobState.Scheduled] }, Ct);
        scheduled.Items.ShouldHaveSingleItem().DueAt.ShouldBe(T0.AddHours(1));
    }

    [Fact]
    public async Task Jobs_are_filtered_and_counted_by_creation_time_range()
    {
        await using var h = await CreateAsync();
        var ids = new List<JobId>();
        for (var i = 0; i < 4; i++)
        {
            var job = Job("job", created: T0.AddHours(i));
            await h.Storage.EnqueueAsync(job, Ct);
            ids.Add(job.Id);
        }

        var range = new JobQuery { CreatedAtOrAfter = T0.AddHours(1), CreatedBefore = T0.AddHours(3) };
        (await h.Storage.CountJobsAsync(range, Ct)).ShouldBe(2);
        (await h.Storage.QueryJobsAsync(range with { OldestFirst = true }, Ct)).Items.Select(j => j.Id).ShouldBe([ids[1], ids[2]]);
        (await h.Storage.CountJobsAsync(new JobQuery { CreatedAtOrAfter = T0.AddHours(3) }, Ct)).ShouldBe(1);
        (await h.Storage.CountJobsAsync(new JobQuery { CreatedBefore = T0, JobName = "job" }, Ct)).ShouldBe(0);
    }

    [Fact]
    public async Task Deleting_a_job_deletes_its_attempts_logs_and_values()
    {
        await using var h = await CreateAsync();
        var id = await JobInStateAsync(h.Storage, JobState.Running, T0);
        await h.Storage.AppendLogsAsync([new ExecutionLogEntry { JobId = id, Attempt = 1, Timestamp = T0, Message = "hello" }], Ct);
        await h.Storage.SetValueAsync($"job:{id}", "llm-output", "{}", cancellationToken: Ct);

        (await h.Storage.DeleteJobAsync(id, Ct)).ShouldBeTrue();

        (await h.Storage.GetJobAsync(id, Ct)).ShouldBeNull();
        (await h.Storage.GetAttemptsAsync(id, Ct)).ShouldBeEmpty();
        (await h.Storage.GetLogsAsync(id, cancellationToken: Ct)).ShouldBeEmpty();
        (await h.Storage.GetValueAsync($"job:{id}", "llm-output", Ct)).ShouldBeNull();
        (await h.Storage.DeleteJobAsync(id, Ct)).ShouldBeFalse();
        (await h.Storage.TryAcquireAsync(Acquire(), Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task Due_scheduled_jobs_are_promoted_and_waiting_jobs_expire()
    {
        await using var h = await CreateAsync();
        var due = Job(state: JobState.Scheduled, due: T0.AddMinutes(1));
        var later = Job(state: JobState.Scheduled, due: T0.AddMinutes(10));
        var expiring = Job() with { ExpiresAt = T0.AddMinutes(5) };
        var running = Job(due: T0.AddSeconds(-1)) with { ExpiresAt = T0.AddMinutes(5) };
        foreach (var job in new[] { running, due, later, expiring })
        {
            await h.Storage.EnqueueAsync(job, Ct);
        }

        await AcquireAsync(h.Storage, running.Id, T0);

        (await h.Storage.PromoteDueJobsAsync(T0.AddMinutes(2), Ct)).ShouldBe(1);
        (await h.Storage.GetJobAsync(due.Id, Ct))!.State.ShouldBe(JobState.Enqueued);
        (await h.Storage.GetJobAsync(later.Id, Ct))!.State.ShouldBe(JobState.Scheduled);

        (await h.Storage.ExpireJobsAsync(T0.AddMinutes(4), Ct)).ShouldBeEmpty();
        (await h.Storage.ExpireJobsAsync(T0.AddMinutes(5), Ct)).ShouldBe([expiring.Id]);
        var expired = await h.Storage.GetJobAsync(expiring.Id, Ct);
        expired!.State.ShouldBe(JobState.Expired);
        expired.FinishedAt.ShouldBe(T0.AddMinutes(5));
        (await h.Storage.GetJobAsync(running.Id, Ct))!.State.ShouldBe(JobState.Running);
    }

    [Fact]
    public async Task Promoting_and_expiring_take_every_due_job_however_many()
    {
        await using var h = await CreateAsync();
        var scheduled = Enumerable.Range(0, 1100).Select(_ => Job(state: JobState.Scheduled, due: T0.AddMinutes(1))).ToList();
        var expiring = Enumerable.Range(0, 1100).Select(_ => Job(due: T0.AddMinutes(10)) with { State = JobState.Scheduled, ExpiresAt = T0.AddMinutes(5) }).ToList();
        await h.Storage.EnqueueBatchAsync([.. scheduled, .. expiring], Ct);

        (await h.Storage.PromoteDueJobsAsync(T0.AddMinutes(2), Ct)).ShouldBe(1100);
        (await h.Storage.ExpireJobsAsync(T0.AddMinutes(5), Ct)).Select(i => i.Value).Order().ShouldBe(expiring.Select(j => j.Id.Value).Order());
        (await h.Storage.CountJobsAsync(new JobQuery { States = [JobState.Enqueued] }, Ct)).ShouldBe(1100);
    }

    [Fact]
    public async Task EnqueueBatch_stores_every_job_in_order()
    {
        await using var h = await CreateAsync();
        NewJob[] jobs = [Job(), Job("other"), Job("pdf")];

        var results = await h.Storage.EnqueueBatchAsync(jobs, Ct);

        results.ShouldBe([new EnqueueResult(jobs[0].Id, true), new EnqueueResult(jobs[1].Id, true), new EnqueueResult(jobs[2].Id, true)]);
        (await h.Storage.GetJobsAsync([.. jobs.Select(j => j.Id)], Ct)).Select(j => j.JobName).Order().ShouldBe(["job", "other", "pdf"]);
    }

    [Fact]
    public async Task EnqueueBatch_applies_the_idempotency_key_between_jobs_of_the_batch()
    {
        await using var h = await CreateAsync();
        var first = Job() with { IdempotencyKey = "order-42", IdempotencyWindowStart = T0.AddDays(-1) };
        var second = Job() with { IdempotencyKey = "order-42", IdempotencyWindowStart = T0.AddDays(-1) };

        var results = await h.Storage.EnqueueBatchAsync([first, second], Ct);

        results.ShouldBe([new EnqueueResult(first.Id, true), new EnqueueResult(first.Id, false)]);
        (await h.Storage.GetJobAsync(second.Id, Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task EnqueueBatch_stores_nothing_when_one_job_already_exists()
    {
        await using var h = await CreateAsync();
        var existing = Job("sync");
        await h.Storage.EnqueueAsync(existing, Ct);
        NewJob[] jobs = [Job(), existing with { JobName = "pdf" }, Job("other")];

        await Should.ThrowAsync<InvalidOperationException>(() => h.Storage.EnqueueBatchAsync(jobs, Ct));

        (await h.Storage.GetJobAsync(jobs[0].Id, Ct)).ShouldBeNull();
        (await h.Storage.GetJobAsync(jobs[2].Id, Ct)).ShouldBeNull();
        (await h.Storage.GetJobAsync(existing.Id, Ct))!.JobName.ShouldBe("sync");
        (await h.Storage.CountJobsAsync(new JobQuery(), Ct)).ShouldBe(1);
    }

    [Fact]
    public async Task EnqueueBatch_stores_nothing_when_an_id_appears_twice()
    {
        await using var h = await CreateAsync();
        var job = Job();

        await Should.ThrowAsync<InvalidOperationException>(() => h.Storage.EnqueueBatchAsync([Job("other"), job, job with { JobName = "pdf" }], Ct));

        (await h.Storage.CountJobsAsync(new JobQuery(), Ct)).ShouldBe(0);
    }

    // ---------------------------------------------------------------- leasing

    /// <summary>acme's 4 jobs are all due before globex's 2: by due order alone, acme would take the first 4 claims.</summary>
    private static async Task EnqueueTwoTenantsAsync(IJobStorage storage)
    {
        for (var i = 0; i < 4; i++)
        {
            await storage.EnqueueAsync(Job(due: T0.AddSeconds(i), created: T0.AddSeconds(i)) with { Tenant = "acme" }, Ct);
        }

        for (var i = 0; i < 2; i++)
        {
            await storage.EnqueueAsync(Job(due: T0.AddSeconds(10 + i), created: T0.AddSeconds(10 + i)) with { Tenant = "globex" }, Ct);
        }
    }

    [Fact]
    public async Task Claims_go_round_robin_between_the_tenants_of_a_queue()
    {
        await using var h = await CreateAsync();
        await EnqueueTwoTenantsAsync(h.Storage);

        var tenants = new List<string?>();
        while (await h.Storage.TryAcquireAsync(Acquire(now: T0.AddMinutes(1)), Ct) is { } lease)
        {
            tenants.Add(lease.Job.Tenant);
        }

        tenants.ShouldBe(["acme", "globex", "acme", "globex", "acme", "acme"]);
    }

    [Fact]
    public async Task AcquireBatch_goes_round_robin_between_the_tenants_of_a_queue()
    {
        await using var h = await CreateAsync();
        await EnqueueTwoTenantsAsync(h.Storage);

        var leases = await h.Storage.AcquireBatchAsync(Acquire(now: T0.AddMinutes(1)), 10, Ct);

        leases.Select(l => l.Job.Tenant).ShouldBe(["acme", "globex", "acme", "globex", "acme", "acme"]);
        leases.Where(l => l.Job.Tenant == "acme").Select(l => l.Job.DueAt).ShouldBe([T0, T0.AddSeconds(1), T0.AddSeconds(2), T0.AddSeconds(3)]);
    }

    [Fact]
    public async Task Claims_take_the_jobs_of_a_tenant_by_due_time_when_they_were_enqueued_out_of_order()
    {
        await using var h = await CreateAsync();
        await h.Storage.EnqueueAsync(Job(due: T0.AddSeconds(3), created: T0) with { Tenant = "acme" }, Ct);
        await h.Storage.EnqueueAsync(Job(due: T0.AddSeconds(1), created: T0.AddSeconds(1)) with { Tenant = "acme" }, Ct);
        await h.Storage.EnqueueAsync(Job(due: T0.AddSeconds(2), created: T0.AddSeconds(2)) with { Tenant = "globex" }, Ct);

        var claims = new List<(string? Tenant, DateTimeOffset DueAt)>();
        while (await h.Storage.TryAcquireAsync(Acquire(now: T0.AddMinutes(1)), Ct) is { } lease)
        {
            claims.Add((lease.Job.Tenant, lease.Job.DueAt));
        }

        claims.ShouldBe([("acme", T0.AddSeconds(1)), ("globex", T0.AddSeconds(2)), ("acme", T0.AddSeconds(3))]);
    }

    [Fact]
    public async Task Jobs_without_a_tenant_share_one_turn_once_a_queue_has_tenants()
    {
        await using var h = await CreateAsync();
        await h.Storage.EnqueueAsync(Job(due: T0, created: T0), Ct);
        await h.Storage.EnqueueAsync(Job(due: T0.AddSeconds(1), created: T0.AddSeconds(1)), Ct);
        await h.Storage.EnqueueAsync(Job(due: T0.AddSeconds(2), created: T0.AddSeconds(2)) with { Tenant = "acme" }, Ct);
        await h.Storage.EnqueueAsync(Job(due: T0.AddSeconds(3), created: T0.AddSeconds(3)) with { Tenant = "acme" }, Ct);

        var tenants = new List<string?>();
        while (await h.Storage.TryAcquireAsync(Acquire(now: T0.AddMinutes(1)), Ct) is { } lease)
        {
            tenants.Add(lease.Job.Tenant);
        }

        tenants.ShouldBe([null, "acme", null, "acme"]);
    }

    [Fact]
    public async Task Acquire_claims_a_job_and_starts_an_attempt()
    {
        await using var h = await CreateAsync();
        var job = Job();
        await h.Storage.EnqueueAsync(job, Ct);

        var lease = await h.Storage.TryAcquireAsync(Acquire("node-1", T0.AddSeconds(1)), Ct);

        lease.ShouldNotBeNull();
        lease.NodeId.ShouldBe("node-1");
        lease.Attempt.ShouldBe(1);
        lease.Job.State.ShouldBe(JobState.Running);
        lease.Job.StartedAt.ShouldBe(T0.AddSeconds(1));
        var stored = await h.Storage.GetJobAsync(job.Id, Ct);
        (stored!.State, stored.NodeId, stored.Attempt).ShouldBe((JobState.Running, "node-1", 1));
        var attempt = (await h.Storage.GetAttemptsAsync(job.Id, Ct)).ShouldHaveSingleItem();
        (attempt.Number, attempt.NodeId, attempt.StartedAt, attempt.Outcome).ShouldBe((1, "node-1", T0.AddSeconds(1), (AttemptOutcome?)null));
        (await h.Storage.TryAcquireAsync(Acquire("node-2", T0.AddSeconds(1)), Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task Acquire_takes_queues_in_priority_order_then_by_due_time()
    {
        await using var h = await CreateAsync();
        var defaultEarly = Job(due: T0.AddMinutes(-10)) with { Queue = "default" };
        var criticalLate = Job(due: T0.AddMinutes(-1)) with { Queue = "critical" };
        var criticalEarly = Job(due: T0.AddMinutes(-5)) with { Queue = "critical", State = JobState.Scheduled };
        var ignored = Job(due: T0.AddMinutes(-20)) with { Queue = "reports" };
        foreach (var job in new[] { defaultEarly, criticalLate, criticalEarly, ignored })
        {
            await h.Storage.EnqueueAsync(job, Ct);
        }

        var order = new List<JobId>();
        while (await h.Storage.TryAcquireAsync(Acquire(queues: ["critical", "default"]), Ct) is { } lease)
        {
            order.Add(lease.Job.Id);
        }

        order.ShouldBe([criticalEarly.Id, criticalLate.Id, defaultEarly.Id]);
    }

    [Fact]
    public async Task Acquire_skips_future_expired_unknown_and_role_restricted_jobs()
    {
        await using var h = await CreateAsync();
        await h.Storage.EnqueueAsync(Job(state: JobState.Scheduled, due: T0.AddMinutes(1)), Ct);
        await h.Storage.EnqueueAsync(Job() with { ExpiresAt = T0 }, Ct);
        await h.Storage.EnqueueAsync(Job("unknown-to-this-node"), Ct);
        var pdf = Job("pdf") with { RequiredRoles = ["worker"] };
        await h.Storage.EnqueueAsync(pdf, Ct);

        (await h.Storage.TryAcquireAsync(Acquire("web-1", roles: ["web"]), Ct)).ShouldBeNull();
        var lease = await h.Storage.TryAcquireAsync(Acquire("worker-1", roles: ["worker", "web"]), Ct);
        (lease?.Job.Id).ShouldBe(pdf.Id);
        (await h.Storage.TryAcquireAsync(Acquire(now: T0.AddMinutes(1)), Ct)).ShouldNotBeNull();
    }

    [Fact]
    public async Task Concurrent_acquirers_claim_each_job_exactly_once()
    {
        if (!SupportsConcurrentNodes)
        {
            throw SkipException.ForSkip("Single-node provider.");
        }
        await using var h = await CreateAsync();
        var ids = new List<JobId>();
        for (var i = 0; i < 40; i++)
        {
            var job = Job(due: T0.AddMilliseconds(i));
            ids.Add(job.Id);
            await h.Storage.EnqueueAsync(job, Ct);
        }

        var nodes = Enumerable.Range(1, 5).Select(i => (Name: $"node-{i}", Storage: h.NewNode())).ToList();
        var claims = await Task.WhenAll(nodes.Select(async node =>
        {
            var mine = new List<JobId>();
            while (await node.Storage.TryAcquireAsync(Acquire(node.Name, T0.AddSeconds(1)), Ct) is { } lease)
            {
                mine.Add(lease.Job.Id);
            }

            return mine;
        }));

        claims.SelectMany(c => c).Select(i => i.Value).Order().ShouldBe(ids.Select(i => i.Value).Order());
    }

    [Fact]
    public async Task Concurrency_limits_per_job_name_and_per_key_hold_across_concurrent_acquirers()
    {
        if (!SupportsConcurrentNodes)
        {
            throw SkipException.ForSkip("Single-node provider.");
        }
        await using var h = await CreateAsync();
        for (var i = 0; i < 10; i++)
        {
            await h.Storage.EnqueueAsync(Job("pdf"), Ct);
            await h.Storage.EnqueueAsync(Job("sync") with { ConcurrencyKey = i % 2 == 0 ? "customer-42" : "customer-7" }, Ct);
        }

        var limits = new Dictionary<string, ConcurrencyLimit> { ["pdf"] = new(2, null), ["sync"] = new(null, 1) };
        var nodes = Enumerable.Range(1, 8).Select(i => (Name: $"node-{i}", Storage: h.NewNode())).ToList();
        var leases = await Task.WhenAll(nodes.Select(async node =>
        {
            var mine = new List<JobLease>();
            for (var i = 0; i < 3; i++)
            {
                if (await node.Storage.TryAcquireAsync(Acquire(node.Name, limits: limits, names: ["pdf", "sync"]), Ct) is { } lease)
                {
                    mine.Add(lease);
                }
            }

            return mine;
        }));

        // A claim can come back empty while another node's claim of the same limited name is in progress (the EF Core provider skips the
        // name's lock row rather than wait for it), so every try may miss a job that was claimable. A node polls again; so does this test,
        // once the race is over: nothing completed, so any claim over a limit during the race is still counted below.
        var all = leases.SelectMany(l => l).ToList();
        while (await h.Storage.TryAcquireAsync(Acquire(limits: limits, names: ["pdf", "sync"]), Ct) is { } late)
        {
            all.Add(late);
        }

        all.Count(l => l.Job.JobName == "pdf").ShouldBe(2);
        all.Where(l => l.Job.JobName == "sync").Select(l => l.Job.ConcurrencyKey).Order().ShouldBe(["customer-42", "customer-7"]);

        // A finished job frees its slot.
        var pdf = all.First(l => l.Job.JobName == "pdf");
        await h.Storage.CompleteAttemptAsync(pdf, Completion(JobState.Succeeded), Ct);
        var next = await h.Storage.TryAcquireAsync(Acquire(limits: limits, names: ["pdf"]), Ct);
        (next?.Job.JobName).ShouldBe("pdf");
        (await h.Storage.TryAcquireAsync(Acquire(limits: limits, names: ["pdf"]), Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task A_job_is_claimed_by_a_node_with_every_role_it_requires_whatever_the_role_names()
    {
        await using var h = await CreateAsync();
        var both = Job() with { RequiredRoles = ["a", "b"] };
        var comma = Job() with { RequiredRoles = ["x,y"] };
        var quote = Job() with { RequiredRoles = ["q\"r"] };
        foreach (var job in new[] { both, comma, quote })
        {
            await h.Storage.EnqueueAsync(job, Ct);
        }

        (await h.Storage.AcquireBatchAsync(Acquire("n-a", roles: ["a"]), 10, Ct)).ShouldBeEmpty();
        (await h.Storage.AcquireBatchAsync(Acquire("n-x", roles: ["x", "y"]), 10, Ct)).ShouldBeEmpty();
        (await h.Storage.AcquireBatchAsync(Acquire("n-q", roles: ["q", "r"]), 10, Ct)).ShouldBeEmpty();
        (await h.Storage.AcquireBatchAsync(Acquire("n-abc", roles: ["c", "b", "a"]), 10, Ct)).Select(l => l.Job.Id).ShouldBe([both.Id]);
        (await h.Storage.AcquireBatchAsync(Acquire("n-xy", roles: ["x,y"]), 10, Ct)).Select(l => l.Job.Id).ShouldBe([comma.Id]);
        (await h.Storage.AcquireBatchAsync(Acquire("n-qr", roles: ["q\"r"]), 10, Ct)).Select(l => l.Job.Id).ShouldBe([quote.Id]);
    }

    [Fact]
    public async Task A_batch_claims_up_to_its_size_in_claim_order()
    {
        await using var h = await CreateAsync();
        var criticalDue = Job(due: T0.AddMinutes(-5)) with { Queue = "critical", State = JobState.Scheduled };
        var criticalLate = Job(due: T0.AddMinutes(-2)) with { Queue = "critical" };
        var defaults = new[] { -10, -3, -1 }.Select(m => Job(due: T0.AddMinutes(m))).ToList();
        foreach (var job in defaults.Append(criticalLate).Append(criticalDue))
        {
            await h.Storage.EnqueueAsync(job, Ct);
        }

        var first = await h.Storage.AcquireBatchAsync(Acquire("node-1", queues: ["critical", "default"]), 4, Ct);
        var second = await h.Storage.AcquireBatchAsync(Acquire("node-1", queues: ["critical", "default"]), 4, Ct);

        first.Select(l => l.Job.Id).ShouldBe([criticalDue.Id, criticalLate.Id, defaults[0].Id, defaults[1].Id]);
        second.Select(l => l.Job.Id).ShouldBe([defaults[2].Id]);
        first.Concat(second).ShouldAllBe(l => l.Job.State == JobState.Running && l.Job.NodeId == "node-1" && l.Attempt == 1 && l.Job.Attempt == 1);
        foreach (var lease in first.Concat(second))
        {
            (await h.Storage.GetJobAsync(lease.Job.Id, Ct))!.State.ShouldBe(JobState.Running);
            (await h.Storage.GetAttemptsAsync(lease.Job.Id, Ct)).Select(a => (a.Number, a.NodeId)).ShouldBe([(1, "node-1")]);
        }

        (await h.Storage.AcquireBatchAsync(Acquire("node-2", queues: ["critical", "default"]), 4, Ct)).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_batch_checks_concurrency_limits_as_it_adds_each_job()
    {
        await using var h = await CreateAsync();
        for (var i = 0; i < 4; i++)
        {
            await h.Storage.EnqueueAsync(Job("pdf", due: T0.AddSeconds(-10 + i)), Ct);
        }

        var syncA1 = Job("sync", due: T0.AddSeconds(-5)) with { ConcurrencyKey = "a" };
        var syncA2 = Job("sync", due: T0.AddSeconds(-4)) with { ConcurrencyKey = "a" };
        var syncB = Job("sync", due: T0.AddSeconds(-3)) with { ConcurrencyKey = "b" };
        foreach (var job in new[] { syncA1, syncA2, syncB, Job(due: T0.AddSeconds(-2)), Job(due: T0.AddSeconds(-1)) })
        {
            await h.Storage.EnqueueAsync(job, Ct);
        }

        var limits = new Dictionary<string, ConcurrencyLimit> { ["pdf"] = new(2, null), ["sync"] = new(null, 1) };
        var batch = await h.Storage.AcquireBatchAsync(Acquire(limits: limits), 20, Ct);

        batch.Count(l => l.Job.JobName == "pdf").ShouldBe(2);
        batch.Where(l => l.Job.JobName == "sync").Select(l => l.Job.Id).ShouldBe([syncA1.Id, syncB.Id]);
        batch.Count(l => l.Job.JobName == "job").ShouldBe(2);
        (await h.Storage.AcquireBatchAsync(Acquire(limits: limits), 20, Ct)).ShouldBeEmpty();

        // The job held back by its key is claimable once the job holding the key finishes.
        (await h.Storage.CompleteAttemptAsync(batch.Single(l => l.Job.Id == syncA1.Id), Completion(JobState.Succeeded), Ct)).ShouldBeTrue();
        (await h.Storage.AcquireBatchAsync(Acquire(limits: limits), 20, Ct)).Select(l => l.Job.Id).ShouldBe([syncA2.Id]);
    }

    [Fact]
    public async Task Concurrent_batches_claim_each_job_exactly_once()
    {
        if (!SupportsConcurrentNodes)
        {
            throw SkipException.ForSkip("Single-node provider.");
        }
        await using var h = await CreateAsync();
        var ids = new List<Guid>();
        for (var i = 0; i < 120; i++)
        {
            var job = Job(due: T0.AddMilliseconds(i));
            ids.Add(job.Id.Value);
            await h.Storage.EnqueueAsync(job, Ct);
        }

        var nodes = Enumerable.Range(1, 5).Select(i => (Name: $"node-{i}", Storage: h.NewNode())).ToList();
        var claims = await Task.WhenAll(nodes.Select(async node =>
        {
            var mine = new List<Guid>();
            while (await node.Storage.AcquireBatchAsync(Acquire(node.Name, T0.AddSeconds(1)), 7, Ct) is { Count: > 0 } batch)
            {
                batch.Count.ShouldBeLessThanOrEqualTo(7);
                mine.AddRange(batch.Select(l => l.Job.Id.Value));
            }

            return mine;
        }));

        claims.SelectMany(c => c).Order().ShouldBe(ids.Order());
    }

    [Fact]
    public async Task Jobs_are_filtered_by_the_node_that_claimed_them()
    {
        await using var h = await CreateAsync();
        var mine = await JobInStateAsync(h.Storage, JobState.Running, T0);
        await h.Storage.EnqueueAsync(Job(), Ct);
        var other = await h.Storage.TryAcquireAsync(Acquire("node-2"), Ct);

        var page = await h.Storage.QueryJobsAsync(new JobQuery { States = [JobState.Running], NodeId = "node-1" }, Ct);

        page.Items.Select(j => j.Id).ShouldBe([mine]);
        other.ShouldNotBeNull();
        (await h.Storage.CountJobsAsync(new JobQuery { NodeId = "node-2" }, Ct)).ShouldBe(1);
    }

    [Fact]
    public async Task Completing_an_attempt_is_fenced_and_inserts_follow_up_jobs()
    {
        await using var h = await CreateAsync();
        var job = Job();
        await h.Storage.EnqueueAsync(job, Ct);
        var lease = await AcquireAsync(h.Storage, job.Id, T0);
        var followUp = Job("other") with { Payload = "\"continuation\"" };

        (await h.Storage.CompleteAttemptAsync(lease with { NodeId = "node-2" }, Completion(JobState.Succeeded), Ct)).ShouldBeFalse();
        (await h.Storage.CompleteAttemptAsync(lease with { Attempt = 2 }, Completion(JobState.Succeeded), Ct)).ShouldBeFalse();
        (await h.Storage.CompleteAttemptAsync(lease, Completion(JobState.Succeeded, T0.AddSeconds(3)) with
        {
            Result = """{"pages":3}""",
            AttemptMetadata = new Dictionary<string, string> { ["model"] = "gpt" },
            FollowUpJobs = [followUp],
        }, Ct)).ShouldBeTrue();
        (await h.Storage.CompleteAttemptAsync(lease, Completion(JobState.Succeeded), Ct)).ShouldBeFalse();

        var stored = await h.Storage.GetJobAsync(job.Id, Ct);
        (stored!.State, stored.FinishedAt, stored.Result).ShouldBe((JobState.Succeeded, T0.AddSeconds(3), """{"pages":3}"""));
        var attempt = (await h.Storage.GetAttemptsAsync(job.Id, Ct)).ShouldHaveSingleItem();
        (attempt.Outcome, attempt.FinishedAt, attempt.Metadata["model"]).ShouldBe((AttemptOutcome.Succeeded, T0.AddSeconds(3), "gpt"));
        ((await h.Storage.GetJobAsync(followUp.Id, Ct))?.Payload).ShouldBe("\"continuation\"");
    }

    [Fact]
    public async Task A_failed_attempt_is_retried_at_its_next_due_time_with_the_next_attempt_number()
    {
        await using var h = await CreateAsync();
        var job = Job();
        await h.Storage.EnqueueAsync(job, Ct);
        var lease = await AcquireAsync(h.Storage, job.Id, T0);

        await h.Storage.CompleteAttemptAsync(lease, Completion(JobState.Scheduled) with
        {
            NextDueAt = T0.AddSeconds(2),
            ExceptionType = "System.Net.Http.HttpRequestException",
            ExceptionMessage = "503",
            ExceptionDetails = "at Sync()",
            ErrorCode = "CRN-X",
        }, Ct);

        var failed = (await h.Storage.GetAttemptsAsync(job.Id, Ct)).ShouldHaveSingleItem();
        (failed.Outcome!.Value, failed.CountsTowardRetries, failed.ExceptionType, failed.ExceptionMessage, failed.ExceptionDetails, failed.ErrorCode).ShouldBe((AttemptOutcome.Failed, true, "System.Net.Http.HttpRequestException", "503", "at Sync()", "CRN-X"));
        var stored = await h.Storage.GetJobAsync(job.Id, Ct);
        (stored!.State, stored.DueAt, stored.FinishedAt, stored.ErrorCode).ShouldBe((JobState.Scheduled, T0.AddSeconds(2), (DateTimeOffset?)null, "CRN-X"));
        (await h.Storage.TryAcquireAsync(Acquire(now: T0.AddSeconds(1)), Ct)).ShouldBeNull();
        var retry = await h.Storage.TryAcquireAsync(Acquire(now: T0.AddSeconds(2)), Ct);
        (retry?.Attempt).ShouldBe(2);
        (await h.Storage.GetAttemptsAsync(job.Id, Ct)).Select(a => a.Number).ShouldBe([1, 2]);
    }

    [Fact]
    public async Task Cancellation_depends_on_the_state()
    {
        await using var h = await CreateAsync();
        var waiting = Job(state: JobState.Scheduled, due: T0.AddMinutes(1));
        await h.Storage.EnqueueAsync(waiting, Ct);
        var running = await JobInStateAsync(h.Storage, JobState.Running, T0);
        var finished = await JobInStateAsync(h.Storage, JobState.Succeeded, T0);

        (await h.Storage.RequestCancellationAsync(waiting.Id, T0, Ct)).ShouldBe(CancelResult.Cancelled);
        (await h.Storage.RequestCancellationAsync(running, T0, Ct)).ShouldBe(CancelResult.Requested);
        (await h.Storage.RequestCancellationAsync(finished, T0, Ct)).ShouldBe(CancelResult.AlreadyFinished);
        (await h.Storage.RequestCancellationAsync(new JobId(Guid.NewGuid()), T0, Ct)).ShouldBe(CancelResult.NotFound);

        var cancelled = await h.Storage.GetJobAsync(waiting.Id, Ct);
        (cancelled!.State, cancelled.FinishedAt).ShouldBe((JobState.Cancelled, T0));
        (await h.Storage.TryAcquireAsync(Acquire(now: T0.AddMinutes(2)), Ct)).ShouldBeNull();
        (await h.Storage.GetJobAsync(running, Ct))!.CancelRequested.ShouldBeTrue();
        (await h.Storage.HeartbeatAsync(new NodeInfo { NodeId = "node-1" }, T0, Ct)).ShouldBe([running]);
    }

    [Fact]
    public async Task A_dead_lettered_job_is_replayed_with_a_fresh_retry_budget()
    {
        await using var h = await CreateAsync();
        var id = await JobInStateAsync(h.Storage, JobState.Running, T0);
        var lease = (await h.Storage.GetJobAsync(id, Ct))!;
        await h.Storage.CompleteAttemptAsync(new JobLease(lease, "node-1", 1), Completion(JobState.DeadLettered) with { ErrorCode = "CRN-PAYLOAD-NO-MIGRATION" }, Ct);
        var other = await JobInStateAsync(h.Storage, JobState.Succeeded, T0);

        (await h.Storage.ReplayAsync(id, T0.AddHours(1), Ct)).ShouldBeTrue();
        (await h.Storage.ReplayAsync(id, T0.AddHours(1), Ct)).ShouldBeFalse();
        (await h.Storage.ReplayAsync(other, T0.AddHours(1), Ct)).ShouldBeFalse();

        var replayed = await h.Storage.GetJobAsync(id, Ct);
        (replayed!.State, replayed.DueAt, replayed.Attempt, replayed.RetryBudgetStart, replayed.ErrorCode, replayed.FinishedAt).ShouldBe((JobState.Enqueued, T0.AddHours(1), 1, 1, (string?)null, (DateTimeOffset?)null));
        ((await h.Storage.TryAcquireAsync(Acquire(now: T0.AddHours(1)), Ct))?.Attempt).ShouldBe(2);
    }

    [Fact]
    public async Task A_cancelled_expired_or_skipped_job_is_replayed_without_a_time_to_live()
    {
        await using var h = await CreateAsync();
        var cancelled = await JobInStateAsync(h.Storage, JobState.Enqueued, T0);
        (await h.Storage.RequestCancellationAsync(cancelled, T0, Ct)).ShouldBe(CancelResult.Cancelled);
        var expiring = Job() with { ExpiresAt = T0.AddMinutes(1) };
        await h.Storage.EnqueueAsync(expiring, Ct);
        (await h.Storage.ExpireJobsAsync(T0.AddMinutes(1), Ct)).ShouldBe([expiring.Id]);
        var skipped = await JobInStateAsync(h.Storage, JobState.Skipped, T0);
        var running = await JobInStateAsync(h.Storage, JobState.Running, T0);

        foreach (var id in (JobId[])[cancelled, expiring.Id, skipped])
        {
            (await h.Storage.ReplayAsync(id, T0.AddHours(1), Ct)).ShouldBeTrue();
            var replayed = await h.Storage.GetJobAsync(id, Ct);
            (replayed!.State, replayed.DueAt, replayed.ExpiresAt, replayed.FinishedAt).ShouldBe((JobState.Enqueued, T0.AddHours(1), (DateTimeOffset?)null, (DateTimeOffset?)null));
        }

        (await h.Storage.ReplayAsync(running, T0.AddHours(1), Ct)).ShouldBeFalse();
        (await h.Storage.ExpireJobsAsync(T0.AddDays(1), Ct)).ShouldBeEmpty();
    }

    // ---------------------------------------------------------------- changes

    /// <summary>The changes since <paramref name="since"/>; skips the test on a provider that does not read them yet.</summary>
    private static async Task<IReadOnlyList<JobEvent>> ChangesAsync(IJobStorage storage, DateTimeOffset since, int limit = 1000)
    {
        try
        {
            return await storage.ReadChangesAsync(since, limit, Ct);
        }
        catch (NotSupportedException)
        {
            throw SkipException.ForSkip("This provider does not read job changes yet.");
        }
    }

    [Fact]
    public async Task ReadChanges_yields_started_then_succeeded_with_the_job_fields()
    {
        await using var h = await CreateAsync();
        var job = Job() with { Queue = "imports", Tenant = "acme", Tags = new Dictionary<string, string>(StringComparer.Ordinal) { ["order"] = "981" } };
        await h.Storage.EnqueueAsync(job, Ct);
        var lease = await h.Storage.TryAcquireAsync(Acquire(now: T0.AddSeconds(1), queues: ["imports"]), Ct);
        (await h.Storage.CompleteAttemptAsync(lease!, Completion(JobState.Succeeded, T0.AddSeconds(3)), Ct)).ShouldBeTrue();

        var changes = await ChangesAsync(h.Storage, T0);

        changes.Select(c => (c.Kind, c.Attempt, c.At, c.Outcome)).ShouldBe(
            [(JobEventKind.Started, 1, T0.AddSeconds(1), null), (JobEventKind.Succeeded, 1, T0.AddSeconds(3), AttemptOutcome.Succeeded)]);
        foreach (var change in changes)
        {
            (change.JobId, change.JobName, change.Queue, change.Tenant).ShouldBe((job.Id, "job", "imports", "acme"));
            change.Tags.ShouldBe(new Dictionary<string, string>(StringComparer.Ordinal) { ["order"] = "981" });
        }
    }

    [Fact]
    public async Task ReadChanges_yields_a_retry_with_its_next_attempt_then_the_dead_letter()
    {
        await using var h = await CreateAsync();
        var job = Job();
        await h.Storage.EnqueueAsync(job, Ct);
        var first = await AcquireAsync(h.Storage, job.Id, T0);
        (await h.Storage.CompleteAttemptAsync(first, Completion(JobState.Scheduled, T0) with { NextDueAt = T0.AddSeconds(10), ExceptionType = "System.TimeoutException", ExceptionMessage = "late" }, Ct)).ShouldBeTrue();

        var retry = (await ChangesAsync(h.Storage, T0)).Single(c => c.Kind != JobEventKind.Started);
        (retry.Kind, retry.Attempt, retry.NextAttemptAt, retry.Outcome, retry.ExceptionType, retry.ExceptionMessage)
            .ShouldBe((JobEventKind.RetryScheduled, 1, (DateTimeOffset?)T0.AddSeconds(10), (AttemptOutcome?)AttemptOutcome.Failed, "System.TimeoutException", "late"));

        var second = await AcquireAsync(h.Storage, job.Id, T0.AddSeconds(10));
        (await h.Storage.CompleteAttemptAsync(second, Completion(JobState.DeadLettered, T0.AddSeconds(10)) with { ExceptionType = "System.TimeoutException" }, Ct)).ShouldBeTrue();

        (await ChangesAsync(h.Storage, T0)).Select(c => (c.Kind, c.Attempt)).ShouldBe(
            [(JobEventKind.Started, 1), (JobEventKind.RetryScheduled, 1), (JobEventKind.Started, 2), (JobEventKind.DeadLettered, 2)]);
    }

    [Fact]
    public async Task ReadChanges_keep_the_end_of_a_failed_attempt_after_a_replay()
    {
        // The end of a failed attempt is the one decided when it ended, whatever the job's state says once it is replayed.
        await using var h = await CreateAsync();
        var job = Job();
        await h.Storage.EnqueueAsync(job, Ct);
        var first = await AcquireAsync(h.Storage, job.Id, T0);
        (await h.Storage.CompleteAttemptAsync(first, Completion(JobState.Scheduled, T0.AddSeconds(1)) with { NextDueAt = T0.AddSeconds(10) }, Ct)).ShouldBeTrue();
        var second = await AcquireAsync(h.Storage, job.Id, T0.AddSeconds(10));
        (await h.Storage.CompleteAttemptAsync(second, Completion(JobState.DeadLettered, T0.AddSeconds(11)), Ct)).ShouldBeTrue();
        (await h.Storage.ReplayAsync(job.Id, T0.AddSeconds(20), Ct)).ShouldBeTrue();

        (await ChangesAsync(h.Storage, T0)).Select(c => (c.Kind, c.Attempt, c.At, c.NextAttemptAt)).ShouldBe(
        [
            (JobEventKind.Started, 1, T0, null), (JobEventKind.RetryScheduled, 1, T0.AddSeconds(1), T0.AddSeconds(10)),
            (JobEventKind.Started, 2, T0.AddSeconds(10), null), (JobEventKind.DeadLettered, 2, T0.AddSeconds(11), null),
        ]);
    }

    [Fact]
    public async Task ReadChanges_yields_a_job_cancelled_before_it_starts_with_attempt_0()
    {
        await using var h = await CreateAsync();
        var job = Job(state: JobState.Scheduled, due: T0.AddHours(1));
        await h.Storage.EnqueueAsync(job, Ct);
        (await h.Storage.RequestCancellationAsync(job.Id, T0.AddSeconds(2), Ct)).ShouldBe(CancelResult.Cancelled);

        (await ChangesAsync(h.Storage, T0)).Select(c => (c.Kind, c.Attempt, c.At, c.JobId)).ShouldBe([(JobEventKind.Cancelled, 0, T0.AddSeconds(2), job.Id)]);
    }

    [Fact]
    public async Task ReadChanges_yields_an_expired_job()
    {
        await using var h = await CreateAsync();
        var job = Job() with { ExpiresAt = T0.AddSeconds(30) };
        await h.Storage.EnqueueAsync(job, Ct);
        (await h.Storage.ExpireJobsAsync(T0.AddSeconds(31), Ct)).ShouldBe([job.Id]);

        (await ChangesAsync(h.Storage, T0)).Select(c => (c.Kind, c.Attempt, c.At)).ShouldBe([(JobEventKind.Expired, 0, T0.AddSeconds(31))]);
    }

    [Fact]
    public async Task ReadChanges_are_ordered_by_time_job_attempt_and_kind_capped_by_the_limit_and_start_at_since()
    {
        await using var h = await CreateAsync();
        var a = await JobInStateAsync(h.Storage, JobState.Succeeded, T0, "job");
        var b = await JobInStateAsync(h.Storage, JobState.Succeeded, T0, "other");
        var late = await JobInStateAsync(h.Storage, JobState.Succeeded, T0.AddSeconds(5), "sync");
        var (first, second) = a.Value.CompareTo(b.Value) < 0 ? (a, b) : (b, a);

        (await ChangesAsync(h.Storage, T0)).Select(c => (c.JobId, c.Kind)).ShouldBe(
        [
            (first, JobEventKind.Started), (first, JobEventKind.Succeeded), (second, JobEventKind.Started), (second, JobEventKind.Succeeded),
            (late, JobEventKind.Started), (late, JobEventKind.Succeeded),
        ]);
        (await ChangesAsync(h.Storage, T0, limit: 3)).Select(c => (c.JobId, c.Kind)).ShouldBe(
            [(first, JobEventKind.Started), (first, JobEventKind.Succeeded), (second, JobEventKind.Started)]);
        (await ChangesAsync(h.Storage, T0.AddSeconds(1))).Select(c => (c.JobId, c.Kind)).ShouldBe([(late, JobEventKind.Started), (late, JobEventKind.Succeeded)]);
    }

    [Fact]
    public async Task ReadChanges_fill_the_page_past_attempt_ends_that_are_no_change()
    {
        // Three attempts start before `since`; two are released after it (no change), then the third fails into a retry, then the first
        // released job starts again. The page holds the first changes after `since`, however many attempt ends before them were no change.
        await using var h = await CreateAsync();
        var leases = new List<JobLease>();
        foreach (var name in (string[])["job", "other", "pdf"])
        {
            var job = Job(name);
            await h.Storage.EnqueueAsync(job, Ct);
            leases.Add(await AcquireAsync(h.Storage, job.Id, T0));
        }

        (await h.Storage.CompleteAttemptAsync(leases[0], Completion(JobState.Enqueued, T0.AddSeconds(2), AttemptOutcome.Released), Ct)).ShouldBeTrue();
        (await h.Storage.CompleteAttemptAsync(leases[1], Completion(JobState.Enqueued, T0.AddSeconds(3), AttemptOutcome.Released), Ct)).ShouldBeTrue();
        (await h.Storage.CompleteAttemptAsync(leases[2], Completion(JobState.Scheduled, T0.AddSeconds(4)) with { NextDueAt = T0.AddMinutes(1) }, Ct)).ShouldBeTrue();
        var again = await h.Storage.TryAcquireAsync(Acquire(now: T0.AddSeconds(5), names: ["job"]), Ct);
        (again!.Job.Id, again.Attempt).ShouldBe((leases[0].Job.Id, 2));

        (await ChangesAsync(h.Storage, T0.AddSeconds(1), limit: 1)).Select(c => (c.JobId, c.Kind, c.At)).ShouldBe(
            [(leases[2].Job.Id, JobEventKind.RetryScheduled, T0.AddSeconds(4))]);
        (await ChangesAsync(h.Storage, T0.AddSeconds(1), limit: 2)).Select(c => (c.JobId, c.Kind, c.At)).ShouldBe(
            [(leases[2].Job.Id, JobEventKind.RetryScheduled, T0.AddSeconds(4)), (leases[0].Job.Id, JobEventKind.Started, T0.AddSeconds(5))]);
    }

    [Fact]
    public void A_change_cursor_round_trips_and_refuses_anything_else()
    {
        var cursor = new JobChangeCursor(1764925205000, JobId.Parse("0193a4c27e1b7d3a9a514c2f0e6b8d11", CultureInfo.InvariantCulture), 1, JobEventKind.Started);

        cursor.Format().ShouldBe("1764925205000.0193a4c27e1b7d3a9a514c2f0e6b8d11.1.Started");
        JobChangeCursor.TryParse(cursor.Format(), out var parsed).ShouldBeTrue();
        parsed.ShouldBe(cursor);
        foreach (var text in (string?[])[null, "", "not-a-cursor", "1764925205000.0193a4c27e1b7d3a9a514c2f0e6b8d11.1.0", "1764925205000.0193a4c2-7e1b-7d3a-9a51-4c2f0e6b8d11.1.Started", "-1.0193a4c27e1b7d3a9a514c2f0e6b8d11.1.Started", "1764925205000.0193a4c27e1b7d3a9a514c2f0e6b8d11.1.Started.x"])
        {
            JobChangeCursor.TryParse(text, out _).ShouldBeFalse(text);
        }
    }

    // ---------------------------------------------------------------- nodes

    [Fact]
    public async Task A_silent_node_is_marked_dead_once_and_its_jobs_are_released()
    {
        await using var h = await CreateAsync();
        await h.Storage.HeartbeatAsync(new NodeInfo { NodeId = "api-2", Roles = ["web"], StartedAt = T0 }, T0, Ct);
        await h.Storage.HeartbeatAsync(new NodeInfo { NodeId = "api-1" }, T0.AddSeconds(50), Ct);
        var job = Job("job");
        await h.Storage.EnqueueAsync(job, Ct);
        var lease = await AcquireAsync(h.Storage, job.Id, T0, "api-2");

        var callers = Enumerable.Range(0, SupportsConcurrentNodes ? 4 : 1).Select(_ => h.NewNode()).ToList();
        var released = await Task.WhenAll(callers.Select(c => c.MarkDeadNodesAsync(new Dictionary<string, DateTimeOffset> { ["api-2"] = T0 }, T0.AddSeconds(60), Ct)));

        released.SelectMany(r => r).ShouldBe([job.Id]);
        var nodes = (await h.Storage.GetNodesAsync(Ct)).ToDictionary(n => n.NodeId);
        (nodes["api-2"].Status, nodes["api-1"].Status).ShouldBe((NodeStatus.Dead, NodeStatus.Active));
        nodes["api-2"].Roles.ShouldBe(["web"]);
        (nodes["api-2"].StartedAt, nodes["api-2"].LastHeartbeatAt).ShouldBe((T0, T0));
        var stored = await h.Storage.GetJobAsync(job.Id, Ct);
        (stored!.State, stored.DueAt).ShouldBe((JobState.Enqueued, T0.AddSeconds(60)));
        var attempt = (await h.Storage.GetAttemptsAsync(job.Id, Ct)).ShouldHaveSingleItem();
        (attempt.Outcome!.Value, attempt.CountsTowardRetries).ShouldBe((AttemptOutcome.Released, false));

        // The dead node's late completion is fenced out; it comes back active without its job.
        (await h.Storage.CompleteAttemptAsync(lease, Completion(JobState.Succeeded), Ct)).ShouldBeFalse();
        await h.Storage.RequestCancellationAsync(job.Id, T0.AddSeconds(61), Ct);
        (await h.Storage.HeartbeatAsync(new NodeInfo { NodeId = "api-2" }, T0.AddSeconds(61), Ct)).ShouldBeEmpty();
        (await h.Storage.GetNodesAsync(Ct)).Single(n => n.NodeId == "api-2").Status.ShouldBe(NodeStatus.Active);
    }

    [Fact]
    public async Task A_node_that_sent_another_heartbeat_since_it_was_judged_is_left_alone_whatever_its_clock_says()
    {
        await using var h = await CreateAsync();
        var set = T0.AddTicks(1234567); // to the tick: the heartbeat read must equal the one written
        await h.Storage.HeartbeatAsync(new NodeInfo { NodeId = "api-2" }, set, Ct);
        await h.Storage.HeartbeatAsync(new NodeInfo { NodeId = "worker-1" }, T0, Ct);
        await h.Storage.StopNodeAsync("worker-1", T0, Ct);
        var job = Job();
        await h.Storage.EnqueueAsync(job, Ct);
        await AcquireAsync(h.Storage, job.Id, T0, "api-2");

        var judged = await h.Storage.GetHeartbeatsAsync(Ct);
        judged.ShouldBe(new Dictionary<string, DateTimeOffset> { ["api-2"] = set }); // active nodes only
        await h.Storage.HeartbeatAsync(new NodeInfo { NodeId = "api-2" }, T0.AddMinutes(-5), Ct); // its clock was set back meanwhile

        (await h.NewNode().MarkDeadNodesAsync(judged, T0.AddMinutes(5), Ct)).ShouldBeEmpty();
        (await h.Storage.GetNodesAsync(Ct)).Single(n => n.NodeId == "api-2").Status.ShouldBe(NodeStatus.Active);
        (await h.Storage.GetJobAsync(job.Id, Ct))!.State.ShouldBe(JobState.Running);

        (await h.NewNode().MarkDeadNodesAsync(await h.Storage.GetHeartbeatsAsync(Ct), T0.AddMinutes(5), Ct)).ShouldBe([job.Id]);
        (await h.Storage.GetHeartbeatsAsync(Ct)).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_job_keeps_the_node_of_its_last_attempt_after_a_retry_or_a_release()
    {
        await using var h = await CreateAsync();
        await h.Storage.HeartbeatAsync(new NodeInfo { NodeId = "api-2" }, T0, Ct);
        var retried = Job();
        var released = Job("other", created: T0.AddSeconds(1));
        await h.Storage.EnqueueAsync(retried, Ct);
        await h.Storage.EnqueueAsync(released, Ct);
        var lease = await h.Storage.TryAcquireAsync(Acquire("api-1", T0.AddSeconds(1), names: ["job"]), Ct);
        await h.Storage.TryAcquireAsync(Acquire("api-2", T0.AddSeconds(1), names: ["other"]), Ct);

        (await h.Storage.CompleteAttemptAsync(lease!, Completion(JobState.Scheduled, T0.AddSeconds(2)) with { NextDueAt = T0.AddMinutes(1) }, Ct)).ShouldBeTrue();
        await h.Storage.MarkDeadNodesAsync(new Dictionary<string, DateTimeOffset> { ["api-2"] = T0 }, T0.AddSeconds(61), Ct);

        (await h.Storage.GetJobAsync(retried.Id, Ct))!.NodeId.ShouldBe("api-1");
        var stored = await h.Storage.GetJobAsync(released.Id, Ct);
        (stored!.State, stored.NodeId).ShouldBe((JobState.Enqueued, "api-2"));
    }

    [Fact]
    public async Task A_released_job_is_picked_up_by_another_node()
    {
        await using var h = await CreateAsync();
        await h.Storage.HeartbeatAsync(new NodeInfo { NodeId = "api-2" }, T0, Ct);
        var job = Job();
        await h.Storage.EnqueueAsync(job, Ct);
        await AcquireAsync(h.Storage, job.Id, T0, "api-2");
        await h.Storage.MarkDeadNodesAsync(new Dictionary<string, DateTimeOffset> { ["api-2"] = T0 }, T0.AddSeconds(61), Ct);

        var lease = await h.NewNode().TryAcquireAsync(Acquire("api-1", T0.AddSeconds(61)), Ct);

        (lease!.Job.Id, lease.Attempt, lease.Job.NodeId).ShouldBe((job.Id, 2, "api-1"));
    }

    [Fact]
    public async Task A_stopped_node_is_listed_as_stopped()
    {
        await using var h = await CreateAsync();
        await h.Storage.HeartbeatAsync(new NodeInfo { NodeId = "worker-1", Roles = ["worker"], StartedAt = T0 }, T0, Ct);
        await h.Storage.StopNodeAsync("worker-1", T0.AddSeconds(5), Ct);

        var node = (await h.Storage.GetNodesAsync(Ct)).ShouldHaveSingleItem();
        (node.NodeId, node.Status, node.StartedAt).ShouldBe(("worker-1", NodeStatus.Stopped, T0));
        (await h.Storage.MarkDeadNodesAsync(new Dictionary<string, DateTimeOffset> { ["worker-1"] = T0 }, T0.AddHours(1), Ct)).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_node_keeps_the_queues_it_claims()
    {
        await using var h = await CreateAsync();
        await h.Storage.HeartbeatAsync(new NodeInfo { NodeId = "api-1", StartedAt = T0 }, T0, Ct);
        await h.Storage.HeartbeatAsync(new NodeInfo { NodeId = "worker-1", Queues = ["bulk", "default"], StartedAt = T0 }, T0, Ct);

        var nodes = (await h.Storage.GetNodesAsync(Ct)).OrderBy(n => n.NodeId, StringComparer.Ordinal).ToList();
        nodes.Select(n => n.Queues).ShouldBe([null, ["bulk", "default"]]);
    }

    [Fact]
    public async Task Only_a_job_that_has_not_started_is_updated()
    {
        await using var h = await CreateAsync();
        var scheduled = Job(state: JobState.Scheduled, due: T0.AddHours(1)) with { Payload = """{"v":1}""" };
        await h.Storage.EnqueueAsync(scheduled, Ct);
        var running = await JobInStateAsync(h.Storage, JobState.Running, T0);

        (await h.Storage.UpdatePendingJobAsync(scheduled.Id, T0.AddHours(2), """{"v":2}""", 3, T0, Ct)).ShouldBeTrue();
        var moved = await h.Storage.GetJobAsync(scheduled.Id, Ct);
        (moved!.State, moved.DueAt, moved.Payload, moved.PayloadVersion).ShouldBe((JobState.Scheduled, T0.AddHours(2), """{"v":2}""", 3));

        // A due time in the past makes it due now; no payload leaves the payload as it is.
        (await h.Storage.UpdatePendingJobAsync(scheduled.Id, T0.AddHours(-1), null, 1, T0, Ct)).ShouldBeTrue();
        var due = await h.Storage.GetJobAsync(scheduled.Id, Ct);
        (due!.State, due.DueAt, due.Payload, due.PayloadVersion).ShouldBe((JobState.Enqueued, T0, """{"v":2}""", 3));
        (await h.Storage.TryAcquireAsync(Acquire(now: T0), Ct))!.Job.Id.ShouldBe(scheduled.Id);

        (await h.Storage.UpdatePendingJobAsync(running, T0.AddHours(2), null, 1, T0, Ct)).ShouldBeFalse();
        (await h.Storage.UpdatePendingJobAsync(new JobId(Guid.CreateVersion7()), T0.AddHours(2), null, 1, T0, Ct)).ShouldBeFalse();
    }

    // ---------------------------------------------------------------- recurring jobs

    private static RecurringJob Recurring(string name, string jobName = "job", DateTimeOffset? next = null, bool paused = false) => new()
    {
        Name = name,
        JobName = jobName,
        Schedule = new RecurringSchedule { Cron = "0 1 * * *", TimeZone = "Europe/Brussels" },
        Source = RecurringJobSource.Runtime,
        CreatedAt = T0,
        UpdatedAt = T0,
        NextDueAt = next,
        IsPaused = paused,
    };

    private static async Task InsertAsync(IJobStorage storage, params RecurringJob[] jobs)
    {
        foreach (var job in jobs)
        {
            (await storage.SaveRecurringJobAsync(new RecurringJobWrite { Job = job, ExpectedRevision = 0 }, Ct)).ShouldBeTrue();
        }
    }

    /// <summary>Claims an occurrence of a recurring job inserted at revision 1 with no last occurrence: sets its pending marker.</summary>
    private static Task<bool> ClaimAsync(IJobStorage storage, string name, DateTimeOffset occurrence, DateTimeOffset since) =>
        storage.TryAdvanceRecurringJobAsync(new RecurringJobAdvance
        {
            Name = name,
            ExpectedRevision = 1,
            LastOccurrence = occurrence,
            NextDueAt = occurrence.AddDays(1),
            PendingOccurrence = occurrence,
            PendingSince = since,
            OccurrencesAdded = 1,
        }, Ct);

    [Fact]
    public async Task A_recurring_job_is_inserted_once_then_replaced_only_at_the_revision_and_last_occurrence_read()
    {
        await using var h = await CreateAsync();
        var job = Recurring("nightly", next: T0.AddHours(15)) with
        {
            Schedule = new RecurringSchedule { Interval = TimeSpan.FromHours(2), StartAt = T0, EndAt = T0.AddDays(30), MaxOccurrences = 10, SkipOn = "holidays" },
            Payload = """{"customer":42}""",
            Source = RecurringJobSource.Code,
            SeedFingerprint = "abc",
            IsPaused = true,
            PauseReason = "maintenance",
            PausedBy = "alice",
            PausedAt = T0.AddMinutes(1),
            LastOccurrence = T0.AddMinutes(-5),
            OccurrenceCount = 3,
            UpdatedBy = "bob",
        };

        await InsertAsync(h.Storage, job);
        (await h.Storage.SaveRecurringJobAsync(new RecurringJobWrite { Job = job with { Payload = null }, ExpectedRevision = 0 }, Ct)).ShouldBeFalse();
        (await h.Storage.GetRecurringJobAsync("nightly", Ct)).ShouldBe(job with { Revision = 1 });
        (await h.Storage.GetRecurringJobAsync("missing", Ct)).ShouldBeNull();

        // The marker of a claimed occurrence survives a replace.
        (await h.Storage.TryAdvanceRecurringJobAsync(new RecurringJobAdvance
        {
            Name = "nightly", ExpectedRevision = 1, ExpectedLastOccurrence = T0.AddMinutes(-5), LastOccurrence = T0, NextDueAt = T0.AddHours(2),
            PendingOccurrence = T0, PendingSince = T0.AddSeconds(1),
        }, Ct)).ShouldBeTrue();

        var replaced = Recurring("nightly", jobName: "other", next: T0.AddHours(3)) with { LastOccurrence = T0, UpdatedAt = T0.AddHours(1), UpdatedBy = "carol" };
        (await h.Storage.SaveRecurringJobAsync(new RecurringJobWrite { Job = replaced, ExpectedRevision = 1, ExpectedLastOccurrence = T0.AddMinutes(-5) }, Ct)).ShouldBeFalse();
        (await h.Storage.SaveRecurringJobAsync(new RecurringJobWrite { Job = replaced, ExpectedRevision = 2, ExpectedLastOccurrence = T0 }, Ct)).ShouldBeFalse();
        (await h.Storage.SaveRecurringJobAsync(new RecurringJobWrite { Job = replaced with { Name = "missing" }, ExpectedRevision = 1 }, Ct)).ShouldBeFalse();
        (await h.Storage.GetRecurringJobAsync("nightly", Ct))!.Revision.ShouldBe(1);

        (await h.Storage.SaveRecurringJobAsync(new RecurringJobWrite { Job = replaced, ExpectedRevision = 1, ExpectedLastOccurrence = T0 }, Ct)).ShouldBeTrue();
        (await h.Storage.GetRecurringJobAsync("nightly", Ct)).ShouldBe(replaced with { Revision = 2, PendingOccurrence = T0, PendingSince = T0.AddSeconds(1) });
        (await h.Storage.QueryRecurringJobsAsync("other", null, 10, Ct)).Items.Select(r => r.Name).ShouldBe(["nightly"]);
        (await h.Storage.QueryRecurringJobsAsync("job", null, 10, Ct)).Items.ShouldBeEmpty();
    }

    [Fact]
    public async Task Advancing_a_recurring_job_is_a_compare_and_set_that_keeps_its_revision()
    {
        await using var h = await CreateAsync();
        await InsertAsync(h.Storage, Recurring("nightly", next: T0) with { OccurrenceCount = 2 });

        var nodes = Enumerable.Range(0, SupportsConcurrentNodes ? 6 : 1).Select(_ => h.NewNode()).ToList();
        var wins = await Task.WhenAll(nodes.Select(n => ClaimAsync(n, "nightly", T0, T0.AddSeconds(1))));

        wins.Where(w => w).ShouldHaveSingleItem();
        var claimed = await h.Storage.GetRecurringJobAsync("nightly", Ct);
        (claimed!.LastOccurrence, claimed.NextDueAt, claimed.PendingOccurrence, claimed.PendingSince, claimed.OccurrenceCount, claimed.Revision)
            .ShouldBe(((DateTimeOffset?)T0, (DateTimeOffset?)T0.AddDays(1), (DateTimeOffset?)T0, (DateTimeOffset?)T0.AddSeconds(1), 3, 1L));

        // Every expected value must match: revision, last occurrence and marker.
        static RecurringJobAdvance Push(long revision, DateTimeOffset? last, DateTimeOffset? since) => new()
        {
            Name = "nightly", ExpectedRevision = revision, ExpectedLastOccurrence = last, ExpectedPendingSince = since, LastOccurrence = last, NextDueAt = T0.AddMinutes(1),
        };
        (await h.Storage.TryAdvanceRecurringJobAsync(Push(2, T0, T0.AddSeconds(1)), Ct)).ShouldBeFalse();
        (await h.Storage.TryAdvanceRecurringJobAsync(Push(1, null, T0.AddSeconds(1)), Ct)).ShouldBeFalse();
        (await h.Storage.TryAdvanceRecurringJobAsync(Push(1, T0, null), Ct)).ShouldBeFalse();
        (await h.Storage.TryAdvanceRecurringJobAsync(Push(1, T0, T0.AddSeconds(1)) with { Name = "missing" }, Ct)).ShouldBeFalse();
        (await h.Storage.TryAdvanceRecurringJobAsync(Push(1, T0, T0.AddSeconds(1)), Ct)).ShouldBeTrue();

        var pushed = await h.Storage.GetRecurringJobAsync("nightly", Ct);
        (pushed!.LastOccurrence, pushed.NextDueAt, pushed.PendingOccurrence, pushed.PendingSince, pushed.OccurrenceCount)
            .ShouldBe(((DateTimeOffset?)T0, (DateTimeOffset?)T0.AddMinutes(1), (DateTimeOffset?)null, (DateTimeOffset?)null, 3));
    }

    [Fact]
    public async Task The_insert_of_an_occurrence_clears_its_pending_marker_also_when_it_is_already_stored()
    {
        await using var h = await CreateAsync();
        await InsertAsync(h.Storage, Recurring("nightly"), Recurring("weekly"));
        var key = Engine.ScheduleMath.OccurrenceKey("nightly", T0);
        (await ClaimAsync(h.Storage, "nightly", T0, T0.AddSeconds(1))).ShouldBeTrue();

        // A job of another occurrence or of another recurring job leaves the marker.
        await h.Storage.EnqueueAsync(Job() with { RecurringJobName = "nightly", OccurrenceKey = Engine.ScheduleMath.OccurrenceKey("nightly", T0.AddDays(-1)), PendingOccurrenceOf = "nightly" }, Ct);
        await h.Storage.EnqueueAsync(Job() with { RecurringJobName = "weekly", OccurrenceKey = Engine.ScheduleMath.OccurrenceKey("weekly", T0), PendingOccurrenceOf = "weekly" }, Ct);
        (await h.Storage.GetRecurringJobAsync("nightly", Ct))!.PendingOccurrence.ShouldBe(T0);

        var job = Job() with { RecurringJobName = "nightly", OccurrenceKey = key, PendingOccurrenceOf = "nightly" };
        (await h.Storage.EnqueueAsync(job, Ct)).ShouldBe(new EnqueueResult(job.Id, true));
        var cleared = await h.Storage.GetRecurringJobAsync("nightly", Ct);
        (cleared!.PendingOccurrence, cleared.PendingSince, cleared.LastOccurrence).ShouldBe(((DateTimeOffset?)null, (DateTimeOffset?)null, (DateTimeOffset?)T0));

        // A node stopped between its insert and the clear: the node that takes the marker over finds the occurrence stored, and clears it.
        (await h.Storage.TryAdvanceRecurringJobAsync(new RecurringJobAdvance
        {
            Name = "nightly", ExpectedRevision = 1, ExpectedLastOccurrence = T0, LastOccurrence = T0, NextDueAt = T0.AddDays(1), PendingOccurrence = T0, PendingSince = T0.AddMinutes(2),
        }, Ct)).ShouldBeTrue();
        (await h.NewNode().EnqueueAsync(Job() with { RecurringJobName = "nightly", OccurrenceKey = key, PendingOccurrenceOf = "nightly" }, Ct)).ShouldBe(new EnqueueResult(job.Id, false));
        (await h.Storage.GetRecurringJobAsync("nightly", Ct))!.PendingSince.ShouldBeNull();
        (await h.Storage.CountJobsAsync(new JobQuery { RecurringJobName = "nightly" }, Ct)).ShouldBe(2);
    }

    [Fact]
    public async Task A_stale_marker_is_due_even_when_paused_and_taken_over_by_one_node()
    {
        await using var h = await CreateAsync();
        await InsertAsync(h.Storage, Recurring("nightly", paused: true));
        (await ClaimAsync(h.Storage, "nightly", T0, T0)).ShouldBeTrue();

        (await h.Storage.GetDueRecurringJobsAsync(T0.AddMinutes(1), T0.AddTicks(-1), ["job"], 10, Ct)).ShouldBeEmpty();
        (await h.Storage.GetDueRecurringJobsAsync(T0.AddMinutes(1), T0, ["other"], 10, Ct)).ShouldBeEmpty();
        var due = (await h.Storage.GetDueRecurringJobsAsync(T0.AddMinutes(1), T0, ["job"], 10, Ct)).ShouldHaveSingleItem();
        (due.Name, due.PendingOccurrence, due.PendingSince).ShouldBe(("nightly", (DateTimeOffset?)T0, (DateTimeOffset?)T0));

        var nodes = Enumerable.Range(0, SupportsConcurrentNodes ? 2 : 1).Select(_ => h.NewNode()).ToList();
        var takeovers = await Task.WhenAll(nodes.Select(n => n.TryAdvanceRecurringJobAsync(new RecurringJobAdvance
        {
            Name = "nightly", ExpectedRevision = 1, ExpectedLastOccurrence = T0, ExpectedPendingSince = T0, LastOccurrence = T0, NextDueAt = T0.AddDays(1),
            PendingOccurrence = T0, PendingSince = T0.AddMinutes(1),
        }, Ct)));

        takeovers.Where(t => t).ShouldHaveSingleItem();
        (await h.Storage.GetRecurringJobAsync("nightly", Ct))!.PendingSince.ShouldBe(T0.AddMinutes(1));
        (await h.Storage.GetDueRecurringJobsAsync(T0.AddMinutes(1), T0, ["job"], 10, Ct)).ShouldBeEmpty();
    }

    [Fact]
    public async Task Due_recurring_jobs_are_of_the_given_job_names_not_paused_in_due_order_then_by_name_and_limited()
    {
        await using var h = await CreateAsync();
        await InsertAsync(h.Storage,
            Recurring("a", next: T0.AddMinutes(1)),
            Recurring("c", next: T0),
            Recurring("b", next: T0),
            Recurring("d", jobName: "other", next: T0),
            Recurring("e", jobName: "pdf", next: T0),
            Recurring("f", next: T0, paused: true),
            Recurring("g", next: T0.AddMinutes(10)),
            Recurring("h"),
            Recurring("s"));
        (await ClaimAsync(h.Storage, "s", T0.AddMinutes(-2), T0.AddMinutes(-1))).ShouldBeTrue(); // marker set at T0 - 1 min, next due tomorrow

        var now = T0.AddMinutes(5);
        (await h.Storage.GetDueRecurringJobsAsync(now, T0, ["job", "other"], 10, Ct)).Select(r => r.Name).ShouldBe(["s", "b", "c", "d", "a"]);
        (await h.Storage.GetDueRecurringJobsAsync(now, T0, ["job"], 3, Ct)).Select(r => r.Name).ShouldBe(["s", "b", "c"]);
        (await h.Storage.GetDueRecurringJobsAsync(now, T0.AddMinutes(-2), ["job"], 10, Ct)).Select(r => r.Name).ShouldBe(["b", "c", "a"]);
        (await h.Storage.GetDueRecurringJobsAsync(T0.AddMinutes(-1), T0.AddMinutes(-2), ["job", "other", "pdf"], 10, Ct)).ShouldBeEmpty();
    }

    [Fact]
    public async Task Recurring_jobs_are_paged_by_name_with_a_cursor_that_is_stable_under_inserts_and_filtered_by_job_name()
    {
        await using var h = await CreateAsync();
        await InsertAsync(h.Storage, Recurring("d"), Recurring("b"), Recurring("e", jobName: "pdf"), Recurring("a"), Recurring("c", jobName: "pdf"));

        var first = await h.Storage.QueryRecurringJobsAsync(null, null, 2, Ct);
        first.Items.Select(r => r.Name).ShouldBe(["a", "b"]);
        first.NextCursor.ShouldNotBeNull();

        await InsertAsync(h.Storage, Recurring("aa"), Recurring("bb"));
        var second = await h.Storage.QueryRecurringJobsAsync(null, first.NextCursor, 2, Ct);
        second.Items.Select(r => r.Name).ShouldBe(["bb", "c"]);
        var third = await h.Storage.QueryRecurringJobsAsync(null, second.NextCursor, 2, Ct);
        third.Items.Select(r => r.Name).ShouldBe(["d", "e"]);
        third.NextCursor.ShouldBeNull();

        var pdf = await h.Storage.QueryRecurringJobsAsync("pdf", null, 1, Ct);
        pdf.Items.Select(r => r.Name).ShouldBe(["c"]);
        (await h.Storage.QueryRecurringJobsAsync("pdf", pdf.NextCursor, 1, Ct)).Items.Select(r => r.Name).ShouldBe(["e"]);
        (await h.Storage.QueryRecurringJobsAsync("missing", null, 10, Ct)).Items.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_recurring_job_is_removed_at_the_expected_revision_or_at_any_without_its_executions()
    {
        await using var h = await CreateAsync();
        await InsertAsync(h.Storage, Recurring("nightly", next: T0), Recurring("weekly", next: T0));
        var execution = Job() with { RecurringJobName = "nightly", OccurrenceKey = "nightly@1" };
        await h.Storage.EnqueueAsync(execution, Ct);

        (await h.Storage.RemoveRecurringJobAsync("nightly", 2, Ct)).ShouldBeFalse();
        (await h.Storage.RemoveRecurringJobAsync("nightly", 1, Ct)).ShouldBeTrue();
        (await h.Storage.RemoveRecurringJobAsync("nightly", 1, Ct)).ShouldBeFalse();
        (await h.Storage.RemoveRecurringJobAsync("weekly", null, Ct)).ShouldBeTrue();
        (await h.Storage.RemoveRecurringJobAsync("missing", null, Ct)).ShouldBeFalse();

        (await h.Storage.GetRecurringJobAsync("nightly", Ct)).ShouldBeNull();
        (await h.Storage.QueryRecurringJobsAsync(null, null, 10, Ct)).Items.ShouldBeEmpty();
        (await h.Storage.GetDueRecurringJobsAsync(T0, T0, ["job"], 10, Ct)).ShouldBeEmpty();
        (await h.Storage.GetJobAsync(execution.Id, Ct)).ShouldNotBeNull();
    }

    // ---------------------------------------------------------------- logs, progress, audit

    [Fact]
    public async Task Logs_are_read_back_in_order_per_job_and_attempt()
    {
        await using var h = await CreateAsync();
        var id = await JobInStateAsync(h.Storage, JobState.Running, T0);
        var other = await JobInStateAsync(h.Storage, JobState.Enqueued, T0);
        await h.Storage.AppendLogsAsync(
        [
            new ExecutionLogEntry { JobId = id, Attempt = 1, Timestamp = T0, Message = "first", Category = "Sync" },
            new ExecutionLogEntry { JobId = id, Attempt = 1, Timestamp = T0, Message = "second", Level = Microsoft.Extensions.Logging.LogLevel.Error, Exception = "boom" },
            new ExecutionLogEntry { JobId = other, Attempt = 1, Timestamp = T0, Message = "elsewhere" },
        ], Ct);
        await h.Storage.AppendLogsAsync([new ExecutionLogEntry { JobId = id, Attempt = 2, Timestamp = T0.AddSeconds(1), Message = "third" }], Ct);

        (await h.Storage.GetLogsAsync(id, cancellationToken: Ct)).Select(l => l.Message).ShouldBe(["first", "second", "third"]);
        var attempt1 = await h.Storage.GetLogsAsync(id, 1, Ct);
        attempt1.Select(l => l.Message).ShouldBe(["first", "second"]);
        (attempt1[1].Level, attempt1[1].Exception, attempt1[0].Category).ShouldBe((Microsoft.Extensions.Logging.LogLevel.Error, "boom", "Sync"));
    }

    [Fact]
    public async Task Progress_is_stored_on_the_job()
    {
        await using var h = await CreateAsync();
        var id = await JobInStateAsync(h.Storage, JobState.Running, T0);

        await h.Storage.SetProgressAsync(id, 40, Ct);

        (await h.Storage.GetJobAsync(id, Ct))!.Progress.ShouldBe(40);
    }

    [Fact]
    public async Task The_audit_log_is_paged_newest_first_and_filtered_by_target()
    {
        await using var h = await CreateAsync();
        for (var i = 0; i < 12; i++)
        {
            await h.Storage.AppendAuditAsync(new AuditEntry
            {
                Timestamp = T0.AddMinutes(i / 2), Actor = "alice", Source = "dashboard", Action = "retry",
                Target = i % 3 == 0 ? "nightly" : $"job-{i}", Arguments = "{}", Result = "ok", Succeeded = i != 5,
            }, Ct);
        }

        var all = new List<AuditEntry>();
        string? cursor = null;
        do
        {
            var page = await h.Storage.QueryAuditAsync(new AuditQuery { Limit = 5, Cursor = cursor }, Ct);
            all.AddRange(page.Items);
            cursor = page.NextCursor;
        }
        while (cursor is not null);

        all.Select(a => a.Id).Distinct().Count().ShouldBe(12);
        all.Select(a => a.Timestamp).ShouldBe(all.Select(a => a.Timestamp).OrderDescending());
        all.Where(a => !a.Succeeded).ShouldHaveSingleItem();
        var nightly = await h.Storage.QueryAuditAsync(new AuditQuery { Target = "nightly" }, Ct);
        nightly.Items.Count.ShouldBe(4);
        foreach (var a in nightly.Items)
        {
            (a.Actor, a.Source, a.Action, a.Arguments, a.Result).ShouldBe(("alice", "dashboard", "retry", "{}", "ok"));
        }
    }

    [Fact]
    public async Task The_audit_log_is_filtered_by_actor_source_action_and_time_range()
    {
        await using var h = await CreateAsync();
        for (var i = 0; i < 9; i++)
        {
            await h.Storage.AppendAuditAsync(new AuditEntry
            {
                Timestamp = T0.AddMinutes(i), Actor = i % 3 == 0 ? "agent" : "alice", Source = i % 3 == 0 ? "mcp" : "dashboard",
                Action = i % 2 == 0 ? "retry" : "pause_job", Target = $"job-{i}", Result = "ok",
            }, Ct);
        }

        async Task<IEnumerable<string?>> TargetsAsync(AuditQuery query) => (await h.Storage.QueryAuditAsync(query, Ct)).Items.Select(a => a.Target);

        (await TargetsAsync(new AuditQuery { Actor = "agent" })).ShouldBe(["job-6", "job-3", "job-0"]);
        (await TargetsAsync(new AuditQuery { Source = "dashboard", Action = "retry" })).ShouldBe(["job-8", "job-4", "job-2"]);
        (await TargetsAsync(new AuditQuery { AtOrAfter = T0.AddMinutes(2), Before = T0.AddMinutes(5) })).ShouldBe(["job-4", "job-3", "job-2"]);
        (await TargetsAsync(new AuditQuery { Actor = "alice", Before = T0.AddMinutes(3) })).ShouldBe(["job-2", "job-1"]);

        // Paging keeps the filter.
        var seen = new List<string?>();
        string? cursor = null;
        do
        {
            var page = await h.Storage.QueryAuditAsync(new AuditQuery { Actor = "alice", Limit = 2, Cursor = cursor }, Ct);
            seen.AddRange(page.Items.Select(a => a.Target));
            cursor = page.NextCursor;
        }
        while (cursor is not null);

        seen.ShouldBe(["job-8", "job-7", "job-5", "job-4", "job-2", "job-1"]);
    }

    // ---------------------------------------------------------------- approvals

    [Fact]
    public async Task Approvals_are_paged_newest_first_and_filtered_by_their_current_state()
    {
        await using var h = await CreateAsync();
        for (var id = 1L; id <= 7; id++)
        {
            await h.Storage.SaveApprovalAsync(new ApprovalRequest
            {
                Id = id, Source = "mcp", RequestedBy = "agent", Action = "pause_job", Target = $"job-{id}", CreatedAt = T0.AddMinutes(id),
                Arguments = """{"name":"nightly"}""",
            }, Ct);
        }

        // Deciding a request moves it from one state's list to the other's.
        var decided = (await h.Storage.GetApprovalAsync(3, Ct))!;
        decided.Arguments.ShouldBe("""{"name":"nightly"}""");
        await h.Storage.SaveApprovalAsync(decided with { State = ApprovalState.Approved, DecidedBy = "lead", DecidedAt = T0.AddHours(1) }, Ct);

        async Task<List<long>> IdsAsync(ApprovalState? state, int limit)
        {
            var ids = new List<long>();
            string? cursor = null;
            do
            {
                var page = await h.Storage.QueryApprovalsAsync(new ApprovalQuery { State = state, Limit = limit, Cursor = cursor }, Ct);
                page.Items.Count.ShouldBeLessThanOrEqualTo(limit);
                ids.AddRange(page.Items.Select(a => a.Id));
                cursor = page.NextCursor;
            }
            while (cursor is not null);

            return ids;
        }

        (await IdsAsync(null, 3)).ShouldBe([7, 6, 5, 4, 3, 2, 1]);
        (await IdsAsync(ApprovalState.Pending, 2)).ShouldBe([7, 6, 5, 4, 2, 1]);
        (await IdsAsync(ApprovalState.Approved, 2)).ShouldBe([3]);
        (await h.Storage.GetApprovalAsync(3, Ct))!.DecidedBy.ShouldBe("lead");
        (await h.Storage.GetApprovalAsync(42, Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task Jobs_are_read_by_id_in_one_call_skipping_unknown_ids()
    {
        await using var h = await CreateAsync();
        var first = await JobInStateAsync(h.Storage, JobState.Enqueued, T0, "first");
        var second = await JobInStateAsync(h.Storage, JobState.Enqueued, T0, "second");
        var unknown = new JobId(Guid.CreateVersion7());

        var jobs = await h.Storage.GetJobsAsync([first, unknown, second], Ct);

        jobs.Select(j => j.JobName).Order().ShouldBe(["first", "second"]);
    }

    // ---------------------------------------------------------------- key-value and counters

    [Fact]
    public async Task Values_are_upserted_per_scope()
    {
        await using var h = await CreateAsync();
        (await h.Storage.GetValueAsync("workflow:1", "step", Ct)).ShouldBeNull();

        await h.Storage.SetValueAsync("workflow:1", "step", "a", cancellationToken: Ct);
        await h.Storage.SetValueAsync("workflow:1", "step", "b", T0.AddDays(1), Ct);
        await h.Storage.SetValueAsync("workflow:2", "step", "c", cancellationToken: Ct);

        (await h.Storage.GetValueAsync("workflow:1", "step", Ct)).ShouldBe("b");
        (await h.Storage.GetValueAsync("workflow:2", "step", Ct)).ShouldBe("c");
    }

    [Fact]
    public async Task Counters_add_atomically_across_nodes()
    {
        await using var h = await CreateAsync();
        var nodes = Enumerable.Range(0, SupportsConcurrentNodes ? 5 : 1).Select(_ => h.NewNode()).ToList();

        await Task.WhenAll(nodes.Select(async n =>
        {
            for (var i = 0; i < 10; i++)
            {
                await n.IncrementCounterAsync("tokens:gpt:10:00", 3, T0.AddMinutes(1), Ct);
            }
        }));

        (await h.Storage.IncrementCounterAsync("tokens:gpt:10:00", 1, T0.AddMinutes(1), Ct)).ShouldBe(nodes.Count * 30 + 1);
        (await h.Storage.IncrementCounterAsync("cost:default:2026-12-04", -2, T0.AddDays(1), Ct)).ShouldBe(-2);
    }

    [Fact]
    public async Task Adding_0_reads_a_counter_without_creating_it_and_moves_its_expiry()
    {
        await using var h = await CreateAsync();

        // A throughput read adds 0 to hundreds of counters that were never written: each one stored would be a write per read.
        (await h.Storage.IncrementCounterAsync("cronlyn:throughput:m:202612041000:Succeeded", 0, T0.AddHours(2), Ct)).ShouldBe(0);
        if (h.CounterStoredAsync is { } stored)
        {
            (await stored("cronlyn:throughput:m:202612041000:Succeeded")).ShouldBeFalse();
        }

        await h.Storage.IncrementCounterAsync("alert:generation", 5, T0.AddDays(-40), Ct);
        (await h.Storage.IncrementCounterAsync("alert:generation", 0, T0.AddDays(1), Ct)).ShouldBe(5);
        await h.Storage.PurgeFinishedJobsAsync(T0.AddDays(-30), [JobState.Succeeded], Ct);
        (await h.Storage.IncrementCounterAsync("alert:generation", 0, T0.AddDays(1), Ct)).ShouldBe(5);
    }

    // ---------------------------------------------------------------- retention

    [Fact]
    public async Task Purging_deletes_old_finished_executions_in_the_given_states_only()
    {
        await using var h = await CreateAsync();
        var old = T0.AddDays(-40);
        var succeeded = await JobInStateAsync(h.Storage, JobState.Succeeded, old);
        var cancelled = await JobInStateAsync(h.Storage, JobState.Cancelled, old);
        var deadLettered = await JobInStateAsync(h.Storage, JobState.DeadLettered, old);
        var recent = await JobInStateAsync(h.Storage, JobState.Succeeded, T0.AddDays(-1));
        var waiting = await JobInStateAsync(h.Storage, JobState.Enqueued, old);
        await h.Storage.SetValueAsync($"job:{succeeded}", "output", "x", cancellationToken: Ct);

        var purged = await h.Storage.PurgeFinishedJobsAsync(T0.AddDays(-30),
            [JobState.Succeeded, JobState.Skipped, JobState.Expired, JobState.Cancelled], Ct);

        purged.ShouldBe(2);
        (await h.Storage.GetJobAsync(succeeded, Ct)).ShouldBeNull();
        (await h.Storage.GetJobAsync(cancelled, Ct)).ShouldBeNull();
        (await h.Storage.GetAttemptsAsync(succeeded, Ct)).ShouldBeEmpty();
        (await h.Storage.GetValueAsync($"job:{succeeded}", "output", Ct)).ShouldBeNull();
        (await h.Storage.GetJobAsync(deadLettered, Ct)).ShouldNotBeNull();
        (await h.Storage.GetJobAsync(recent, Ct)).ShouldNotBeNull();
        (await h.Storage.GetJobAsync(waiting, Ct)).ShouldNotBeNull();
    }

    [Fact]
    public async Task Purging_by_job_name_deletes_only_the_named_jobs_or_all_but_the_named_jobs()
    {
        await using var h = await CreateAsync();
        var old = T0.AddDays(-40);
        var short1 = await JobInStateAsync(h.Storage, JobState.Succeeded, old, "pdf");
        var long1 = await JobInStateAsync(h.Storage, JobState.Succeeded, old, "sync");
        var other = await JobInStateAsync(h.Storage, JobState.Succeeded, old, "other");
        var deadLettered = await JobInStateAsync(h.Storage, JobState.DeadLettered, old, "pdf");
        await h.Storage.SetValueAsync("workflow:1", "step", "x", T0.AddDays(-40), Ct);

        (await h.Storage.PurgeFinishedJobsAsync(T0.AddDays(-30), [JobState.Succeeded], ["pdf"], null, Ct)).ShouldBe(1);
        (await h.Storage.GetJobAsync(short1, Ct)).ShouldBeNull();
        (await h.Storage.GetJobAsync(long1, Ct)).ShouldNotBeNull();
        (await h.Storage.GetJobAsync(deadLettered, Ct)).ShouldNotBeNull();
        (await h.Storage.GetValueAsync("workflow:1", "step", Ct)).ShouldBe("x"); // a purge of named jobs leaves values and counters to the other

        (await h.Storage.PurgeFinishedJobsAsync(T0.AddDays(-30), [JobState.Succeeded], null, ["sync"], Ct)).ShouldBe(1);
        (await h.Storage.GetJobAsync(other, Ct)).ShouldBeNull();
        (await h.Storage.GetJobAsync(long1, Ct)).ShouldNotBeNull();
        (await h.Storage.GetValueAsync("workflow:1", "step", Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task Purging_forgets_every_expired_value_and_counter_however_many()
    {
        await using var h = await CreateAsync();
        for (var i = 0; i < 1100; i++)
        {
            await h.Storage.SetValueAsync("workflow:1", $"step:{i}", "x", T0.AddDays(-40), Ct);
            await h.Storage.IncrementCounterAsync($"tokens:{i}", 5, T0.AddDays(-40), Ct);
        }

        await h.Storage.SetValueAsync("workflow:1", "kept", "y", T0.AddDays(1), Ct);

        await h.Storage.PurgeFinishedJobsAsync(T0.AddDays(-30), [JobState.Succeeded], Ct);

        for (var i = 0; i < 1100; i++)
        {
            (await h.Storage.GetValueAsync("workflow:1", $"step:{i}", Ct)).ShouldBeNull();
            (await h.Storage.IncrementCounterAsync($"tokens:{i}", 1, T0.AddDays(1), Ct)).ShouldBe(1);
        }

        (await h.Storage.GetValueAsync("workflow:1", "kept", Ct)).ShouldBe("y");
    }

    [Fact]
    public async Task Jobs_are_ordered_by_creation_time_to_the_tick_then_by_id()
    {
        await using var h = await CreateAsync();
        // Ids deliberately against the creation order (a provider must not order by id first), ties at the same instant, and instants
        // 1 tick apart (a provider must not round the creation time, for example to a double score or to milliseconds).
        string[] ids = ["f0", "e0", "d0", "c0", "b0", "a0", "90", "80"];
        var created = new[] { T0, T0, T0.AddTicks(1), T0.AddTicks(1), T0.AddTicks(2), T0.AddMilliseconds(1), T0.AddSeconds(1), T0.AddSeconds(1) };
        var jobs = ids.Select((prefix, i) => Job(created: created[i]) with { Id = JobId.Parse(prefix + new string('0', 30), null) }).ToList();
        foreach (var job in jobs.AsEnumerable().Reverse())
        {
            await h.Storage.EnqueueAsync(job, Ct); // inserted against the order too: insertion order is not the contract
        }

        var expected = jobs.OrderBy(j => j.CreatedAt).ThenBy(j => j.Id.ToString(), StringComparer.Ordinal).Select(j => j.Id).ToList();

        var oldest = new List<JobId>();
        var newest = new List<JobId>();
        foreach (var (oldestFirst, into) in new[] { (true, oldest), (false, newest) })
        {
            string? cursor = null;
            do
            {
                var page = await h.Storage.QueryJobsAsync(new JobQuery { OldestFirst = oldestFirst, Limit = 3, Cursor = cursor }, Ct);
                into.AddRange(page.Items.Select(j => j.Id));
                cursor = page.NextCursor;
            }
            while (cursor is not null);
        }

        oldest.ShouldBe(expected);
        newest.ShouldBe(expected.AsEnumerable().Reverse());
    }

    // ---------------------------------------------------------------- tags and backlog

    private static Dictionary<string, string> Tags(params (string Key, string Value)[] pairs)
        => pairs.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);

    private static async Task<List<JobId>> IdsAsync(IJobStorage storage, JobQuery query)
        => [.. (await storage.QueryJobsAsync(query with { Limit = 100 }, Ct)).Items.Select(j => j.Id)];

    [Fact]
    public async Task Tags_are_stored_with_the_job_and_read_back_by_every_read()
    {
        await using var h = await CreateAsync();
        var tags = Tags(("order", "42"), ("customer", "acme"));
        var job = Job() with { Tags = tags };
        var plain = Job(created: T0.AddSeconds(1));
        await h.Storage.EnqueueAsync(job, Ct);
        await h.Storage.EnqueueAsync(plain, Ct);

        (await h.Storage.GetJobAsync(job.Id, Ct))!.Tags.ShouldBe(tags, ignoreOrder: true);
        (await h.Storage.GetJobAsync(plain.Id, Ct))!.Tags.ShouldBeEmpty();
        (await h.Storage.GetJobsAsync([job.Id], Ct)).ShouldHaveSingleItem().Tags.ShouldBe(tags, ignoreOrder: true);
        (await h.Storage.QueryJobsAsync(new JobQuery { Tags = Tags(("order", "42")) }, Ct)).Items.ShouldHaveSingleItem().Tags.ShouldBe(tags, ignoreOrder: true);

        var lease = await AcquireAsync(h.Storage, job.Id, T0);
        lease.Job.Tags.ShouldBe(tags, ignoreOrder: true);

        var followUp = Job("other", created: T0.AddSeconds(2)) with { Tags = Tags(("order", "42"), ("step", "2")) };
        (await h.Storage.CompleteAttemptAsync(lease, Completion(JobState.Succeeded) with { FollowUpJobs = [followUp] }, Ct)).ShouldBeTrue();
        (await h.Storage.GetJobAsync(followUp.Id, Ct))!.Tags.ShouldBe(followUp.Tags, ignoreOrder: true);

        var batch = Tags(("batch", "b1"));
        await h.Storage.EnqueueBatchAsync([Job(created: T0.AddSeconds(3)) with { Tags = batch }, Job(created: T0.AddSeconds(3)) with { Tags = batch }], Ct);
        (await h.Storage.CountJobsAsync(new JobQuery { Tags = batch }, Ct)).ShouldBe(2);
        (await h.Storage.CountJobsAsync(new JobQuery { Tags = Tags(("order", "42")) }, Ct)).ShouldBe(2);
    }

    [Fact]
    public async Task Jobs_are_filtered_and_counted_by_one_tag_or_by_every_tag_of_several()
    {
        await using var h = await CreateAsync();
        var a = Job(created: T0) with { Tags = Tags(("order", "42"), ("customer", "acme")) };
        var b = Job("other", created: T0.AddSeconds(1)) with { Tags = Tags(("order", "42"), ("customer", "globex")) };
        var c = Job("job", JobState.Scheduled, due: T0.AddHours(1), created: T0.AddSeconds(2)) with { Tags = Tags(("order", "43"), ("customer", "acme")) };
        var d = Job(created: T0.AddSeconds(3)) with { Tags = Tags(("customer", "ACME")) };
        var e = Job(created: T0.AddSeconds(4));
        foreach (var job in new[] { a, b, c, d, e })
        {
            await h.Storage.EnqueueAsync(job, Ct);
        }

        (await IdsAsync(h.Storage, new JobQuery { Tags = Tags(("order", "42")) })).ShouldBe([b.Id, a.Id]);
        (await IdsAsync(h.Storage, new JobQuery { Tags = Tags(("order", "42")), OldestFirst = true })).ShouldBe([a.Id, b.Id]);
        (await IdsAsync(h.Storage, new JobQuery { Tags = Tags(("order", "42"), ("customer", "acme")) })).ShouldBe([a.Id]);
        (await IdsAsync(h.Storage, new JobQuery { Tags = Tags(("customer", "acme")) })).ShouldBe([c.Id, a.Id]);
        (await IdsAsync(h.Storage, new JobQuery { Tags = Tags(("customer", "ACME")) })).ShouldBe([d.Id]); // exact, case included
        (await IdsAsync(h.Storage, new JobQuery { Tags = Tags(("customer", "acme")), States = [JobState.Enqueued] })).ShouldBe([a.Id]);
        (await IdsAsync(h.Storage, new JobQuery { Tags = Tags(("order", "42")), JobName = "other" })).ShouldBe([b.Id]);
        (await IdsAsync(h.Storage, new JobQuery { Tags = Tags(("order", "44")) })).ShouldBeEmpty();

        (await h.Storage.CountJobsAsync(new JobQuery { Tags = Tags(("order", "42")) }, Ct)).ShouldBe(2);
        (await h.Storage.CountJobsAsync(new JobQuery { Tags = Tags(("order", "42"), ("customer", "acme")) }, Ct)).ShouldBe(1);
        (await h.Storage.CountJobsAsync(new JobQuery { Tags = Tags(("customer", "acme")), States = [JobState.Scheduled] }, Ct)).ShouldBe(1);
        (await h.Storage.CountJobsAsync(new JobQuery { Tags = Tags(("order", "44")) }, Ct)).ShouldBe(0);
        (await h.Storage.CountJobsAsync(new JobQuery { Tags = Tags() }, Ct)).ShouldBe(5);
    }

    [Fact]
    public async Task Tags_that_differ_only_by_case_are_different_tags()
    {
        await using var h = await CreateAsync();
        var upper = Job(created: T0) with { Tags = Tags(("order", "A1")) };
        var lower = Job(created: T0.AddSeconds(1)) with { Tags = Tags(("order", "a1")) };
        var twoKeys = Job(created: T0.AddSeconds(2)) with { Tags = Tags(("Region", "eu"), ("region", "us")) }; // one job, two keys
        foreach (var job in new[] { upper, lower, twoKeys })
        {
            await h.Storage.EnqueueAsync(job, Ct);
        }

        (await IdsAsync(h.Storage, new JobQuery { Tags = Tags(("order", "A1")) })).ShouldBe([upper.Id]);
        (await IdsAsync(h.Storage, new JobQuery { Tags = Tags(("order", "a1")) })).ShouldBe([lower.Id]);
        (await IdsAsync(h.Storage, new JobQuery { Tags = Tags(("ORDER", "A1")) })).ShouldBeEmpty();
        (await IdsAsync(h.Storage, new JobQuery { Tags = Tags(("Region", "eu")) })).ShouldBe([twoKeys.Id]);
        (await IdsAsync(h.Storage, new JobQuery { Tags = Tags(("region", "us")) })).ShouldBe([twoKeys.Id]);
        (await IdsAsync(h.Storage, new JobQuery { Tags = Tags(("region", "eu")) })).ShouldBeEmpty();
        (await h.Storage.GetJobAsync(twoKeys.Id, Ct))!.Tags.ShouldBe(new Dictionary<string, string>(StringComparer.Ordinal) { ["Region"] = "eu", ["region"] = "us" });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Jobs_filtered_by_tag_are_paged_with_a_cursor_that_is_stable_under_inserts(bool oldestFirst)
    {
        await using var h = await CreateAsync();
        var order = Tags(("order", "42"));
        var ids = new List<JobId>();
        for (var i = 0; i < 13; i++)
        {
            var job = Job(created: T0.AddSeconds(i / 3)) with { Tags = i % 2 == 0 ? order : Tags(("order", "42"), ("extra", "x")) }; // with ties
            ids.Add(job.Id);
            await h.Storage.EnqueueAsync(job, Ct);
            await h.Storage.EnqueueAsync(Job(created: T0.AddSeconds(i / 3)) with { Tags = Tags(("order", "7")) }, Ct);
        }

        (await h.Storage.CountJobsAsync(new JobQuery { Tags = order }, Ct)).ShouldBe(13);

        var seen = new List<JobExecution>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var page = await h.Storage.QueryJobsAsync(new JobQuery { Tags = order, OldestFirst = oldestFirst, Limit = 4, Cursor = cursor }, Ct);
            seen.AddRange(page.Items);
            cursor = page.NextCursor;
            pages++;
            // Tagged jobs inserted before the pages already read (newer, or older when oldest first) do not shift the next pages.
            await h.Storage.EnqueueAsync(Job(created: oldestFirst ? T0.AddHours(-1) : T0.AddHours(1)) with { Tags = order }, Ct);
        }
        while (cursor is not null);

        pages.ShouldBe(4);
        seen.Select(j => j.Id.Value).Order().ShouldBe(ids.Select(i => i.Value).Order());
        var created = seen.Select(j => j.CreatedAt).ToList();
        created.ShouldBe(oldestFirst ? created.Order() : created.OrderDescending());
    }

    [Fact]
    public async Task Debounce_replaces_the_tags_of_the_waiting_job()
    {
        await using var h = await CreateAsync();
        var first = Job(state: JobState.Scheduled, due: T0.AddSeconds(30)) with
        {
            IdempotencyKey = "doc-42",
            IdempotencyWindowStart = T0.AddDays(-1),
            Debounce = true,
            Tags = Tags(("order", "42"), ("revision", "1")),
        };
        await h.Storage.EnqueueAsync(first, Ct);

        var again = Job(state: JobState.Scheduled, created: T0.AddSeconds(10), due: T0.AddSeconds(40)) with
        {
            IdempotencyKey = "doc-42",
            IdempotencyWindowStart = T0.AddDays(-1),
            Debounce = true,
            Tags = Tags(("order", "42"), ("editor", "ana")),
        };
        (await h.Storage.EnqueueAsync(again, Ct)).ShouldBe(new EnqueueResult(first.Id, false));

        (await h.Storage.GetJobAsync(first.Id, Ct))!.Tags.ShouldBe(again.Tags, ignoreOrder: true);
        (await IdsAsync(h.Storage, new JobQuery { Tags = Tags(("revision", "1")) })).ShouldBeEmpty();
        (await IdsAsync(h.Storage, new JobQuery { Tags = Tags(("editor", "ana")) })).ShouldBe([first.Id]);
        (await h.Storage.CountJobsAsync(new JobQuery { Tags = Tags(("order", "42")) }, Ct)).ShouldBe(1);
    }

    [Fact]
    public async Task Deleting_or_purging_a_job_removes_its_tags()
    {
        await using var h = await CreateAsync();
        var order = Tags(("order", "42"), ("customer", "acme"));
        var deleted = Job() with { Tags = order };
        await h.Storage.EnqueueAsync(deleted, Ct);
        var old = T0.AddDays(-40);
        var purged = Job(created: old) with { Tags = order };
        await h.Storage.EnqueueAsync(purged, Ct);
        var lease = await AcquireAsync(h.Storage, purged.Id, old);
        (await h.Storage.CompleteAttemptAsync(lease, Completion(JobState.Succeeded, old), Ct)).ShouldBeTrue();

        (await h.Storage.DeleteJobAsync(deleted.Id, Ct)).ShouldBeTrue();
        (await h.Storage.PurgeFinishedJobsAsync(T0.AddDays(-30), [JobState.Succeeded], Ct)).ShouldBe(1);

        (await IdsAsync(h.Storage, new JobQuery { Tags = Tags(("order", "42")) })).ShouldBeEmpty();
        (await h.Storage.CountJobsAsync(new JobQuery { Tags = Tags(("order", "42")) }, Ct)).ShouldBe(0);

        // Nothing of the old tags is left: the same ids can be inserted again with the same tags, and are found once each.
        await h.Storage.EnqueueAsync(deleted, Ct);
        await h.Storage.EnqueueAsync(purged with { CreatedAt = T0, DueAt = T0 }, Ct);
        (await IdsAsync(h.Storage, new JobQuery { Tags = Tags(("customer", "acme")) })).Select(i => i.Value).Order()
            .ShouldBe(new[] { deleted.Id.Value, purged.Id.Value }.Order());
    }

    [Fact]
    public async Task A_batch_of_more_jobs_than_a_query_takes_parameters_is_stored_whole()
    {
        // 2,500 ids are more parameters than SQL Server takes in one query (2,100): the batch checks its ids a thousand at a time.
        await using var h = await CreateAsync();
        var jobs = Enumerable.Range(0, 2500).Select(i => Job(created: T0.AddMilliseconds(i))).ToList();
        (await h.Storage.EnqueueBatchAsync(jobs, Ct)).Count(r => r.Created).ShouldBe(2500);
        (await h.Storage.CountJobsAsync(new JobQuery(), Ct)).ShouldBe(2500);
        await Should.ThrowAsync<InvalidOperationException>(() => h.Storage.EnqueueBatchAsync([Job(created: T0.AddHours(1)), jobs[2400]], Ct));
        (await h.Storage.CountJobsAsync(new JobQuery(), Ct)).ShouldBe(2500);

        // An existing job past the first thousand ids of a batch is found too.
        await Should.ThrowAsync<InvalidOperationException>(() => h.Storage.EnqueueBatchAsync(
            [.. Enumerable.Range(0, 1500).Select(i => Job(created: T0.AddHours(2).AddMilliseconds(i))), jobs[0]], Ct));
        (await h.Storage.CountJobsAsync(new JobQuery(), Ct)).ShouldBe(2500);
    }

    [Fact]
    public async Task Jobs_are_counted_by_a_tag_and_several_states_as_they_move_from_state_to_state()
    {
        // The counts a fan-out settles on: its branches by the reserved tag, waiting (scheduled, enqueued or running) and succeeded.
        await using var h = await CreateAsync();
        var member = Tags(("cronlyn.fan-out", "f1"));
        JobState[] waiting = [JobState.Scheduled, JobState.Enqueued, JobState.Running];
        var running = Job(created: T0) with { Tags = member };
        var succeeded = Job(created: T0.AddSeconds(1)) with { Tags = member };
        var deadLettered = Job(created: T0.AddSeconds(2)) with { Tags = member };
        var deleted = Job(created: T0.AddSeconds(3)) with { Tags = member };
        var scheduled = Job("job", JobState.Scheduled, due: T0.AddHours(1), created: T0.AddSeconds(4)) with { Tags = member };
        var other = Job(created: T0.AddSeconds(5)) with { Tags = Tags(("cronlyn.fan-out", "f2")) };
        await h.Storage.EnqueueBatchAsync([running, succeeded, deadLettered, deleted, scheduled, other], Ct);
        (await h.Storage.CountJobsAsync(new JobQuery { Tags = member, States = waiting }, Ct)).ShouldBe(5);

        await AcquireAsync(h.Storage, running.Id, T0.AddSeconds(10));
        var lease = await AcquireAsync(h.Storage, succeeded.Id, T0.AddSeconds(10));
        (await h.Storage.CompleteAttemptAsync(lease, Completion(JobState.Succeeded, T0.AddSeconds(11)), Ct)).ShouldBeTrue();
        lease = await AcquireAsync(h.Storage, deadLettered.Id, T0.AddSeconds(10));
        (await h.Storage.CompleteAttemptAsync(lease, Completion(JobState.DeadLettered, T0.AddSeconds(11)), Ct)).ShouldBeTrue();
        (await h.Storage.DeleteJobAsync(deleted.Id, Ct)).ShouldBeTrue();

        (await h.Storage.CountJobsAsync(new JobQuery { Tags = member, States = waiting }, Ct)).ShouldBe(2);
        (await h.Storage.CountJobsAsync(new JobQuery { Tags = member, States = [JobState.Succeeded] }, Ct)).ShouldBe(1);
        (await h.Storage.CountJobsAsync(new JobQuery { Tags = member, States = [JobState.DeadLettered, JobState.Succeeded] }, Ct)).ShouldBe(2);
        (await h.Storage.CountJobsAsync(new JobQuery { Tags = Tags(("cronlyn.fan-out", "f2")), States = waiting }, Ct)).ShouldBe(1);
        (await h.Storage.CountJobsAsync(new JobQuery { Tags = Tags(("cronlyn.fan-out", "f3")), States = waiting }, Ct)).ShouldBe(0);
    }

    [Fact]
    public async Task The_backlog_counts_the_enqueued_jobs_per_job_name_and_queue_with_their_earliest_due_time()
    {
        await using var h = await CreateAsync();
        (await h.Storage.GetBacklogAsync(Ct)).ShouldBeEmpty();

        var running = Job("job");
        await h.Storage.EnqueueAsync(running, Ct);
        await AcquireAsync(h.Storage, running.Id, T0);
        await JobInStateAsync(h.Storage, JobState.Succeeded, T0, "pdf");
        var scheduled = Job("job", JobState.Scheduled, due: T0.AddHours(1));
        await h.Storage.EnqueueAsync(scheduled, Ct);
        var late = Job("job", due: T0.AddMinutes(5), created: T0.AddSeconds(1));
        var early = Job("job", due: T0.AddMinutes(2), created: T0.AddSeconds(2));
        var critical = Job("job", due: T0.AddMinutes(7), created: T0.AddSeconds(3)) with { Queue = "critical" };
        var other = Job("other", due: T0.AddMinutes(1), created: T0.AddSeconds(4));
        foreach (var job in new[] { late, early, critical, other })
        {
            await h.Storage.EnqueueAsync(job, Ct);
        }

        (await h.Storage.GetBacklogAsync(Ct)).ShouldBe(
        [
            new QueueBacklog("job", "default", 2, T0.AddMinutes(2)),
            new QueueBacklog("job", "critical", 1, T0.AddMinutes(7)),
            new QueueBacklog("other", "default", 1, T0.AddMinutes(1)),
        ], ignoreOrder: true);

        // A claim, a cancellation and a deletion take jobs out; a group with no job left is left out.
        (await h.Storage.TryAcquireAsync(Acquire(now: T0.AddMinutes(10), names: ["job"]), Ct))!.Job.Id.ShouldBe(early.Id);
        (await h.Storage.RequestCancellationAsync(other.Id, T0.AddMinutes(10), Ct)).ShouldBe(CancelResult.Cancelled);
        (await h.Storage.DeleteJobAsync(critical.Id, Ct)).ShouldBeTrue();
        (await h.Storage.GetBacklogAsync(Ct)).ShouldBe([new QueueBacklog("job", "default", 1, T0.AddMinutes(5))]);

        // A promotion puts a job in.
        (await h.Storage.PromoteDueJobsAsync(T0.AddHours(1), Ct)).ShouldBe(1);
        (await h.Storage.GetBacklogAsync(Ct)).ShouldBe([new QueueBacklog("job", "default", 2, T0.AddMinutes(5))]);
    }
}
