using System.Collections.Concurrent;
using Cronlyn.Engine;
using Cronlyn.Storage;
using Cronlyn.Testing;
using Cronlyn.Tests.Payloads;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Cronlyn.Tests;

/// <summary>
/// The node's own bookkeeping when the storage misbehaves or attempts overlap: which run it tracks, what it retries, when it heartbeats,
/// and what it releases when it stops (docs/execution.md, docs/storage-and-clustering.md "Multi-node").
/// </summary>
public class NodeLifecycleTests
{
    private static readonly TimeSpan Poll = CronlynHostedService.PollInterval;

    [Fact]
    public async Task The_end_of_an_attempt_leaves_the_next_attempt_of_the_same_job_tracked()
    {
        var probe = new Probe();
        var (host, _) = await StartAsync(
            cronlyn => cronlyn.AddFailsThenWaitsJob(job => job.Retry = RetryPolicy.Exponential(3, TimeSpan.Zero)),
            // The first attempt's outcome is stored, but its run returns only once the retry has started on this node.
            (name, args, next) => name == nameof(IJobStorage.CompleteAttemptAsync) && args[0] is JobLease { Attempt: 1 }
                ? AfterAsync((Task<bool>)next()!, probe.Started.Task)
                : next(),
            services => services.AddSingleton(probe));
        await using var disposeHost = host;
        var ct = TestContext.Current.CancellationToken;
        var engine = host.Host.Services.GetRequiredService<CronlynHostedService>();
        try
        {
            var id = await host.Jobs.EnqueueAsync<FailsThenWaits>(cancellationToken: ct);
            await host.Clock.UntilAsync(async () => (await host.Storage.GetJobAsync(id, ct))?.State == JobState.Scheduled, "the first attempt failed, retry due now");
            var firstEnded = engine.AttemptEnded;
            await host.Clock.TimerAsync(t => t.Due == Poll && t.IsPending, "the loop waits for its next poll");

            host.Clock.Advance(Poll);
            await firstEnded.WaitAsync(ct);

            // Half NodeTimeout later the orphan check runs: the second attempt is running here and must stay so.
            host.Clock.Advance(TimeSpan.FromSeconds(30));
            await engine.WaitUntilIdleAsync(_ => true, ct);

            var job = (await host.Storage.GetJobAsync(id, ct))!;
            (job.State, job.Attempt).ShouldBe((JobState.Running, 2));
            (await host.Storage.GetAttemptsAsync(id, ct)).Select(a => a.Outcome).ShouldBe([AttemptOutcome.Failed, null]);
        }
        finally
        {
            probe.Release.TrySetResult();
        }
    }

    [Fact]
    public async Task A_failure_whose_attempts_cannot_be_read_is_recorded_once_the_storage_answers()
    {
        var reads = 0;
        var (host, logs) = await StartAsync(
            cronlyn => cronlyn.AddFlakyJob(job => job.Retry = RetryPolicy.Exponential(3, TimeSpan.FromSeconds(10))),
            (name, args, next) => name == nameof(IJobStorage.GetAttemptsAsync) && Interlocked.Increment(ref reads) == 1
                ? Fail<IReadOnlyList<JobAttempt>>(new IOException("storage unavailable"))
                : next());
        await using var disposeHost = host;
        var ct = TestContext.Current.CancellationToken;

        var id = await host.Jobs.EnqueueAsync<Flaky>(new Ticket("x", level: 1), cancellationToken: ct);
        await host.Clock.UntilAsync(() => Task.FromResult(logs.Events.Contains("OutcomeNotRecorded")), "the node retries the read in a second");
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        await host.RunUntilDoneAsync();

        (await host.Storage.GetJobAsync(id, ct))!.State.ShouldBe(JobState.Succeeded);
        (await host.Storage.GetAttemptsAsync(id, ct)).Select(a => (a.Number, a.Outcome, a.ExceptionType))
            .ShouldBe([(1, AttemptOutcome.Failed, "System.InvalidOperationException"), (2, AttemptOutcome.Succeeded, null)]);
    }

