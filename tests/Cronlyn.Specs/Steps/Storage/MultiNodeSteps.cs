using System.Reflection;
using Cronlyn.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Cronlyn.Specs.Steps.Storage;

/// <summary>STORAGE work package: MultiNodeCoordination.feature, on PostgreSQL (SQLite and in-memory storage are single-node). See STEPS.md.</summary>
[Binding]
[Scope(Feature = "Multi-node coordination")]
public sealed class MultiNodeSteps(CronlynTestContext context)
{
    private readonly HashSet<string> _partitioned = [];
    private readonly Dictionary<int, (string Name, string[] Roles)> _nodes = [];
    private List<JobId> _enqueued = [];
    private readonly Dictionary<int, string[]> _nodeQueues = [];
    private readonly Dictionary<string, TimeSpan> _clockOffsets = [];
    private readonly List<(JobId Id, string Queue)> _queued = [];

    [BeforeScenario]
    public async Task UsePostgreSqlAsync()
    {
        await StorageSteps.UseProviderAsync(context, "PostgreSQL");

        // Node names and roles by index, and a storage that a test can cut off from one node (a network partition).
        context.NodeConfiguration.Add((index, cronlyn) =>
        {
            if (_nodes.TryGetValue(index, out var node))
            {
                cronlyn.Node.Name = node.Name;
                cronlyn.Node.Roles = node.Roles;
                cronlyn.Node.Queues = _nodeQueues.GetValueOrDefault(index);
                cronlyn.Services.AddSingleton(new TestNodeInfo(node.Name));
                if (_clockOffsets.TryGetValue(node.Name, out var offset))
                {
                    cronlyn.Services.AddSingleton<TimeProvider>(new OffsetClock(context.Clock, offset));
                }
            }
        });
        context.ServiceConfiguration.Add(services =>
        {
            var inner = services.Last(d => d.ServiceType == typeof(IJobStorage));
            services.Remove(inner);
            services.Add(new ServiceDescriptor(typeof(IJobStorage), sp => PartitionableStorage.Wrap(Create(inner, sp), sp.GetRequiredService<TestNodeInfo>().Name, _partitioned), inner.Lifetime));
        });
    }

    private static IJobStorage Create(ServiceDescriptor descriptor, IServiceProvider services)
        => (IJobStorage)(descriptor.ImplementationInstance
                         ?? descriptor.ImplementationFactory?.Invoke(services)
                         ?? ActivatorUtilities.CreateInstance(services, descriptor.ImplementationType!));

    // ---------------------------------------------------------------- distribution

    [When(@"^(\d+) jobs are enqueued$")]
    public async Task WhenJobsAreEnqueued(int count)
    {
        context.EnsureJobRegistered(CronlynTestContext.DefaultJobName);
        await context.EnsureStartedAsync();
        _enqueued = [];
        for (var i = 0; i < count; i++)
        {
            // Every node enqueues its share.
            _enqueued.Add(await context.Nodes[i % context.Nodes.Count].Scheduler.EnqueueAsync(CronlynTestContext.DefaultJobName));
        }

        await context.WaitUntilIdleAsync();
    }

    [Then(@"^every job runs exactly once$")]
    public async Task ThenEveryJobRunsExactlyOnce()
    {
        var runs = context.Runs.Of(CronlynTestContext.DefaultJobName);
        runs.Select(r => r.JobId.Value).Order().ShouldBe(_enqueued.Select(id => id.Value).Order());
        (await context.JobStorage.CountJobsAsync(new JobQuery { States = [JobState.Succeeded] })).ShouldBe(_enqueued.Count);
    }

    // ---------------------------------------------------------------- dead node

    /// <summary>Starts <paramref name="node"/> alone, lets it pick up the job (which runs until cancelled there), then starts a second node.</summary>
    [Given(@"^node ""([^""]+)"" is running job ""([^""]+)""$")]
    public async Task GivenNodeIsRunningJob(string node, string jobName)
    {
        _nodes[0] = (node, []);
        _nodes[1] = ("api-1", []);
        context.NodeCount = 1;
        context.ServiceConfiguration.Add(services => services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(1)));
        context.EnsureJobRegistered(jobName);
        context.Runs.SetBehaviour(jobName, run => run.Node == node ? run.BlockUntilCancelled() : Task.CompletedTask);

        var first = await context.EnsureStartedAsync();
        var id = await context.EnqueueAsync(jobName);
        using (var kick = new CancellationTokenSource())
        {
            // WaitUntilIdleAsync makes the engine pick the job up at once; it never returns while the job runs, so it is cancelled after.
            var idle = first.Scheduler.WaitUntilIdleAsync(kick.Token);
            await context.Runs.WaitForRunAsync(r => r.JobId == id && r.Node == node);
            await kick.CancelAsync();
            await Task.WhenAny(idle);
        }

