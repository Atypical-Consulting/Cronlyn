using Cronlyn.Storage;

namespace Cronlyn.Tests;

/// <summary>
/// The edges of <see cref="InMemoryJobStorage"/>, the reference <see cref="IJobStorage"/> (docs/storage-and-clustering.md): page ends, nodes,
/// tenant turns, pending edits and idempotency keys freed by a delete.
/// </summary>
public class InMemoryStorageBoundaryTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(2, false)]
    [InlineData(3, true)]
    public async Task A_page_of_jobs_has_a_next_cursor_only_when_more_jobs_follow(int jobs, bool more)
    {
        var storage = new InMemoryJobStorage();
        for (var i = 0; i < jobs; i++)
        {
            await storage.EnqueueAsync(Job("a", T0.AddSeconds(i)));
        }

        var page = await storage.QueryJobsAsync(new JobQuery { Limit = 2 });

        (page.Items.Count, page.NextCursor is not null).ShouldBe((2, more));
    }

    [Fact]
    public async Task The_audit_log_is_read_newest_first_one_page_at_a_time()
    {
        var storage = new InMemoryJobStorage();
        foreach (var action in new[] { "first", "second", "third" })
        {
            await storage.AppendAuditAsync(new AuditEntry { Timestamp = T0, Actor = "ops", Source = "dashboard", Action = action });
        }

        var first = await storage.QueryAuditAsync(new AuditQuery { Limit = 2 });
        var second = await storage.QueryAuditAsync(new AuditQuery { Limit = 2, Cursor = first.NextCursor.ShouldNotBeNull() });

        first.Items.Select(e => e.Action).ShouldBe(["third", "second"]);
        (second.Items.Single().Action, second.NextCursor).ShouldBe(("first", null));
    }

    [Theory]
    [InlineData(2, new long[] { 2, 1 }, false)]
    [InlineData(3, new long[] { 3, 2 }, true)]
    public async Task A_page_of_approvals_is_newest_first_with_a_cursor_only_when_more_follow(int approvals, long[] ids, bool more)
    {
        var storage = new InMemoryJobStorage();
        for (var id = 1; id <= approvals; id++)
        {
            await storage.SaveApprovalAsync(new ApprovalRequest { Id = id, Source = "mcp", RequestedBy = "agent", Action = "delete_job", CreatedAt = T0 });
        }

        var page = await storage.QueryApprovalsAsync(new ApprovalQuery { Limit = 2 });

        page.Items.Select(a => a.Id).ShouldBe(ids);
        (page.NextCursor is not null).ShouldBe(more);
    }

    [Theory]
    [InlineData(0, JobState.Enqueued)]
    [InlineData(1, JobState.Scheduled)]
    public async Task A_pending_job_moved_to_now_is_enqueued_and_one_moved_later_is_scheduled(int minutes, JobState state)
    {
        var storage = new InMemoryJobStorage();
        var job = Job("a", T0);
        await storage.EnqueueAsync(job);

        (await storage.UpdatePendingJobAsync(job.Id, T0.AddMinutes(minutes), null, 1, T0)).ShouldBeTrue();

        var stored = (await storage.GetJobAsync(job.Id))!;
        (stored.State, stored.DueAt).ShouldBe((state, T0.AddMinutes(minutes)));
    }

    [Fact]
    public async Task A_live_node_keeps_its_start_time_across_heartbeats()
    {
        var storage = new InMemoryJobStorage();
        await storage.HeartbeatAsync(new NodeInfo { NodeId = "a", StartedAt = T0 }, T0);
        await storage.HeartbeatAsync(new NodeInfo { NodeId = "a", StartedAt = T0.AddMinutes(5) }, T0.AddMinutes(5));

        (await storage.GetNodesAsync()).Single().StartedAt.ShouldBe(T0);
    }

    [Fact]
    public async Task A_heartbeat_returns_the_cancel_requests_of_this_node_s_running_jobs_only()
    {
        var storage = new InMemoryJobStorage();
        var mine = await RunningAsync(storage, "a", "node-a");
        var theirs = await RunningAsync(storage, "b", "node-b");
        var uncancelled = await RunningAsync(storage, "c", "node-a");
        await storage.RequestCancellationAsync(mine, T0);
        await storage.RequestCancellationAsync(theirs, T0);

        (await storage.HeartbeatAsync(new NodeInfo { NodeId = "node-a", StartedAt = T0 }, T0)).ShouldBe([mine]);
        (await storage.GetJobAsync(uncancelled))!.CancelRequested.ShouldBeFalse();
    }

    [Fact]
    public async Task Only_a_node_whose_heartbeat_has_not_changed_is_dead_and_only_its_jobs_are_released()
    {
        var storage = new InMemoryJobStorage();
        await storage.HeartbeatAsync(new NodeInfo { NodeId = "node-a", StartedAt = T0 }, T0);
        await storage.HeartbeatAsync(new NodeInfo { NodeId = "node-b", StartedAt = T0 }, T0.AddSeconds(30));
        var silent = await RunningAsync(storage, "a", "node-a");
        var live = await RunningAsync(storage, "b", "node-b");

        var released = await storage.MarkDeadNodesAsync(new Dictionary<string, DateTimeOffset> { ["node-a"] = T0, ["node-b"] = T0 }, T0.AddMinutes(1));

        released.ShouldBe([silent]);
        (await storage.GetJobAsync(live))!.State.ShouldBe(JobState.Running);
        (await storage.GetNodesAsync()).OrderBy(n => n.NodeId).Select(n => n.Status).ShouldBe([NodeStatus.Dead, NodeStatus.Active]);
    }

    [Fact]
    public async Task Tenants_of_a_queue_take_turns()
    {
        var storage = new InMemoryJobStorage();
        await storage.EnqueueAsync(Job("a", T0, tenant: "acme"));
        await storage.EnqueueAsync(Job("a", T0.AddSeconds(1), tenant: "acme"));
        await storage.EnqueueAsync(Job("a", T0.AddSeconds(2), tenant: "zeta"));

        var tenants = new List<string?>();
        while (await storage.TryAcquireAsync(Acquire("node-a")) is { } lease)
        {
            tenants.Add(lease.Job.Tenant);
        }

        tenants.ShouldBe(["acme", "zeta", "acme"]);
    }

    [Fact]
    public async Task Deleting_the_job_that_holds_an_idempotency_key_frees_it()
    {
        var storage = new InMemoryJobStorage();
        var holder = Job("a", T0) with { IdempotencyKey = "order-42" };
        await storage.EnqueueAsync(holder);

        (await storage.DeleteJobAsync(holder.Id)).ShouldBeTrue();

        (await storage.EnqueueAsync(Job("a", T0) with { IdempotencyKey = "order-42" })).Created.ShouldBeTrue();
    }

    [Fact]
    public async Task Deleting_an_older_job_leaves_the_key_with_the_job_that_holds_it_now()
    {
        var storage = new InMemoryJobStorage();
        var older = Job("a", T0) with { IdempotencyKey = "order-42", IdempotencyWindowStart = T0 };
        var holder = Job("a", T0.AddHours(1)) with { IdempotencyKey = "order-42", IdempotencyWindowStart = T0.AddMinutes(30) };
        await storage.EnqueueAsync(older);
        (await storage.EnqueueAsync(holder)).Created.ShouldBeTrue();

        await storage.DeleteJobAsync(older.Id);

        (await storage.EnqueueAsync(Job("a", T0.AddHours(1)) with { IdempotencyKey = "order-42", IdempotencyWindowStart = T0.AddMinutes(30) })).Created.ShouldBeFalse();
    }

    private static async Task<JobId> RunningAsync(InMemoryJobStorage storage, string name, string nodeId)
    {
        var job = Job(name, T0);
        await storage.EnqueueAsync(job);
        var lease = (await storage.TryAcquireAsync(Acquire(nodeId) with { JobNames = [name] })).ShouldNotBeNull();
        return lease.Job.Id;
    }

    private static NewJob Job(string name, DateTimeOffset createdAt, string? tenant = null) => new()
    {
        Id = JobId.New(TimeProvider.System),
        JobName = name,
        State = JobState.Enqueued,
        CreatedAt = createdAt,
        DueAt = createdAt,
        Tenant = tenant,
    };

    private static AcquireRequest Acquire(string nodeId) => new()
    {
        NodeId = nodeId,
        Queues = ["default"],
        JobNames = ["a", "b", "c"],
        Now = T0.AddHours(2),
    };
}