    [Fact]
    public async Task A_graceful_stop_releases_a_claim_the_node_never_received()
    {
        var lost = 0;
        var (host, _) = await StartAsync(
            cronlyn => cronlyn.AddHourlyJob(),
            (name, args, next) => name == nameof(IJobStorage.AcquireBatchAsync) ? LoseFirstClaimAsync((Task<IReadOnlyList<JobLease>>)next()!) : next());
        await using var disposeHost = host;
        var ct = TestContext.Current.CancellationToken;

        var id = await host.Jobs.EnqueueAsync<Hourly>(cancellationToken: ct);
        await host.Clock.UntilAsync(() => Task.FromResult(Volatile.Read(ref lost) == 1), "the claim committed and its answer was lost");
        (await host.Storage.GetJobAsync(id, ct))!.State.ShouldBe(JobState.Running);

        await host.Host.StopAsync(ct);

        (await host.Storage.GetJobAsync(id, ct))!.State.ShouldBe(JobState.Enqueued);
        (await host.Storage.GetAttemptsAsync(id, ct)).Select(a => a.Outcome).ShouldBe([AttemptOutcome.Released]);

        async Task<IReadOnlyList<JobLease>> LoseFirstClaimAsync(Task<IReadOnlyList<JobLease>> claim)
        {
            var leases = await claim;
            return leases.Count > 0 && Interlocked.Increment(ref lost) == 1 ? throw new IOException("connection reset at commit") : leases;
        }
    }

    [Fact]
    public async Task A_disposed_object_inside_a_cycle_does_not_stop_a_live_node()
    {
        var thrown = 0;
        var (host, logs) = await StartAsync(
            cronlyn => cronlyn.AddHourlyJob(),
            (name, args, next) => name == nameof(IJobStorage.PromoteDueJobsAsync) && Interlocked.Increment(ref thrown) == 1
                ? Fail<int>(new ObjectDisposedException("a pooled connection"))
                : next());
        await using var disposeHost = host;
        var ct = TestContext.Current.CancellationToken;
        await host.Clock.UntilAsync(() => Task.FromResult(logs.Events.Contains("CycleFailed")), "the failed cycle is logged");

        var id = await host.Jobs.EnqueueAsync<Hourly>(cancellationToken: ct);

        await host.Clock.UntilAsync(async () => (await host.Storage.GetJobAsync(id, ct))?.State == JobState.Succeeded, "the node still runs jobs");
    }

    [Fact]
    public async Task A_node_keeps_heartbeating_while_a_long_purge_holds_its_cycle()
    {
        var purge = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var purging = 0;
        var heartbeats = new ConcurrentQueue<DateTimeOffset>();
        var (host, _) = await StartAsync(cronlyn => cronlyn.AddHourlyJob(), (name, args, next) =>
        {
            if (name == nameof(IJobStorage.PurgeFinishedJobsAsync))
            {
                Interlocked.Exchange(ref purging, 1);
                return AfterAsync((Task<int>)next()!, purge.Task);
            }

            if (name == nameof(IJobStorage.HeartbeatAsync))
            {
                heartbeats.Enqueue((DateTimeOffset)args[1]!);
            }

            return next();
        });
        await using var disposeHost = host;
        try
        {
            await host.Clock.UntilAsync(() => Task.FromResult(Volatile.Read(ref purging) == 1), "the first cycle purges");

            // The purge holds the cycle for a whole NodeTimeout: the node is never silent for more than a quarter of it.
            for (var quarter = 1; quarter <= 4; quarter++)
            {
                var at = TestHost.Start.AddSeconds(15 * quarter);
                host.Clock.Advance(TimeSpan.FromSeconds(15));
                await host.Clock.UntilAsync(() => Task.FromResult(heartbeats.Contains(at)), $"the node heartbeats at {at:T}");
            }
        }
        finally
        {
            purge.TrySetResult(true);
        }

        (await host.Storage.GetNodesAsync(TestContext.Current.CancellationToken)).ShouldHaveSingleItem().LastHeartbeatAt.ShouldBe(TestHost.Start.AddSeconds(60));
    }