        context.Nodes.Add(await context.StartNodeAsync(1));
    }

    [Given(@"^node ""([^""]+)"", whose clock is (\d+) minutes (behind|ahead), is running job ""([^""]+)""$")]
    public async Task GivenNodeWithAnotherClockIsRunningJob(string node, int minutes, string direction, string jobName)
    {
        _clockOffsets[node] = TimeSpan.FromMinutes(direction == "behind" ? -minutes : minutes);
        await GivenNodeIsRunningJob(node, jobName);
        (await context.JobStorage.GetNodesAsync()).Single(n => n.NodeId == node).LastHeartbeatAt.ShouldBe(context.Clock.GetUtcNow() + _clockOffsets[node]);
    }

    [Then(@"^""([^""]+)"" is still on its first attempt on ""([^""]+)""$")]
    public async Task ThenTheJobIsStillOnItsFirstAttempt(string jobName, string node)
    {
        var job = (await context.JobStorage.GetJobAsync(context.LastJobId!.Value)).ShouldNotBeNull();
        (job.JobName, job.State, job.Attempt, job.NodeId).ShouldBe((jobName, JobState.Running, 1, node));
        context.Runs.Of(jobName).Select(r => r.Node).ShouldBe([node]);
    }

    /// <summary>The node is cut off from the storage and its process ends (its shutdown cannot release the job), then the clock runs until the cluster notices.</summary>
    [When(@"^""([^""]+)"" stops sending heartbeats for (\d+) seconds$")]
    public async Task WhenNodeStopsSendingHeartbeats(string node, int seconds)
    {
        lock (_partitioned)
        {
            _partitioned.Add(node);
        }

        var crashed = context.Nodes.Single(n => n.Services.GetRequiredService<TestNodeInfo>().Name == node);
        context.Nodes.Remove(crashed);
        try
        {
            await crashed.DisposeAsync();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // A crashed node does not stop cleanly.
        }

        for (var i = 1; i <= seconds; i++)
        {
            await context.AdvanceAsync(TimeSpan.FromSeconds(1));
            if (i < seconds - 1)
            {
                (await StatusOfAsync(node)).ShouldNotBe(NodeStatus.Dead); // not before the node timeout
            }
        }

        // The node timeout is measured from its last heartbeat and checked on the survivors' next heartbeat (every second):
        // allow that one heartbeat of slack, no more.
        for (var i = 0; i < 2 && await StatusOfAsync(node) != NodeStatus.Dead; i++)
        {
            await context.AdvanceAsync(TimeSpan.FromSeconds(1));
        }
    }

    [Then(@"^""([^""]+)"" is marked ""([^""]+)""$")]
    public async Task ThenNodeIsMarked(string node, string status)
        => (await StatusOfAsync(node)).ShouldBe(Enum.Parse<NodeStatus>(status));

    [Then(@"^""([^""]+)"" is released and picked up by another node$")]
    public async Task ThenJobIsReleasedAndPickedUpByAnotherNode(string jobName)
    {
        await context.WaitUntilIdleAsync();
        var id = context.LastJobId!.Value;
        var attempts = await context.JobStorage.GetAttemptsAsync(id);
        attempts[0].Outcome.ShouldBe(AttemptOutcome.Released);
        attempts[0].CountsTowardRetries.ShouldBeFalse();
        context.Runs.Of(jobName).ShouldContain(r => r.JobId == id && r.Node == "api-1" && r.Exception == null);
        ((await context.JobStorage.GetJobAsync(id))?.State).ShouldBe(JobState.Succeeded);
    }

    /// <summary>
    /// The node running the job is cut off first, so it never hears of the request; every later run of the job waits for its token, so only
    /// the request can end it.
    /// </summary>
    [When(@"^""([^""]+)"" is cancelled through ""([^""]+)"" while ""([^""]+)"" is cut off from the storage$")]
    public async Task WhenCancelledThroughWhileCutOff(string jobName, string through, string cutOff)
    {
        lock (_partitioned)
        {
            _partitioned.Add(cutOff);
        }

        context.Runs.SetBehaviour(jobName, run => run.BlockUntilCancelled());
        var node = context.Nodes.Single(n => n.Services.GetRequiredService<TestNodeInfo>().Name == through);
        await node.Scheduler.CancelAsync(context.LastJobId!.Value);
        ((await node.Storage.GetJobAsync(context.LastJobId.Value))?.CancelRequested).ShouldBe(true);
    }

    [Then(@"^""([^""]+)"" is released, and its next attempt on ""([^""]+)"" is cancelled$")]
    public async Task ThenReleasedAndNextAttemptCancelled(string jobName, string node)
    {
        // The node that took the job learns of the request on its next heartbeat, a second at most.
        await context.AdvanceAsync(TimeSpan.FromSeconds(1));
        var id = context.LastJobId!.Value;
        var attempts = (await context.JobStorage.GetAttemptsAsync(id)).OrderBy(a => a.Number).ToList();
        attempts.Select(a => (a.Number, a.Outcome, a.CountsTowardRetries)).ShouldBe([(1, AttemptOutcome.Released, false), (2, AttemptOutcome.Cancelled, false)]);
        attempts[1].NodeId.ShouldBe(node);
        context.Runs.Of(jobName).Where(r => r.JobId == id).Select(r => r.Node).ShouldBe(["api-2", node]);
        ((await context.JobStorage.GetJobAsync(id))?.State).ShouldBe(JobState.Cancelled);
    }

    [Then(@"^more than one node runs jobs$")]
    public void ThenMoreThanOneNodeRunsJobs()
        => context.Runs.Of(CronlynTestContext.DefaultJobName).Select(r => r.Node).Distinct().Count().ShouldBeGreaterThan(1);

    // ---------------------------------------------------------------- restart with the same name

    private DateTimeOffset _crashedAt;
    private string? _orphanedJob;

    /// <summary>
    /// The node's process ends without releasing its job (cut off from the storage while it dies), then a new process starts with the same
    /// <c>Node.Name</c> before the cluster's node timeout: the clock does not move, so no other node can declare it dead.
    /// </summary>
    [When(@"^""([^""]+)"" crashes and starts again at once with the same node name$")]
    public async Task WhenNodeCrashesAndStartsAgain(string node)
    {
        _crashedAt = context.Clock.GetUtcNow();
        _orphanedJob = (await context.JobStorage.GetJobAsync(context.LastJobId!.Value)).ShouldNotBeNull().JobName;
        lock (_partitioned)
        {
            _partitioned.Add(node);
        }

        var crashed = context.Nodes.Single(n => n.Services.GetRequiredService<TestNodeInfo>().Name == node);
        var index = _nodes.Single(n => n.Value.Name == node).Key;
        context.Nodes.Remove(crashed);
        try
        {
            await crashed.DisposeAsync();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // A crashed node does not stop cleanly.
        }

        (await context.JobStorage.GetJobAsync(context.LastJobId!.Value)).ShouldNotBeNull().State.ShouldBe(JobState.Running); // orphaned
        context.Runs.SetBehaviour(_orphanedJob, _ => Task.CompletedTask);
        lock (_partitioned)
        {
            _partitioned.Remove(node);
        }

        context.Nodes.Add(await context.StartNodeAsync(index));
    }

    [Then(@"^""([^""]+)"" is released without waiting for the node timeout$")]
    public async Task ThenJobIsReleasedWithoutWaiting(string jobName)
    {
        await context.WaitUntilIdleAsync();
        var id = context.LastJobId!.Value;
        var attempts = await context.JobStorage.GetAttemptsAsync(id);
        (attempts[0].Outcome, attempts[0].CountsTowardRetries).ShouldBe((AttemptOutcome.Released, false));
        (context.Clock.GetUtcNow() - _crashedAt).ShouldBeLessThan(TimeSpan.FromSeconds(60), "The job waited for the node timeout.");
        (await context.JobStorage.GetJobAsync(id)).ShouldNotBeNull().JobName.ShouldBe(jobName);
    }

    [Then(@"^it runs again to completion$")]
    public async Task ThenItRunsAgainToCompletion()
    {
        var id = context.LastJobId!.Value;
        context.Runs.Of(_orphanedJob!).ShouldContain(r => r.JobId == id && r.Exception == null && !r.IsRunning);
        (await context.JobStorage.GetJobAsync(id)).ShouldNotBeNull().State.ShouldBe(JobState.Succeeded);
    }

    // ---------------------------------------------------------------- a claim whose answer was lost

    /// <summary>The node starts in the next step, once that step has registered its job.</summary>
    [Given(@"^node ""([^""]+)"" is running$")]
    public void GivenNodeIsRunning(string node)
    {
        _nodes[0] = (node, []);
        context.NodeCount = 1;
    }

    /// <summary>
    /// The claim is made in the node's name through the storage, as the node's own acquisition would commit it, but the node never learns of it
    /// (the connection was cut at commit). The job is due in an hour, so the node cannot claim it itself first.
    /// </summary>
    [Given(@"^a claim of ""([^""]+)"" by ""([^""]+)"" committed in the storage, but its answer never reached the node$")]
    public async Task GivenAClaimWhoseAnswerWasLost(string jobName, string node)
    {
        context.EnsureJobRegistered(jobName);
        context.Runs.SetBehaviour(jobName, _ => Task.CompletedTask);
        await context.EnsureStartedAsync();
        // The node checks for lost claims in its first cycle, which runs in the background after the start: claimed before that check, the job
        // would be released at once. Once it is behind, the next check is half a NodeTimeout (30 seconds) away on the test clock.
        await context.WaitUntilIdleAsync();
        var due = context.Clock.GetUtcNow().AddHours(1);
        var id = await context.Scheduler.ScheduleAsync(jobName, null, due);
        context.LastJobId = id;
        _orphanedJob = jobName;
        var lease = await context.JobStorage.TryAcquireAsync(new AcquireRequest
        {
            NodeId = node, Queues = ["default"], JobNames = [jobName], Now = due,
        });
        lease.ShouldNotBeNull().Job.Id.ShouldBe(id);
        (await context.JobStorage.GetJobAsync(id)).ShouldNotBeNull().State.ShouldBe(JobState.Running);
        _crashedAt = context.Clock.GetUtcNow();
    }

    [When(@"^(\d+) seconds pass while ""([^""]+)"" keeps sending heartbeats$")]
    public async Task WhenSecondsPassWithHeartbeats(int seconds, string node)
    {
        for (var i = 0; i < seconds - 1; i++)
        {
            await context.AdvanceAsync(TimeSpan.FromSeconds(1));
        }

        // Still held one second before: the periodic check releases it, not an earlier one.
        (await context.JobStorage.GetJobAsync(context.LastJobId!.Value)).ShouldNotBeNull().State.ShouldBe(JobState.Running);
        await context.AdvanceAsync(TimeSpan.FromSeconds(1));

        (await StatusOfAsync(node)).ShouldBe(NodeStatus.Active);
    }

    [Then(@"^""([^""]+)"" releases ""([^""]+)"" itself, without being marked ""Dead""$")]
    public async Task ThenTheNodeReleasesTheJobItself(string node, string jobName)
    {
        await context.WaitUntilIdleAsync();
        var id = context.LastJobId!.Value;
        var attempts = await context.JobStorage.GetAttemptsAsync(id);
        (attempts[0].NodeId, attempts[0].Outcome, attempts[0].CountsTowardRetries).ShouldBe((node, AttemptOutcome.Released, false));
        (await StatusOfAsync(node)).ShouldBe(NodeStatus.Active);
        (await context.JobStorage.GetJobAsync(id)).ShouldNotBeNull().JobName.ShouldBe(jobName);
    }

    private async Task<NodeStatus?> StatusOfAsync(string node)
        => (await context.JobStorage.GetNodesAsync()).FirstOrDefault(n => n.NodeId == node)?.Status;

    // ---------------------------------------------------------------- roles

    [Given(@"^""([^""]+)"" requires the role ""([^""]+)""$")]
    public void GivenJobRequiresTheRole(string jobName, string role) => context.RegisterJob(jobName, job => job.RequireRole(role));

    [Given(@"^node ""([^""]+)"" has role ""([^""]+)"" and node ""([^""]+)"" has role ""([^""]+)""$")]
    public void GivenNodesHaveRoles(string node1, string role1, string node2, string role2)
    {
        _nodes[0] = (node1, [role1]);
        _nodes[1] = (node2, [role2]);
        context.NodeCount = 2;
    }

    [Then(@"^it only runs on ""([^""]+)""$")]
    public void ThenItOnlyRunsOn(string node)
    {
        var runs = context.Runs.All.Where(r => r.JobId == context.LastJobId).ToList();
        runs.ShouldNotBeEmpty();
        foreach (var r in runs)
        {
            r.Node.ShouldBe(node);
        }
    }

    // ---------------------------------------------------------------- queues per node

    [Given(@"^node ""([^""]+)"" claims the queues? (.+)$")]
    public void GivenNodeClaimsTheQueues(string node, string list)
    {
        var index = _nodes.Count;
        _nodes[index] = (node, []);
        _nodeQueues[index] = Quoted(list);
        context.NodeCount = _nodes.Count;
    }

    [When(@"^(\d+) jobs are enqueued on each queue$")]
    public async Task WhenJobsAreEnqueuedOnEachQueue(int count)
    {
        context.EnsureJobRegistered(CronlynTestContext.DefaultJobName);
        await context.EnsureStartedAsync();
        foreach (var queue in _nodeQueues.Values.SelectMany(q => q))
        {
            for (var i = 0; i < count; i++)
            {
                _queued.Add((await context.Scheduler.EnqueueAsync(CronlynTestContext.DefaultJobName, options: new EnqueueOptions { Queue = queue }), queue));
            }
        }

        await context.WaitUntilIdleAsync();
    }

    [Then(@"^every (.+) job runs on ""([^""]+)""$")]
    public void ThenEveryJobOfTheQueuesRunsOn(string list, string node)
    {
        var queues = Quoted(list);
        var jobs = _queued.Where(j => queues.Contains(j.Queue)).Select(j => j.Id).ToList();
        jobs.Count.ShouldBe(queues.Length * (_queued.Count / _nodeQueues.Values.Sum(q => q.Length)));
        foreach (var id in jobs)
        {
            context.Runs.All.Where(r => r.JobId == id).ShouldHaveSingleItem().Node.ShouldBe(node);
        }
    }

    private static string[] Quoted(string list) => [.. list.Split('"').Where((_, i) => i % 2 == 1)];

    // ---------------------------------------------------------------- client mode

    [Given(@"^an application configured with Cronlyn in client mode$")]
    public void GivenAnApplicationConfiguredWithCronlynInClientMode()
    {
        context.ClientMode = true;
        context.EnsureJobRegistered(CronlynTestContext.DefaultJobName);
    }

    [When(@"^it enqueues a job$")]
    public Task WhenItEnqueuesAJob() => context.EnqueueAsync(CronlynTestContext.DefaultJobName);

    [Then(@"^the job is stored$")]
    public async Task ThenTheJobIsStored()
        => ((await context.JobStorage.GetJobAsync(context.LastJobId!.Value))?.State).ShouldBe(JobState.Enqueued);

    [Then(@"^the client never executes jobs itself$")]
    public async Task ThenTheClientNeverExecutesJobsItself()
    {
        // No Cronlyn background service is registered, so nothing can pick the job up, however much time passes.
        var hosted = context.FirstNode.Host.Services.GetServices<IHostedService>();
        hosted.ShouldNotContain(s => s.GetType().Assembly == typeof(IJobScheduler).Assembly);
        context.Clock.Advance(TimeSpan.FromHours(1));
        context.Runs.Of(CronlynTestContext.DefaultJobName).ShouldBeEmpty();
        ((await context.JobStorage.GetJobAsync(context.LastJobId!.Value))?.State).ShouldBe(JobState.Enqueued);
    }
}

