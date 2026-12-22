using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;
using Cronlyn.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Cronlyn.Engine;

/// <summary>
/// The node: seeds recurring jobs, heartbeats, creates occurrences, claims and runs jobs, releases dead nodes' jobs, cleans up.
/// Registered as a singleton in every mode, and as a hosted service only outside client mode, so a client never runs or removes anything.
/// </summary>
/// <remarks>
/// All work happens in cycles serialized by one lock. A cycle runs every <see cref="PollInterval"/> of <see cref="TimeProvider"/> time,
/// whenever this node enqueues or finishes a job, and on every <see cref="WaitUntilIdleAsync"/> call; nothing depends on the wall clock,
/// so a <c>FakeTimeProvider</c> drives the node deterministically, including clock jumps over many periods.
/// </remarks>
[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "Its SemaphoreSlim and CancellationTokenSource never allocate a wait handle or timer; the node lives as long as the host.")]
internal sealed partial class CronlynHostedService(
    IServiceScopeFactory scopes,
    JobRegistry registry,
    CronlynBuilder options,
    TimeProvider timeProvider,
    ILogger<CronlynHostedService> logger,
    IServiceProvider services,
    SecretRedactor redactor,
    JobEvents events,
    Throughput throughput,
    AlertMonitor alerts,
    RecurringEngine recurring) : IHostedService, ICronlynNode
{
    internal static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

    /// <summary>How many times a storage that still answers reads may refuse an outcome before it is saved without its follow-up jobs.</summary>
    private const int MaxRefusals = 3;
    private static readonly TimeSpan QueueDepthInterval = TimeSpan.FromSeconds(15);
    private static readonly JobState[] PurgedStates = [JobState.Succeeded, JobState.Skipped, JobState.Expired, JobState.Cancelled];

    private readonly ConcurrentDictionary<JobId, RunningJob> _running = new();
    private int _finishedJobs; // counted before a job leaves _running, so WaitUntilIdleAsync sees every job that finished during its cycle
    private readonly SemaphoreSlim _cycleLock = new(1, 1);
    private readonly SemaphoreSlim _heartbeatLock = new(1, 1);
    private ITimer? _heartbeatTimer;
    private readonly CancellationTokenSource _stopLoop = new();
    private TaskCompletionSource _wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource _attemptEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? _loop;
    private Task? _stop;
    private volatile bool _started;
    private volatile bool _stopping;
    private volatile bool _stopRequested;
    private CancellationTokenSource? _stopToken; // cancelled by the token of any StopAsync caller, so a later host shutdown can cut a stop an earlier caller started
    private bool _seeded;
    private DateTimeOffset _startedAt;
    private DateTimeOffset? _lastHeartbeat;
    private DateTimeOffset _nextPurge = DateTimeOffset.MinValue;
    private DateTimeOffset _nextQueueDepth = DateTimeOffset.MinValue;
    private DateTimeOffset _nextOrphanCheck = DateTimeOffset.MinValue;
    private DateTimeOffset _nextDeadNodeCheck = DateTimeOffset.MinValue;

    // The last heartbeat of each other active node, and when this node first read it, on its own monotonic clock. Clocks of two machines can
    // differ by more than the node timeout, so a heartbeat is only ever compared with the one read before, never with the time here (#219).
    private Dictionary<string, (DateTimeOffset Heartbeat, long Since)> _heartbeats = [with(StringComparer.Ordinal)];

    // 1: the node was itself silent before its last heartbeat, whoever wrote it (the cycle or the timer), through a long pause, a storage
    // outage or a test clock jump. It cannot tell whether the others were, so it starts observing them again.
    private int _wasSilent;

    // When the loop's next cycle runs the time-driven work (occurrences, promotion, expiry, purge); until then a woken cycle only claims.
    // The claim reads due Scheduled jobs and leaves expired ones out by itself, so that work changes what the dashboard shows, not what runs:
    // once per PollInterval is enough, and an enqueue wakes the node to a claim alone.
    private DateTimeOffset _nextFullCycle = DateTimeOffset.MinValue;

    // 1: the next cycle is a full one whatever the time. Set when a run of a recurring job ends.
    private int _fullCycleRequested;

    // The queues to claim from, paused ones left out: read at each full cycle (the docs promise a pause holds on every node within a poll
    // interval), or at once after a pause or resume in this process. Null: read them at the next cycle.
    private volatile IReadOnlyList<string>? _activeQueues;
    private IReadOnlyDictionary<(string Job, string Queue), long> _queueDepth = new Dictionary<(string, string), long>();

    private readonly string[] _queues = [.. QueuePauses.Known(options, registry).Where(q => options.Node.Queues?.Contains(q, StringComparer.Ordinal) ?? true)];

    private readonly string[] _jobNames = [.. registry.All.Select(j => j.Name)];

    private readonly Dictionary<string, ConcurrencyLimit> _limits = registry.All
        .Where(j => j.Options.MaxConcurrency is not null || j.Options.MaxConcurrencyPerKey is not null)
        .ToDictionary(j => j.Name, j => new ConcurrencyLimit(j.Options.MaxConcurrency, j.Options.MaxConcurrencyPerKey), StringComparer.Ordinal);

    /// <inheritdoc />
    public string NodeId => options.Node.Name;

    /// <inheritdoc />
    public bool IsRunning => _started && !_stopRequested;

    /// <summary>True once shutdown began: the node picks up no new job.</summary>
    internal bool IsStopping => _stopping;

    internal IEnumerable<KeyValuePair<(string Job, string Queue), long>> QueueDepth => _queueDepth;

    /// <summary>The Enqueued jobs per job name and queue, with their oldest due time, as read at the last queue-depth refresh.</summary>
    internal IReadOnlyList<QueueBacklog> Backlog { get; private set; } = [];

    /// <summary>The node's current time, for the gauges computed when observed.</summary>
    internal DateTimeOffset Now => timeProvider.GetUtcNow();

    internal JobEvents Events => events;

    internal Throughput Throughput => throughput;

    internal AlertMonitor Alerts => alerts;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        lock (_stopLoop)
        {
            if (_stop is not null)
            {
                return; // ICronlynNode.StopAsync came first: this node never claims a job
            }
        }

        recurring.LoadDeclarations(); // an invalid declaration or calendar fails the start
        ResultDelivery.CheckClients(services, registry); // so does the client of a job that sends its result
        FileTriggers.CheckFolders(registry); // and the missing folder of a job that runs on files
        if (registry.All.FirstOrDefault(j => j.Options.Retention <= TimeSpan.Zero) is { } keepsNothing) // and the retention of a job that keeps nothing
        {
            throw new InvalidOperationException($"{keepsNothing.Name}: Retention must be more than zero");
        }

        if (options.Node.Queues is { Count: 0 })
        {
            throw new InvalidOperationException(
                "cronlyn.Node.Queues is empty: this node would claim no job. Leave it null to claim every queue, or use AddCronlynClient for an application that runs no job.");
        }

        _startedAt = timeProvider.GetUtcNow();
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var storage = scope.ServiceProvider.GetRequiredService<IJobStorage>();
            await TrySeedAsync(storage, cancellationToken);

            // Registers the node before StartAsync returns, so a started node is listed (and not diagnosed as "no live node") before its loop's
            // first cycle. The loop's own heartbeat keeps its schedule; this one writes the same values.
            await storage.HeartbeatAsync(
                new NodeInfo { NodeId = NodeId, Roles = options.Node.Roles, Queues = options.Node.Queues, StartedAt = _startedAt, LastHeartbeatAt = _startedAt }, _startedAt, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Log.SeedFailed(logger, redactor.ForLogs(exception));
        }

        var stoppedDuringStart = false;
        lock (_stopLoop)
        {
            if (_stop is not null)
            {
                stoppedDuringStart = true; // StopAsync ran while the storage answered: the node does not start, but it was registered above
            }
            else
            {
                _started = true;
            }
        }

        if (stoppedDuringStart)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<IJobStorage>().StopNodeAsync(NodeId, timeProvider.GetUtcNow(), CancellationToken.None);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                Log.NodeStopNotRecorded(logger, redactor.ForLogs(exception), NodeId);
            }

            return;
        }

        CronlynTelemetry.Nodes[this] = 0;
        using (ExecutionContext.SuppressFlow())
        {
            _loop = Task.Run(LoopAsync, CancellationToken.None);
            _heartbeatTimer = timeProvider.CreateTimer(static node => ((CronlynHostedService)node!).OnHeartbeatTimer(), this, options.NodeTimeout / 4, Timeout.InfiniteTimeSpan);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        lock (_stopLoop)
        {
            _stopRequested = true;
            _stopToken ??= new CancellationTokenSource();
            if (cancellationToken.CanBeCanceled)
            {
                cancellationToken.Register(static source => ((CancellationTokenSource)source!).Cancel(), _stopToken);
            }

            return _stop ??= _started ? StopCoreAsync(_stopToken.Token) : Task.CompletedTask;
        }
    }

    /// <summary>Wakes the node so it runs a cycle now (a job was enqueued or finished).</summary>
    internal void Wake() => Volatile.Read(ref _wake).TrySetResult();

    /// <summary>Makes the next cycle read which queues are paused: a queue was paused or resumed in this process.</summary>
    internal void ForgetQueuePauses() => _activeQueues = null;

    /// <summary>Completes once the next attempt run by this node ends, its outcome stored: lets a wait on a job read it again at once.</summary>
    internal Task AttemptEnded => Volatile.Read(ref _attemptEnded).Task;

    /// <summary>Signals cancellation to the runs of a recurring job on this node: its new occurrence cancels the previous ones (<see cref="OverlapPolicy.CancelPrevious"/>).</summary>
    private void CancelRecurringLocal(string recurringJobName)
    {
        foreach (var running in _running.Values.Where(r => r.Lease.Job.RecurringJobName == recurringJobName))
        {
            RunningJob.TryCancel(running.Cancel);
        }
    }

    /// <summary>Signals the token of a job running on this node, if it is.</summary>
    internal void CancelLocal(JobId jobId)
    {
        if (_running.TryGetValue(jobId, out var running))
        {
            RunningJob.TryCancel(running.Cancel);
        }
    }

    /// <summary>
    /// Runs cycles until no job is claimable and every job running on this node has finished. Returns whether anything was claimed or finished.
    /// </summary>
    /// <param name="isBlocked">Tests only: running jobs for which this returns true (waiting on something the test controls) do not keep the node busy.</param>
    /// <param name="cancellationToken">Stops waiting.</param>
    internal async Task<bool> WaitUntilIdleAsync(Func<JobId, bool>? isBlocked, CancellationToken cancellationToken)
    {
        var didWork = false;
        while (_started && !_stopping)
        {
            // A job that finishes during the cycle can make work due after the cycle looked for it (the next catch-up occurrence of a
            // recurring job, counted as pending a moment before): the node is idle only after a cycle during which no job finished.
            var finished = Volatile.Read(ref _finishedJobs);
            var claimed = await RunCycleAsync(full: true, cancellationToken);
            var pending = _running.Values.Where(r => isBlocked is null || !isBlocked(r.Lease.Job.Id)).Select(r => r.Task!).ToArray();
            if (!claimed && pending.Length == 0 && Volatile.Read(ref _finishedJobs) == finished)
            {
                break;
            }

            didWork = true;
            if (pending.Length > 0)
            {
                var any = Task.WhenAny(pending);
                // A pending job may start waiting on the test instead of finishing: look again shortly.
                await (isBlocked is null ? any : Task.WhenAny(any, Task.Delay(5, cancellationToken))).WaitAsync(cancellationToken);
            }
        }

        return didWork;
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "A failed cycle is logged and the next one retries; the node must keep running whatever storage or a job throws.")]
    [SuppressMessage("Performance", "CA1849:Call async methods when in an async method", Justification = "Cancel only stops this cycle's poll delay; CancelAsync would add a thread hop to every cycle of the loop.")]
    [SuppressMessage("Usage", "VSTHRD103:Call async methods when in an async method", Justification = "Cancel only stops this cycle's poll delay; CancelAsync would add a thread hop to every cycle of the loop.")]
    private async Task LoopAsync()
    {
        while (!_stopLoop.IsCancellationRequested)
        {
            var wake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref _wake, wake);
            try
            {
                var full = Interlocked.Exchange(ref _fullCycleRequested, 0) == 1 || timeProvider.GetUtcNow() >= _nextFullCycle;
                await RunCycleAsync(full, _stopLoop.Token);
            }
            catch (OperationCanceledException) when (_stopLoop.IsCancellationRequested)
            {
                return;
            }
            catch (ObjectDisposedException) when (ScopesDisposed())
            {
                // The host was disposed without a graceful stop (a crash): stop heartbeating, so other nodes mark this one dead. Any other
                // disposed object (a pooled connection, a job's own resource) is a failed cycle like another: logged below, and the loop goes on.
                _started = false;
                _heartbeatTimer?.Dispose();
                return;
            }
            catch (Exception exception)
            {
                Log.CycleFailed(logger, redactor.ForLogs(exception), NodeId);
            }

            using var delay = CancellationTokenSource.CreateLinkedTokenSource(_stopLoop.Token);
            var poll = Task.Delay(PollInterval, timeProvider, delay.Token);
            await Task.WhenAny(wake.Task, poll);
            delay.Cancel();
        }
    }

    /// <summary>One cycle. Returns whether a job was claimed, or recurring occurrences are still due for the next cycle.</summary>
    /// <param name="full">False for a cycle that only claims (see <see cref="_nextFullCycle"/>); a full one also runs the time-driven work.</param>
    /// <param name="cancellationToken">Stops the cycle.</param>
    private async Task<bool> RunCycleAsync(bool full, CancellationToken cancellationToken)
    {
        await _cycleLock.WaitAsync(cancellationToken);
        try
        {
            Activity.Current = null; // jobs created here must not link to whatever trace called WaitUntilIdleAsync
            await using var scope = scopes.CreateAsyncScope();
            var storage = scope.ServiceProvider.GetRequiredService<IJobStorage>();
            var now = timeProvider.GetUtcNow();

            await TrySeedAsync(storage, cancellationToken);

            await HeartbeatAsync(storage, now, cancellationToken);
            foreach (var running in _running.Values)
            {
                await running.Sink.FlushAsync(storage, cancellationToken);
            }

            if (_stopping)
            {
                return false;
            }

            var moreDue = false;
            if (full)
            {
                _nextFullCycle = now + PollInterval;
                try
                {
                    moreDue = await recurring.RunDueAsync(scope.ServiceProvider, storage, now, _jobNames, CancelRecurringLocal, cancellationToken);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    // A failing recurring step must not stop this node from running the jobs already stored.
                    Log.RecurringFailed(logger, redactor.ForLogs(exception), NodeId);
                }

                await storage.PromoteDueJobsAsync(now, cancellationToken);
                var expired = await storage.ExpireJobsAsync(now, cancellationToken);
                if (expired.Count > 0)
                {
                    throughput.Count(JobState.Expired, now, expired.Count);
                }

                if (expired.Count > 0 && events.HasHandlers)
                {
                    foreach (var job in await storage.GetJobsAsync(expired, cancellationToken))
                    {
                        events.Raise(JobEvents.From(job, JobEventKind.Expired, now, job.Attempt));
                    }
                }

                throughput.SampleRunning(now, _running.Count);
                await throughput.FlushAsync(storage, now, cancellationToken);
                await alerts.CheckAsync(storage, now, cancellationToken);
                if (now >= _nextPurge)
                {
                    // The job types on the global retention first, so a failure of a job type's own purge cannot starve them; then one delete per distinct own retention.
                    var own = registry.All.Where(j => j.Options.Retention is not null).ToList();
                    await storage.PurgeFinishedJobsAsync(now - options.Retention, PurgedStates, null, [.. own.Select(j => j.Name)], cancellationToken);
                    foreach (var group in own.GroupBy(j => j.Options.Retention!.Value))
                    {
                        // A retention longer than the clock's range (TimeSpan.MaxValue for "forever") cuts off at the earliest date.
                        var cutoff = group.Key >= now - DateTimeOffset.MinValue ? DateTimeOffset.MinValue : now - group.Key;
                        await storage.PurgeFinishedJobsAsync(cutoff, PurgedStates, [.. group.Select(j => j.Name)], null, cancellationToken);
                    }
                    _nextPurge = now.AddDays(1);
                }
            }

            // Heartbeats keep their pace however slow acquisitions are: a cycle that claims many jobs on a loaded database can outlast
            // NodeTimeout / 2, and a node silent that long neither marks dead nodes nor, past NodeTimeout, stays alive in the others' eyes.
            // Each call claims as many jobs as there are free workers; a short batch means nothing else is claimable now.
            // ponytail: one read per queue and poll to leave paused queues out; one read for all if queues ever number in the hundreds.
            var claimed = 0;
            var queues = !full && _activeQueues is { } known ? known : _activeQueues = await QueuePauses.ActiveAsync(storage, _queues, cancellationToken);
            var request = new AcquireRequest { NodeId = NodeId, Roles = options.Node.Roles, Queues = queues, JobNames = _jobNames, Limits = _limits, Now = now };
            while (queues.Count > 0 && options.Node.Workers - _running.Count is var free and > 0 && await HeartbeatThenAsync(storage, cancellationToken))
            {
                var leases = await storage.AcquireBatchAsync(request, free, cancellationToken);
                foreach (var lease in leases)
                {
                    Start(lease);
                }

                claimed += leases.Count;
                if (leases.Count < free)
                {
                    break;
                }
            }

            if (now >= _nextQueueDepth)
            {
                // One read per refresh: the Enqueued jobs per job name and actual queue (EnqueueOptions.Queue included), with their oldest due time.
                var backlog = await storage.GetBacklogAsync(cancellationToken);
                var depth = registry.All.ToDictionary(j => (j.Name, j.Options.Queue ?? "default"), _ => 0L);
                foreach (var group in backlog)
                {
                    depth[(group.JobName, group.Queue)] = group.Count;
                }

                Backlog = backlog;
                _queueDepth = depth;
                _nextQueueDepth = now + QueueDepthInterval;
            }

            if (moreDue)
            {
                // A long downtime is read in chunks: the next one is read at once, not a poll later.
                Volatile.Write(ref _fullCycleRequested, 1);
                Wake();
            }

            return claimed > 0 || moreDue;
        }
        finally
        {
            _cycleLock.Release();
        }
    }

    /// <summary>Seeds the declared recurring jobs once; a failure is logged and retried on the next cycle, and never stops the node running stored jobs.</summary>
    private async Task TrySeedAsync(IJobStorage storage, CancellationToken cancellationToken)
    {
        if (_seeded)
        {
            return;
        }

        try
        {
            await alerts.RegisterAsync(storage, cancellationToken);
            await recurring.SeedAsync(storage, cancellationToken);
            _seeded = true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Log.SeedFailed(logger, redactor.ForLogs(exception));
        }
    }

    private async Task HeartbeatAsync(IJobStorage storage, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await WriteHeartbeatAsync(storage, now, PollInterval, cancellationToken);

        // Paced on its own, not on this cycle's write: the timer heartbeats outside the cycle lock, and a heartbeat it wrote at this very
        // instant made the write above a no-op. Skipping the check then left a crashed node's jobs unreleased until a later cycle (#205).
        if (now >= _nextDeadNodeCheck)
        {
            _nextDeadNodeCheck = now + PollInterval;
            await ReleaseDeadNodesAsync(storage, now, cancellationToken);
        }

        if (now >= _nextOrphanCheck)
        {
            _nextOrphanCheck = now + options.NodeTimeout / 2;
            await ReleaseOrphansAsync(storage, now, cancellationToken);
        }
    }

    /// <summary>Marks dead the nodes whose heartbeat has not changed for <see cref="CronlynBuilder.NodeTimeout"/> of this node's own time, and releases their jobs.</summary>
    private async Task ReleaseDeadNodesAsync(IJobStorage storage, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _wasSilent, 0) == 1)
        {
            _heartbeats.Clear(); // before the read below, which can fail
        }

        var heartbeats = await storage.GetHeartbeatsAsync(cancellationToken);
        var read = timeProvider.GetTimestamp();
        _heartbeats = heartbeats.Where(n => n.Key != NodeId).ToDictionary(
            n => n.Key, n => _heartbeats.TryGetValue(n.Key, out var seen) && seen.Heartbeat == n.Value ? seen : (n.Value, read), StringComparer.Ordinal);

        var silent = _heartbeats.Where(n => timeProvider.GetElapsedTime(n.Value.Since, read) > options.NodeTimeout)
            .ToDictionary(n => n.Key, n => n.Value.Heartbeat, StringComparer.Ordinal);
        if (silent.Count == 0)
        {
            return;
        }

        var released = await storage.MarkDeadNodesAsync(silent, now, cancellationToken);
        if (released.Count > 0)
        {
            Log.DeadNodeJobsReleased(logger, released.Count);
        }
    }

    /// <summary>
    /// Writes the node's heartbeat unless one was written less than <paramref name="pace"/> ago, and signals the jobs cancelled elsewhere.
    /// Records in <see cref="_wasSilent"/> that the node was itself silent before it wrote.
    /// </summary>
    private async Task WriteHeartbeatAsync(IJobStorage storage, DateTimeOffset now, TimeSpan pace, CancellationToken cancellationToken)
    {
        await _heartbeatLock.WaitAsync(cancellationToken);
        try
        {
            if (_lastHeartbeat is { } last && (now - last).Duration() < pace) // Duration: a clock set back must not silence the node until it catches up
            {
                return;
            }

            var cancelled = await storage.HeartbeatAsync(
                new NodeInfo { NodeId = NodeId, Roles = options.Node.Roles, Queues = options.Node.Queues, StartedAt = _startedAt, LastHeartbeatAt = now }, now, cancellationToken);
            foreach (var jobId in cancelled)
            {
                CancelLocal(jobId);
            }

            if (_lastHeartbeat is { } previous && now - previous > options.NodeTimeout / 2)
            {
                Interlocked.Exchange(ref _wasSilent, 1);
            }

            _lastHeartbeat = now;
        }
        finally
        {
            _heartbeatLock.Release();
        }
    }

    /// <summary>
    /// Every quarter of <see cref="CronlynBuilder.NodeTimeout"/>, outside the cycle lock: heartbeats if the cycle has not for that long. A
    /// cycle can outlast the node timeout (the daily purge of a large table, many recurring jobs, a slow claim), and a node silent that long
    /// is declared dead by the others while its jobs still run here, which would run them twice.
    /// </summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "A failed heartbeat is logged; the next one, from the timer or the cycle, retries.")]
    private void OnHeartbeatTimer()
    {
        if (!_started || _stopping)
        {
            return;
        }

        _heartbeatTimer?.Change(options.NodeTimeout / 4, Timeout.InfiniteTimeSpan); // re-armed, not periodic: a clock jump fires it once, not once per period
        _ = Task.Run(async () =>
        {
            try
            {
                // Behind the heartbeat lock, a heartbeat written meanwhile (by the cycle, or the previous tick) makes this one a no-op.
                await using var scope = scopes.CreateAsyncScope();
                await WriteHeartbeatAsync(scope.ServiceProvider.GetRequiredService<IJobStorage>(), timeProvider.GetUtcNow(), options.NodeTimeout / 4, CancellationToken.None);
            }
            catch (ObjectDisposedException) when (ScopesDisposed())
            {
                _heartbeatTimer?.Dispose();
            }
            catch (Exception exception)
            {
                Log.CycleFailed(logger, redactor.ForLogs(exception), NodeId);
            }
        });
    }

    /// <summary>True once the host's services are disposed: the host ended without a graceful stop.</summary>
    private bool ScopesDisposed()
    {
        try
        {
            scopes.CreateScope().Dispose();
            return false;
        }
        catch (ObjectDisposedException)
        {
            return true;
        }
    }

    /// <summary>
    /// Releases the jobs the storage shows Running on this node that the node is not running: a claim that committed in the storage while
    /// its answer was lost (a connection cut at commit). This node heartbeats, so the cluster would never release them otherwise.
    /// </summary>
    private async Task ReleaseOrphansAsync(IJobStorage storage, DateTimeOffset now, CancellationToken cancellationToken)
    {
        string? cursor = null;
        do
        {
            var page = await storage.QueryJobsAsync(new JobQuery { States = [JobState.Running], NodeId = NodeId, Cursor = cursor, Limit = 500 }, cancellationToken);
            foreach (var job in page.Items.Where(j => !_running.ContainsKey(j.Id)))
            {
                // Fenced on node and attempt: a job that finished since the query is left as it is.
                if (await storage.CompleteAttemptAsync(new JobLease(job, NodeId, job.Attempt), new AttemptCompletion
                {
                    Outcome = AttemptOutcome.Released,
                    NewState = JobState.Enqueued,
                    NextDueAt = now,
                    FinishedAt = now,
                    CountsTowardRetries = false,
                }, cancellationToken))
                {
                    Log.UnreceivedClaimReleased(logger, job.Id, NodeId);
                }
            }

            cursor = page.NextCursor;
        }
        while (cursor is not null);
    }

    private void Start(JobLease lease)
    {
        var running = new RunningJob(lease, new ExecutionLogSink(lease.Job.Id, lease.Attempt, timeProvider));
        // Never run the job inline in SetResult, on the node's loop: a job that blocks its thread would keep the node from starting any other.
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (ExecutionContext.SuppressFlow())
        {
            running.Task = Task.Run(async () =>
            {
                await gate.Task;
                try
                {
                    await ExecuteAsync(running);
                }
                finally
                {
                    CronlynTelemetry.Running.Add(-1, new TagList { { CronlynTelemetry.JobNameTag, lease.Job.JobName }, { CronlynTelemetry.QueueNameTag, lease.Job.Queue } });
                    Interlocked.Increment(ref _finishedJobs);
                    // This run only: a retry of the same job due at once can already be claimed and running here under the same id.
                    _running.TryRemove(KeyValuePair.Create(lease.Job.Id, running));
                    running.Dispose();
                    if (lease.Job.RecurringJobName is not null)
                    {
                        // The end of a recurring run can make the next occurrence due (a RunAll catch-up, an interval after completion).
                        Volatile.Write(ref _fullCycleRequested, 1);
                    }

                    Wake();
                    Interlocked.Exchange(ref _attemptEnded, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
                }
            });
        }

        _running[lease.Job.Id] = running;
        var tags = new TagList { { CronlynTelemetry.JobNameTag, lease.Job.JobName }, { CronlynTelemetry.QueueNameTag, lease.Job.Queue } };
        var claimedAt = lease.Job.StartedAt ?? timeProvider.GetUtcNow();
        CronlynTelemetry.StartDelay.Record(Math.Max(0, (claimedAt - lease.Job.DueAt).TotalSeconds), tags);
        CronlynTelemetry.Running.Add(1, tags);
        events.Raise(JobEvents.From(lease.Job, JobEventKind.Started, claimedAt, lease.Attempt));
        gate.SetResult();
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Whatever a job throws is its failure, recorded and retried by policy; a storage failure is retried until the outcome is saved.")]
    private async Task ExecuteAsync(RunningJob running)
    {
        var lease = running.Lease;
        var job = lease.Job;
        var definition = registry.Find(job.JobName)!;
        var tags = new TagList { { CronlynTelemetry.JobNameTag, job.JobName }, { CronlynTelemetry.QueueNameTag, job.Queue } };

        ActivityLink[]? links = null;
        if (job.Metadata.TryGetValue(JobScheduler.TraceParentKey, out var traceParent)
            && ActivityContext.TryParse(traceParent, job.Metadata.GetValueOrDefault(JobScheduler.TraceStateKey), isRemote: true, out var enqueuedFrom))
        {
            links = [new ActivityLink(enqueuedFrom)];
        }

        using var activity = CronlynTelemetry.ActivitySource.StartActivity(
            job.JobName,
            ActivityKind.Consumer,
            default(ActivityContext),
            [
                new(CronlynTelemetry.JobNameTag, job.JobName),
                new(CronlynTelemetry.QueueNameTag, job.Queue),
                new("cronlyn.job.id", job.Id.ToString()),
                new("cronlyn.job.attempt", lease.Attempt),
            ],
            links);
        using var logScope = logger.BeginScope(new JobLogScope(job.Id, job.JobName, lease.Attempt));
        ExecutionLogSink.Current = running.Sink;

        var started = timeProvider.GetTimestamp();
        using var slow = alerts.StartSlowTimer(job, job.StartedAt ?? timeProvider.GetUtcNow());
        using var timeout = definition.Options.Timeout is { } limit ? new CancellationTokenSource(limit, timeProvider) : null;
        using var token = CancellationTokenSource.CreateLinkedTokenSource(running.Cancel.Token, running.Shutdown.Token, timeout?.Token ?? CancellationToken.None);
        var payload = job.Payload;
        AttemptCompletion completion;
        JobContext? context = null;
        try
        {
            payload = MigratePayload(definition, job);
            if (definition.Options.ExecutionRateLimit is { } rateLimit)
            {
                await TakeRateLimitAsync(definition, rateLimit, payload);
            }

            string? result = null;
            var invoked = false;
            await using (var scope = scopes.CreateAsyncScope())
            {
                context = new JobContext(job.Id, job.JobName, lease.Attempt, job.Queue, scope.ServiceProvider, percent => SetProgressAsync(job.Id, percent)) { Tags = job.Tags };
                JobDelegate pipeline = async ctx =>
                {
                    invoked = true;
                    result = await definition.Invoker(scope.ServiceProvider, ctx, payload, token.Token);
                };
                foreach (var middleware in scope.ServiceProvider.GetServices<IJobMiddleware>().Reverse())
                {
                    var next = pipeline;
                    pipeline = ctx => middleware.InvokeAsync(ctx, next);
                }

                await pipeline(context);
            }

            var now = timeProvider.GetUtcNow();
            completion = invoked
                ? new AttemptCompletion
                {
                    Outcome = AttemptOutcome.Succeeded,
                    NewState = JobState.Succeeded,
                    FinishedAt = now,
                    Result = result,
                    FollowUpJobs = ResultDelivery.Create(registry, job, result, options, timeProvider) is { } delivery ? [.. Continuation(job, result), delivery] : Continuation(job, result),
                }
                : new AttemptCompletion { Outcome = AttemptOutcome.Skipped, NewState = JobState.Skipped, FinishedAt = now };
        }
        catch (Exception exception)
        {
            completion = await OnFailureAsync(running, definition, payload, exception, timeout);
            redactor.RecordException(activity, exception);
            if (completion.Outcome is AttemptOutcome.Failed or AttemptOutcome.TimedOut)
            {
                Log.AttemptFailed(logger, redactor.ForLogs(exception), job.JobName, lease.Attempt, completion.NewState);
            }
        }

        // Values the job or a middleware added for this attempt (Cronlyn.AI: model, token usage, fallback), then the run report.
        foreach (var metadata in new[] { context is null ? null : AttemptMetadata.Get(context), context is null ? null : RunReport.ToMetadata(context, redactor) })
        {
            if (metadata is not null)
            {
                completion = completion with
                {
                    AttemptMetadata = completion.AttemptMetadata is null ? metadata : new Dictionary<string, string>(metadata.Concat(completion.AttemptMetadata), StringComparer.Ordinal),
                };
            }
        }

        // Once the storage answers, the fencing check tells whether the outcome still applies (it does not if the node was declared dead
        // meanwhile and the job released).
        var (logRefusals, outcomeRefusals, withLogs, flushing) = (0, 0, true, false);
        await UntilStoredAsync(job.Id, async storage =>
        {
            flushing = withLogs;
            if (withLogs)
            {
                await running.Sink.FlushAsync(storage, CancellationToken.None);
            }

            flushing = false;

            if (!await storage.CompleteAttemptAsync(lease, completion, CancellationToken.None))
            {
                Log.OutcomeDiscarded(logger, job.Id, NodeId, completion.Outcome);
                return false;
            }

            events.RaiseOutcome(job, lease.Attempt, completion);
            if (JobScheduler.IsFinished(completion.NewState))
            {
                throughput.Count(completion.NewState, completion.FinishedAt);
            }

            await CheckAlertsAsync(storage, job, completion);
            return true;
        }, async exception =>
        {
            // A storage that answers reads but keeps refusing a write refuses what the write holds (log lines, a child it cannot store):
            // the outcome is saved without them rather than left Running forever. An outage refuses the read too, and drops nothing.
            if (!await StorageAnswersAsync(job.Id))
            {
                return;
            }

            if (flushing && ++logRefusals == MaxRefusals)
            {
                Log.ExecutionLogsDropped(logger, redactor.ForLogs(exception), job.Id, MaxRefusals);
                withLogs = false;
            }
            else if (!flushing && completion.FollowUpJobs.Count > 0 && ++outcomeRefusals == MaxRefusals)
            {
                Log.FollowUpJobsDropped(logger, redactor.ForLogs(exception), job.Id, MaxRefusals, completion.FollowUpJobs.Count);
                completion = completion with { FollowUpJobs = [] };
            }
        });

        activity?.SetTag("cronlyn.job.outcome", completion.Outcome.ToString());
        CronlynTelemetry.Executed.Add(1, tags);
        if (completion.Outcome is AttemptOutcome.Failed or AttemptOutcome.TimedOut)
        {
            CronlynTelemetry.Failed.Add(1, tags);
        }

        CronlynTelemetry.Duration.Record(timeProvider.GetElapsedTime(started).TotalSeconds, tags);
    }

    [SuppressMessage("Security", "CA5394:Do not use insecure randomness", Justification = "Retry jitter spreads load; it protects nothing.")]
    private async Task<AttemptCompletion> OnFailureAsync(RunningJob running, JobDefinition definition, string? payload, Exception exception, CancellationTokenSource? timeout)
    {
        var job = running.Lease.Job;
        var now = timeProvider.GetUtcNow();
        var failure = new AttemptCompletion
        {
            Outcome = AttemptOutcome.Failed,
            NewState = JobState.DeadLettered,
            FinishedAt = now,
            ExceptionType = exception.GetType().FullName,
            ExceptionMessage = exception.Message,
            ExceptionDetails = exception.ToString(),
            ErrorCode = (exception as CronlynException)?.Code,
        };

        if (running.Cancel.IsCancellationRequested)
        {
            return failure with { Outcome = AttemptOutcome.Cancelled, NewState = JobState.Cancelled, CountsTowardRetries = false };
        }

        if (running.Shutdown.IsCancellationRequested)
        {
            return failure with { Outcome = AttemptOutcome.Released, NewState = JobState.Enqueued, NextDueAt = now, CountsTowardRetries = false };
        }

        if (exception is JobThrottledException throttled)
        {
            return failure with
            {
                Outcome = AttemptOutcome.Throttled,
                NewState = JobState.Scheduled,
                NextDueAt = throttled.RetryAt > now ? throttled.RetryAt : now,
                CountsTowardRetries = false,
                AttemptMetadata = new Dictionary<string, string>(StringComparer.Ordinal) { [RateLimiter.ThrottledKey] = throttled.Reason },
            };
        }

        if (timeout?.IsCancellationRequested == true)
        {
            failure = failure with { Outcome = AttemptOutcome.TimedOut };
        }

        // The engine's own non-retryable codes come first; only then is the policy resolved (the provider's answer, else job.Retry).
        var retryable = exception is not CronlynException { Code: CronlynErrorCodes.PayloadNoMigration or CronlynErrorCodes.WorkflowVersionMissing or CronlynErrorCodes.DeliveryRefused }
            && !(exception is CronlynException cronlyn && cronlyn.Code.StartsWith("CRN-LLM-", StringComparison.Ordinal));
        var policy = definition.Options.Retry;
        if (retryable)
        {
            policy = await RetryPolicies.ResolveAsync(scopes, definition, job.RecurringJobName, running.Lease.Attempt, exception, logger, running.Shutdown.Token);
            retryable = policy.ShouldRetry(exception);
        }

        // The attempts are read until the storage answers, as the outcome is written: a read that failed here would lose the failure.
        if (retryable && await UntilStoredAsync(job.Id, async storage =>
            {
                var attempts = await storage.GetAttemptsAsync(job.Id);
                var counted = 1 + attempts.Count(a => a.Number > job.RetryBudgetStart && a.Number != running.Lease.Attempt && a.CountsTowardRetries);
                if (counted >= policy.Attempts)
                {
                    return (DateTimeOffset?)null;
                }

                // A Retry-After replaces the policy's delay; the attempt still counts.
                var due = exception is RetryAfterException { RetryAt: { } at } ? (at > now ? at : now) : now + policy.GetDelay(counted, Random.Shared.NextDouble());
                return await recurring.RetryAtAsync(definition, job, due, CancellationToken.None);
            }) is { } retryAt)
        {
            return failure with { NewState = JobState.Scheduled, NextDueAt = retryAt };
        }

        return failure with { FollowUpJobs = Compensation(job, payload) };
    }

    /// <summary>
    /// Runs <paramref name="write"/> until the storage answers, waiting 1, 2, 4… up to 30 seconds between tries: a lost outcome would leave
    /// the job Running on a live node forever. <paramref name="refused"/> runs after each failed try.
    /// </summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Every storage failure is retried: the outcome must be saved.")]
    private async Task<T> UntilStoredAsync<T>(JobId jobId, Func<IJobStorage, Task<T>> write, Func<Exception, Task>? refused = null)
    {
        for (var retry = 0; ; retry++)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                return await write(scope.ServiceProvider.GetRequiredService<IJobStorage>());
            }
            catch (Exception exception)
            {
                if (refused is not null)
                {
                    await refused(exception);
                }

                // The retry is armed before the log: whoever reads the log knows the node now waits on the clock.
                var delay = TimeSpan.FromSeconds(Math.Min(1 << Math.Min(retry, 5), 30));
                var wait = Task.Delay(delay, timeProvider);

                // For the host's logs only: the run's own log, which the next try flushes, is what the job wrote, not the node's retries.
                var sink = ExecutionLogSink.Current;
                ExecutionLogSink.Current = null;
                Log.OutcomeNotRecorded(logger, redactor.ForLogs(exception), jobId, delay);
                ExecutionLogSink.Current = sink;
                await wait;
            }
        }
    }

    /// <summary>Whether the storage answers a read of the job: it is up, and refuses a write for what the write holds.</summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Any failure means the storage does not answer.")]
    private async Task<bool> StorageAnswersAsync(JobId jobId)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IJobStorage>().GetJobAsync(jobId, CancellationToken.None);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>The next step of a chain, with the parent's result as its payload.</summary>
    private IReadOnlyList<NewJob> Continuation(JobExecution job, string? result)
    {
        if (!job.Metadata.TryGetValue(JobScheduler.ChainKey, out var chain) || JsonNode.Parse(chain) is not JsonArray { Count: > 0 } steps)
        {
            return [];
        }

        var step = steps[0]!.AsObject();
        if (registry.Find((string)step["job"]!) is not { } definition)
        {
            Log.ChainStepNotRegistered(logger, (string?)step["job"], job.JobName);
            return [];
        }

        var payload = step["payload"] is { } explicitPayload ? (string?)explicitPayload : definition.PayloadType is null ? null : result;
        var child = JobScheduler.CreateJob(definition, payload, null, options, timeProvider) with { Tags = job.Tags, Tenant = job.Tenant };
        var metadata = new Dictionary<string, string>(child.Metadata, StringComparer.Ordinal);
        if (steps.Count > 1)
        {
            metadata[JobScheduler.ChainKey] = new JsonArray([.. steps.Skip(1).Select(s => s!.DeepClone())]).ToJsonString();
        }

        if (step["compensation"] is { } compensation)
        {
            metadata[JobScheduler.CompensationKey] = (string)compensation!;
        }

        return [child with { Metadata = metadata }];
    }

    /// <summary>The compensation of a dead-lettered chain step, with the failed step's payload.</summary>
    private IReadOnlyList<NewJob> Compensation(JobExecution job, string? payload)
    {
        if (!job.Metadata.TryGetValue(JobScheduler.CompensationKey, out var name) || registry.Find(name) is not { } definition)
        {
            return [];
        }

        return [JobScheduler.CreateJob(definition, definition.PayloadType is null ? null : payload, null, options, timeProvider) with { Tags = job.Tags, Tenant = job.Tenant }];
    }

    /// <summary>Applies the payload migrations from the stored version to the current one.</summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Alerts are best effort: a failed check is logged and never changes the recorded outcome.")]
    private async Task CheckAlertsAsync(IJobStorage storage, JobExecution job, AttemptCompletion completion)
    {
        try
        {
            await alerts.OnOutcomeAsync(storage, job, completion, CancellationToken.None);
        }
        catch (Exception exception)
        {
            Log.AlertCheckFailed(logger, redactor.ForLogs(exception), job.JobName);
        }
    }

    private static string? MigratePayload(JobDefinition definition, JobExecution job)
    {
        var target = definition.Options.PayloadVersion;
        if (job.PayloadVersion == target)
        {
            return job.Payload;
        }

        var path = MigrationPath(definition.Options.PayloadMigrations, job.PayloadVersion, target) ?? throw new CronlynException(
            CronlynErrorCodes.PayloadNoMigration,
            $"The stored payload of job '{job.JobName}' is version {job.PayloadVersion}, and no migration leads to version {target}.",
            $"Register the missing migrations with job.MigratePayload(from: {job.PayloadVersion}, to: ...) up to version {target}, then replay the job.");
        var payload = (job.Payload is null ? null : JsonNode.Parse(job.Payload)) as JsonObject ?? [];
        foreach (var migration in path)
        {
            payload = migration.Migrate(payload);
        }

        return payload.ToJsonString();
    }

    /// <summary>Takes one execution of the job's rate limit for this payload's key, or throws <see cref="JobThrottledException"/> until the next window.</summary>
    private async Task TakeRateLimitAsync(JobDefinition definition, (int Executions, TimeSpan Per) limit, string? payload)
    {
        var (counter, start, key) = RateLimiter.OfJob(definition, limit, payload, timeProvider.GetUtcNow());
        await using var scope = scopes.CreateAsyncScope();
        await RateLimiter.TakeAsync(
            scope.ServiceProvider.GetRequiredService<IJobStorage>(), counter, limit.Executions, start, limit.Per,
            $"Job '{definition.Name}' reached its rate limit of {limit.Executions} executions per {limit.Per} (key '{key}'); it runs again from {start + limit.Per:O}.");
    }

    private async Task SetProgressAsync(JobId jobId, int percent)
    {
        await using var scope = scopes.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IJobStorage>().SetProgressAsync(jobId, percent);
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Releasing the node's jobs and marking it stopped is best effort during shutdown: other nodes release the jobs of a node that went silent.")]
    [SuppressMessage("Performance", "CA1849:Call async methods when in an async method", Justification = "Cancel only stops the grace-period delay that has just lost the race.")]
    [SuppressMessage("Usage", "VSTHRD103:Call async methods when in an async method", Justification = "Cancel only stops the grace-period delay that has just lost the race.")]
    private async Task StopCoreAsync(CancellationToken cancellationToken)
    {
        await _cycleLock.WaitAsync(CancellationToken.None);
        _stopping = true;
        _cycleLock.Release();
        _heartbeatTimer?.Dispose();

        // Running jobs get the host's shutdown timeout, measured on TimeProvider; the host's own token still bounds it in real time.
        var grace = services.GetService<IOptions<HostOptions>>()?.Value.ShutdownTimeout ?? TimeSpan.FromSeconds(30);
        var all = Task.WhenAll(_running.Values.Select(r => r.Task!));
        using (var graceDelay = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            await Task.WhenAny(all, Task.Delay(grace, timeProvider, graceDelay.Token));
            graceDelay.Cancel();
        }

        var forced = !all.IsCompleted;
        if (forced)
        {
            foreach (var running in _running.Values)
            {
                RunningJob.TryCancel(running.Shutdown);
            }

            // They end as Released; a job that ignores its token is released by force below, once the host stops waiting.
            await Task.WhenAny(all, Task.Delay(Timeout.Infinite, cancellationToken));
        }

        await _stopLoop.CancelAsync();
        try
        {
            await (_loop ?? Task.CompletedTask);
        }
        catch (OperationCanceledException)
        {
        }

        // The outcomes of the jobs that ended during shutdown are counted: write them once more.
        await using (var flushScope = scopes.CreateAsyncScope())
        {
            await throughput.FlushAsync(flushScope.ServiceProvider.GetRequiredService<IJobStorage>(), timeProvider.GetUtcNow(), CancellationToken.None);
        }

        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var storage = scope.ServiceProvider.GetRequiredService<IJobStorage>();
            foreach (var running in _running.Values.Where(_ => forced))
            {
                await storage.CompleteAttemptAsync(running.Lease, new AttemptCompletion
                {
                    Outcome = AttemptOutcome.Released,
                    NewState = JobState.Enqueued,
                    NextDueAt = timeProvider.GetUtcNow(),
                    FinishedAt = timeProvider.GetUtcNow(),
                    CountsTowardRetries = false,
                }, CancellationToken.None);
            }

            // A claim this node never received, or a run whose outcome could not be saved, is still Running under its name: once the node is
            // Stopped no other node releases it (they only release Active nodes that went silent), so it is released here.
            await ReleaseOrphansAsync(storage, timeProvider.GetUtcNow(), CancellationToken.None);
            await storage.StopNodeAsync(NodeId, timeProvider.GetUtcNow(), CancellationToken.None);
        }
        catch (Exception exception)
        {
            // The host's stop never throws: a node left Active goes silent, and the other nodes release what it still holds.
            Log.NodeStopNotRecorded(logger, redactor.ForLogs(exception), NodeId);
        }

        CronlynTelemetry.Nodes.TryRemove(this, out _);
    }

    private sealed class RunningJob(JobLease lease, ExecutionLogSink sink) : IDisposable
    {
        public JobLease Lease { get; } = lease;
        public ExecutionLogSink Sink { get; } = sink;
        public CancellationTokenSource Cancel { get; } = new();
        public CancellationTokenSource Shutdown { get; } = new();
        public Task? Task { get; set; }

        public static void TryCancel(CancellationTokenSource source)
        {
            try
            {
                source.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        public void Dispose()
        {
            Cancel.Dispose();
            Shutdown.Dispose();
        }
    }

    /// <summary>Heartbeats if <see cref="PollInterval"/> has passed since the last one (a no-op otherwise); always true, to chain in a loop condition.</summary>
    private async Task<bool> HeartbeatThenAsync(IJobStorage storage, CancellationToken cancellationToken)
    {
        await HeartbeatAsync(storage, timeProvider.GetUtcNow(), cancellationToken);
        return true;
    }

    /// <summary>
    /// A chain of migrations from <paramref name="from"/> to <paramref name="to"/>, tried in registration order, backing out of dead ends
    /// (1→2 registered before 1→3, with no 2→3, still reaches 3). Null when there is none. Versions only grow, so it terminates.
    /// </summary>
    private static List<PayloadMigration>? MigrationPath(List<PayloadMigration> migrations, int from, int to)
    {
        if (from == to)
        {
            return [];
        }

        foreach (var migration in migrations.Where(m => m.From == from && m.To > from && m.To <= to))
        {
            if (MigrationPath(migrations, migration.To, to) is { } rest)
            {
                return [migration, .. rest];
            }
        }

        return null;
    }

    /// <summary>The node's log lines, source-generated (no boxing, no parsing of the template at run time).</summary>
    private static partial class Log
    {
        [LoggerMessage(Level = LogLevel.Warning, Message = "Cronlyn could not seed recurring jobs at startup; it retries on every cycle.")]
        public static partial void SeedFailed(ILogger logger, Exception exception);

        [LoggerMessage(Level = LogLevel.Error, Message = "Cronlyn cycle failed on node {NodeId}.")]
        public static partial void CycleFailed(ILogger logger, Exception exception, string nodeId);

        [LoggerMessage(Level = LogLevel.Warning, Message = "Released {Count} jobs held by dead nodes.")]
        public static partial void DeadNodeJobsReleased(ILogger logger, int count);

        [LoggerMessage(Level = LogLevel.Warning, Message = "Job {JobId} was claimed by node {NodeId}, which never received the claim; released.")]
        public static partial void UnreceivedClaimReleased(ILogger logger, JobId jobId, string nodeId);

        [LoggerMessage(Level = LogLevel.Error, Message = "Cronlyn could not create the due recurring occurrences on node {NodeId}; it retries on the next cycle.")]
        public static partial void RecurringFailed(ILogger logger, Exception exception, string nodeId);

        [LoggerMessage(Level = LogLevel.Warning, Message = "Job {JobName} attempt {Attempt} failed; job is now {State}.")]
        public static partial void AttemptFailed(ILogger logger, Exception exception, string jobName, int attempt, JobState state);

        [LoggerMessage(Level = LogLevel.Warning, Message = "Job {JobId} was released or deleted while it ran on {NodeId}; its outcome {Outcome} is discarded.")]
        public static partial void OutcomeDiscarded(ILogger logger, JobId jobId, string nodeId, AttemptOutcome outcome);

        [LoggerMessage(Level = LogLevel.Error, Message = "Could not record the outcome of job {JobId}; retrying in {Delay}.")]
        public static partial void OutcomeNotRecorded(ILogger logger, Exception exception, JobId jobId, TimeSpan delay);

        [LoggerMessage(Level = LogLevel.Error, Message = "The storage refused the outcome of job {JobId} {Refusals} times while it answered reads: the outcome is saved without its {Count} follow-up jobs (chain step, compensation, result delivery, fan-in).")]
        public static partial void FollowUpJobsDropped(ILogger logger, Exception exception, JobId jobId, int refusals, int count);

        [LoggerMessage(Level = LogLevel.Error, Message = "The storage refused the log lines of job {JobId} {Refusals} times while it answered reads: its outcome is saved without the lines not stored yet.")]
        public static partial void ExecutionLogsDropped(ILogger logger, Exception exception, JobId jobId, int refusals);

        [LoggerMessage(Level = LogLevel.Error, Message = "Chain step {Job} after {Parent} is not registered on this node.")]
        public static partial void ChainStepNotRegistered(ILogger logger, string? job, string parent);

        [LoggerMessage(Level = LogLevel.Warning, Message = "Cronlyn could not check the alerts of {JobName} after its outcome.")]
        public static partial void AlertCheckFailed(ILogger logger, Exception exception, string jobName);

        [LoggerMessage(Level = LogLevel.Warning, Message = "Could not release the jobs of node {NodeId} or mark it as stopped; the other nodes release them once it goes silent.")]
        public static partial void NodeStopNotRecorded(ILogger logger, Exception exception, string nodeId);
    }
}