    [Fact]
    public async Task A_heartbeat_the_timer_wrote_at_the_same_instant_does_not_stop_the_cycle_checking_the_other_nodes()
    {
        // Regression for #205: the cycle skipped the dead-node check whenever the timer had just written the heartbeat, so with the clock
        // frozen a crashed node's jobs were never released.
        var purge = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var purging = 0;
        var heartbeats = new ConcurrentQueue<DateTimeOffset>();
        var checks = 0;
        var (host, _) = await StartAsync(cronlyn => cronlyn.AddHourlyJob(), (name, args, next) =>
        {
            switch (name)
            {
                case nameof(IJobStorage.PurgeFinishedJobsAsync):
                    Interlocked.Exchange(ref purging, 1);
                    return AfterAsync((Task<int>)next()!, purge.Task);
                case nameof(IJobStorage.GetHeartbeatsAsync):
                    Interlocked.Increment(ref checks);
                    break;
                case nameof(IJobStorage.HeartbeatAsync):
                    heartbeats.Enqueue((DateTimeOffset)args[1]!);
                    break;
            }

            return next();
        });
        await using var disposeHost = host;
        var ct = TestContext.Current.CancellationToken;
        try
        {
            await host.Clock.UntilAsync(() => Task.FromResult(Volatile.Read(ref purging) == 1), "the first cycle purges");
            Volatile.Read(ref checks).ShouldBe(1); // that cycle's own check, at the start

            // While the purge holds the cycle, only the timer heartbeats: every 15 seconds, the last one at 60 s.
            for (var quarter = 1; quarter <= 4; quarter++)
            {
                var due = TestHost.Start.AddSeconds(15 * quarter);
                host.Clock.Advance(TimeSpan.FromSeconds(15));
                await host.Clock.UntilAsync(() => Task.FromResult(heartbeats.Contains(due)), $"the timer heartbeats at {due:T}");
            }
        }
        finally
        {
            purge.TrySetResult(true);
        }

        // The cycle resumes at 60 s, the instant the timer just wrote: its own heartbeat is a no-op, its dead-node check is not.
        await host.Host.Services.GetRequiredService<CronlynHostedService>().WaitUntilIdleAsync(_ => true, ct);

        Volatile.Read(ref checks).ShouldBe(2);
    }

    [Fact]
    public async Task The_dead_node_check_runs_once_per_poll_interval_however_many_cycles_run()
    {
        var (checks, claims) = (0, 0);
        var (host, _) = await StartAsync(cronlyn => cronlyn.AddHourlyJob(), (name, _, next) =>
        {
            switch (name)
            {
                case nameof(IJobStorage.GetHeartbeatsAsync):
                    Interlocked.Increment(ref checks);
                    break;
                case nameof(IJobStorage.AcquireBatchAsync):
                    Interlocked.Increment(ref claims); // one per cycle at least
                    break;
            }

            return next();
        });
        await using var disposeHost = host;
        var ct = TestContext.Current.CancellationToken;
        var engine = host.Host.Services.GetRequiredService<CronlynHostedService>();
        await engine.WaitUntilIdleAsync(_ => true, ct);

        var before = Volatile.Read(ref claims);
        for (var i = 0; i < 3; i++)
        {
            var id = await host.Jobs.EnqueueAsync<Hourly>(cancellationToken: ct);
            await host.Clock.UntilAsync(async () => (await host.Storage.GetJobAsync(id, ct))?.State == JobState.Succeeded, "a cycle ran the job, the clock still");
            await engine.WaitUntilIdleAsync(_ => true, ct);
        }

        (Volatile.Read(ref claims) - before).ShouldBeGreaterThanOrEqualTo(3);
        Volatile.Read(ref checks).ShouldBe(1);

        host.Clock.Advance(Poll);
        await engine.WaitUntilIdleAsync(_ => true, ct); // runs a cycle itself: the loop may not wait on the clock yet when it moves
        Volatile.Read(ref checks).ShouldBe(2);
    }