/// <summary>Forwards to the node's storage until the node is partitioned, then every call fails as if the database were unreachable.</summary>
public class PartitionableStorage : DispatchProxy
{
    private IJobStorage _inner = null!;
    private string _node = "";
    private HashSet<string> _partitioned = null!;

    internal static IJobStorage Wrap(IJobStorage inner, string node, HashSet<string> partitioned)
    {
        var proxy = Create<IJobStorage, PartitionableStorage>();
        var self = (PartitionableStorage)(object)proxy;
        (self._inner, self._node, self._partitioned) = (inner, node, partitioned);
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        bool cut;
        lock (_partitioned)
        {
            cut = _partitioned.Contains(_node);
        }

        if (cut)
        {
            var failure = new IOException($"Node {_node} is partitioned from the storage (test).");
            return targetMethod!.ReturnType == typeof(Task) ? Task.FromException(failure)
                : typeof(Task).IsAssignableFrom(targetMethod.ReturnType)
                    ? typeof(Task).GetMethod(nameof(Task.FromException), 1, [typeof(Exception)])!.MakeGenericMethod(targetMethod.ReturnType.GetGenericArguments()[0]).Invoke(null, [failure])
                    : throw failure;
        }

        try
        {
            return targetMethod!.Invoke(_inner, args);
        }
        catch (TargetInvocationException exception) when (exception.InnerException is not null)
        {
            throw exception.InnerException;
        }
    }
}

/// <summary>The clock of a machine set <paramref name="offset"/> away from the others: another time of day, the same passing of time.</summary>
public sealed class OffsetClock(TimeProvider inner, TimeSpan offset) : TimeProvider
{
    public override long TimestampFrequency => inner.TimestampFrequency;

    public override DateTimeOffset GetUtcNow() => inner.GetUtcNow() + offset;

    public override long GetTimestamp() => inner.GetTimestamp();

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) => inner.CreateTimer(callback, state, dueTime, period);
}