    [Fact]
    public async Task A_lost_claim_is_released_after_half_of_a_node_timeout_that_is_not_the_default()
    {
        var lost = 0;
        var (host, _) = await StartAsync(
            cronlyn =>
            {
                cronlyn.NodeTimeout = TimeSpan.FromSeconds(20);
                cronlyn.AddHourlyJob();
            },
            (name, _, next) => name == nameof(IJobStorage.AcquireBatchAsync) ? LoseFirstClaimAsync((Task<IReadOnlyList<JobLease>>)next()!) : next());
        await using var disposeHost = host;
        var ct = TestContext.Current.CancellationToken;
        var engine = host.Host.Services.GetRequiredService<CronlynHostedService>();
        await engine.WaitUntilIdleAsync(_ => true, ct); // the node's first check, at the start, is over: the next one is due at 10 s

        var id = await host.Jobs.EnqueueAsync<Hourly>(cancellationToken: ct);
        await host.Clock.UntilAsync(() => Task.FromResult(Volatile.Read(ref lost) == 1), "the claim is lost");
        for (var second = 1; second <= 9; second++)
        {
            host.Clock.Advance(Poll);
            await engine.WaitUntilIdleAsync(_ => true, ct);
        }

        (await host.Storage.GetJobAsync(id, ct))!.State.ShouldBe(JobState.Running);

        host.Clock.Advance(Poll);
        await engine.WaitUntilIdleAsync(_ => true, ct); // runs a cycle itself: the loop may not wait on the clock yet when it moves
        await host.Clock.UntilAsync(async () => (await host.Storage.GetJobAsync(id, ct))?.State == JobState.Succeeded, "the released job runs again");
        (await host.Storage.GetAttemptsAsync(id, ct)).Select(a => (a.Outcome, a.FinishedAt))
            .ShouldBe([(AttemptOutcome.Released, TestHost.Start.AddSeconds(10)), (AttemptOutcome.Succeeded, TestHost.Start.AddSeconds(10))]);

        async Task<IReadOnlyList<JobLease>> LoseFirstClaimAsync(Task<IReadOnlyList<JobLease>> claim)
        {
            var leases = await claim;
            return leases.Count > 0 && Interlocked.CompareExchange(ref lost, 1, 0) == 0 ? [] : leases;
        }
    }

    [Fact]
    public async Task A_node_whose_clock_jumped_past_the_node_timeout_does_not_mark_the_others_dead()
    {
        // A node that was itself silent (a long pause, a clock jump) cannot tell whether the others were: whichever of the cycle and the
        // timer writes its first heartbeat after the jump, the node observes the others for a whole node timeout again before it judges them.
        var (host, _) = await StartAsync(cronlyn => cronlyn.AddHourlyJob(), (_, _, next) => next());
        await using var disposeHost = host;
        var ct = TestContext.Current.CancellationToken;
        var engine = host.Host.Services.GetRequiredService<CronlynHostedService>();
        await engine.WaitUntilIdleAsync(_ => true, ct);
        var peerJob = await SeedGhostAsync(host.Storage, TestHost.Start, ct); // alive at the start, silent only because the clock jumps
        host.Clock.Advance(Poll);
        await engine.WaitUntilIdleAsync(_ => true, ct); // the node reads the peer's heartbeat once before the jump

        host.Clock.Advance(TimeSpan.FromSeconds(61));
        await host.Clock.UntilAsync(
            async () => (await host.Storage.GetNodesAsync(ct)).Any(n => n.NodeId != "ghost" && n.LastHeartbeatAt == TestHost.Start.AddSeconds(62)),
            "the node heartbeats after the jump");
        await engine.WaitUntilIdleAsync(_ => true, ct);

        for (var second = 1; second <= 60; second++)
        {
            host.Clock.Advance(Poll);
            await engine.WaitUntilIdleAsync(_ => true, ct);
        }

        (await host.Storage.GetJobAsync(peerJob, ct))!.State.ShouldBe(JobState.Running);
        (await host.Storage.GetNodesAsync(ct)).Single(n => n.NodeId == "ghost").Status.ShouldBe(NodeStatus.Active);

        host.Clock.Advance(Poll); // more than a node timeout after the jump, and still nothing from it
        await engine.WaitUntilIdleAsync(_ => true, ct);
        (await host.Storage.GetJobAsync(peerJob, ct))!.State.ShouldBe(JobState.Enqueued);
        (await host.Storage.GetNodesAsync(ct)).Single(n => n.NodeId == "ghost").Status.ShouldBe(NodeStatus.Dead);
    }

    [Fact]
    public async Task A_node_whose_clock_is_set_back_keeps_sending_heartbeats()
    {
        var (host, _) = await StartAsync(cronlyn => cronlyn.AddHourlyJob(), (_, _, next) => next());
        await using var disposeHost = host;
        var ct = TestContext.Current.CancellationToken;
        var engine = host.Host.Services.GetRequiredService<CronlynHostedService>();
        await engine.WaitUntilIdleAsync(_ => true, ct);

        host.Clock.AdjustTime(TestHost.Start.AddMinutes(-5));
        host.Clock.Advance(Poll);
        await engine.WaitUntilIdleAsync(_ => true, ct);

        // Until its clock caught up it would otherwise stay silent, and the others would run its jobs a second time.
        (await host.Storage.GetNodesAsync(ct)).ShouldHaveSingleItem().LastHeartbeatAt.ShouldBe(TestHost.Start.AddMinutes(-5) + Poll);
    }

    [Fact]
    public async Task A_completion_the_storage_keeps_refusing_is_recorded_without_its_follow_up_jobs()
    {
        var refusals = new ConcurrentQueue<int>(); // the number of timers on the clock at each refusal
        TestClock? clock = null;
        var (host, logs) = await StartAsync(
            cronlyn => cronlyn.AddHourlyJob(),
            (name, args, next) =>
            {
                if (name == nameof(IJobStorage.CompleteAttemptAsync) && args[1] is AttemptCompletion { FollowUpJobs.Count: > 0 })
                {
                    refusals.Enqueue(clock!.Timers.Count);
                    return Fail<bool>(new InvalidOperationException("the follow-up job is refused"));
                }

                return next();
            });
        await using var disposeHost = host;
        clock = host.Clock;
        var ct = TestContext.Current.CancellationToken;

        var id = await host.Jobs.Chain().Then<Hourly>().Then<Hourly>().EnqueueAsync(ct);

        // Refused three times while the storage still answers reads (retried after 1, 2 and 4 seconds): then stored without the child.
        for (var refusal = 0; refusal < 3; refusal++)
        {
            var delay = TimeSpan.FromSeconds(1 << refusal);
            await host.Clock.UntilAsync(() => Task.FromResult(refusals.Count > refusal), $"refusal {refusal + 1}");
            var before = refusals.ElementAt(refusal);
            await host.Clock.UntilAsync(() => Task.FromResult(host.Clock.Timers.Skip(before).Any(t => t.Due == delay && t.IsPending)), $"the retry in {delay}");
            host.Clock.Advance(delay);
        }

        await host.Clock.UntilAsync(async () => (await host.Storage.GetJobAsync(id, ct))?.State == JobState.Succeeded, "the outcome is stored");
        refusals.Count.ShouldBe(3);
        (await host.Storage.CountJobsAsync(new JobQuery { JobName = "hourly" }, ct)).ShouldBe(1);
        logs.Events.ShouldContain("FollowUpJobsDropped");
    }

    [Fact]
    public async Task A_stop_with_the_storage_down_logs_the_forced_release_and_returns()
    {
        var probe = new Probe();
        var down = 0;
        var (host, logs) = await StartAsync(
            cronlyn => cronlyn.AddHangsJob(),
            (name, args, next) => Volatile.Read(ref down) == 1 ? Fail(name) : next(),
            services =>
            {
                services.AddSingleton(probe);
                services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(7));
            });
        await using var disposeHost = host;
        var ct = TestContext.Current.CancellationToken;
        var engine = host.Host.Services.GetRequiredService<CronlynHostedService>();
        try
        {
            var id = await host.Jobs.EnqueueAsync<Hangs>(cancellationToken: ct);
            await probe.Started.Task.WaitAsync(ct);
            Volatile.Write(ref down, 1);

            // The job ignores its token: once the grace period is over and the host stops waiting, it is released by force, which fails.
            using var hostGivesUp = new CancellationTokenSource();
            var stop = engine.StopAsync(hostGivesUp.Token);
            await host.Clock.TimerAsync(t => t.Due == TimeSpan.FromSeconds(7) && t.IsPending, "the grace period");
            host.Clock.Advance(TimeSpan.FromSeconds(7));
            await hostGivesUp.CancelAsync();

            await Should.NotThrowAsync(stop.WaitAsync(ct));
            logs.Events.ShouldContain("NodeStopNotRecorded");

            // Neither released nor stopped: the job is left to the other nodes, which release the jobs of a node that went silent.
            Volatile.Write(ref down, 0);
            (await host.Storage.GetJobAsync(id, ct))!.State.ShouldBe(JobState.Running);
            (await host.Storage.GetNodesAsync(ct)).ShouldHaveSingleItem().Status.ShouldBe(NodeStatus.Active);
        }
        finally
        {
            probe.Release.TrySetResult();
        }

        static object? Fail(string name) => name switch
        {
            nameof(IJobStorage.CompleteAttemptAsync) => Fail<bool>(new IOException("storage unavailable")),
            nameof(IJobStorage.QueryJobsAsync) => Fail<Page<JobExecution>>(new IOException("storage unavailable")),
            _ => Task.FromException(new IOException("storage unavailable")),
        };
    }

    [Fact]
    public async Task The_retries_of_an_outcome_stay_out_of_the_runs_own_log()
    {
        var completions = 0;
        var (host, logs) = await StartAsync(
            cronlyn => cronlyn.AddHourlyJob(),
            (name, args, next) => name == nameof(IJobStorage.CompleteAttemptAsync) && Interlocked.Increment(ref completions) == 1
                ? Fail<bool>(new IOException("storage unavailable"))
                : next());
        await using var disposeHost = host;
        var ct = TestContext.Current.CancellationToken;

        var id = await host.Jobs.EnqueueAsync<Hourly>(cancellationToken: ct);
        await host.Clock.UntilAsync(() => Task.FromResult(logs.Events.Contains("OutcomeNotRecorded")), "the node retries the outcome in a second");
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        await host.Clock.UntilAsync(async () => (await host.Storage.GetJobAsync(id, ct))?.State == JobState.Succeeded, "the outcome is stored");

        (await host.Storage.GetLogsAsync(id, cancellationToken: ct)).ShouldNotContain(e => e.Message.StartsWith("Could not record the outcome", StringComparison.Ordinal));
    }

    /// <summary>A node with in-memory storage seen through <paramref name="around"/>; every storage call pulses the clock when it starts and ends.</summary>
    private static async Task<(TestHost Host, LogRecorder Logs)> StartAsync(
        Action<CronlynBuilder> jobs, Func<string, object?[], Func<object?>, object?> around, Action<IServiceCollection>? services = null)
    {
        var logs = new LogRecorder();
        var host = await TestHost.StartAsync(jobs, s =>
        {
            var clock = (TestClock)s.Single(d => d.ServiceType == typeof(TimeProvider)).ImplementationInstance!;
            logs.Logged = clock.Pulse;
            s.AddSingleton<ILoggerProvider>(logs);
            s.AddSingleton<IJobStorage>(sp =>
            {
                var inner = ActivatorUtilities.CreateInstance<InMemoryJobStorage>(sp);
                return StorageProxy.Create(inner, (method, args) =>
                {
                    var result = around(method.Name, args, () => method.Invoke(inner, args));
                    if (result is Task task)
                    {
                        _ = task.ContinueWith(_ => clock.Pulse(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    }

                    clock.Pulse();
                    return result;
                });
            });
            services?.Invoke(s);
        });
        return (host, logs);
    }

    private static Task<T> Fail<T>(Exception exception) => Task.FromException<T>(exception);

    /// <summary>Another node, "ghost", last heard from at <paramref name="heartbeatAt"/>, running a job no node here can claim.</summary>
    private static async Task<JobId> SeedGhostAsync(IJobStorage storage, DateTimeOffset heartbeatAt, CancellationToken ct)
    {
        var job = new NewJob { Id = JobId.New(TimeProvider.System), JobName = "ghost-only", State = JobState.Enqueued, CreatedAt = heartbeatAt, DueAt = heartbeatAt };
        await storage.EnqueueAsync(job, ct);
        await storage.HeartbeatAsync(new NodeInfo { NodeId = "ghost" }, heartbeatAt, ct);
        (await storage.TryAcquireAsync(new AcquireRequest { NodeId = "ghost", Queues = ["default"], JobNames = ["ghost-only"], Now = heartbeatAt }, ct)).ShouldNotBeNull();
        return job.Id;
    }

    private static async Task<T> AfterAsync<T>(Task<T> call, Task gate)
    {
        var result = await call;
        await gate;
        return result;
    }

    public sealed class Probe
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    [Fact]
    public async Task An_outcome_whose_log_lines_the_storage_keeps_refusing_is_recorded_without_them()
    {
        // The storage answers reads and stores outcomes, but refuses every log line (each failed try even adds its own line to the run's log).
        var (host, logs) = await StartAsync(
            cronlyn => cronlyn.AddFlakyJob(job => job.Retry = RetryPolicy.Exponential(1, TimeSpan.Zero)),
            (name, args, next) => name == nameof(IJobStorage.AppendLogsAsync) ? Task.FromException(new InvalidOperationException("the log table is read-only")) : next());
        await using var disposeHost = host;
        var ct = TestContext.Current.CancellationToken;

        var id = await host.Jobs.EnqueueAsync<Flaky>(new Ticket("x", level: 9), cancellationToken: ct);

        // Refused three times (retried after 1, 2 and 4 seconds): then the outcome is written without its log lines.
        for (var refusal = 0; refusal < 3; refusal++)
        {
            await host.Clock.UntilAsync(() => Task.FromResult(logs.Events.Count(e => e == "OutcomeNotRecorded") > refusal), $"refusal {refusal + 1}");
            host.Clock.Advance(TimeSpan.FromSeconds(1 << refusal));
        }

        await host.Clock.UntilAsync(async () => (await host.Storage.GetJobAsync(id, ct))?.State == JobState.DeadLettered, "the outcome is stored");
        logs.Events.Count(e => e == "OutcomeNotRecorded").ShouldBe(3);
        logs.Events.ShouldContain("ExecutionLogsDropped");
        (await host.Storage.GetAttemptsAsync(id, ct)).ShouldHaveSingleItem().ExceptionType.ShouldBe("System.InvalidOperationException");
    }
}

/// <summary>Tells the probe it started, then waits for the test whatever its token says, as a job stuck in a call would.</summary>
[CronlynJob("hangs")]
public sealed class Hangs(NodeLifecycleTests.Probe probe) : IJob
{
    public async Task ExecuteAsync(JobContext context, CancellationToken cancellationToken)
    {
        probe.Started.TrySetResult();
        await probe.Release.Task;
    }
}

/// <summary>Fails its first attempt; later attempts tell the probe they started, then wait for the test.</summary>
[CronlynJob("fails-then-waits")]
public sealed class FailsThenWaits(NodeLifecycleTests.Probe probe) : IJob
{
    public async Task ExecuteAsync(JobContext context, CancellationToken cancellationToken)
    {
        if (context.Attempt == 1)
        {
            throw new InvalidOperationException("first attempt");
        }

        probe.Started.TrySetResult();
        await probe.Release.Task.WaitAsync(cancellationToken);
    }
}
