using System.Text.Json;
using System.Text.Json.Nodes;
using Cronlyn.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Specs.Steps.Shared;

/// <summary>What the operations steps share within a scenario.</summary>
public sealed class OpsState
{
    /// <summary>When the scenario's wait (on IJobScheduler or the HTTP API) started, on the fake clock.</summary>
    public DateTimeOffset WaitStartedAt { get; set; }

    /// <summary>The job a wait returned.</summary>
    public JobExecution? WaitResult { get; set; }

    /// <summary>When the wait returned, on the fake clock.</summary>
    public DateTimeOffset WaitEndedAt { get; set; }

    /// <summary>The pause reason a step used, for the steps that check it was kept.</summary>
    public string? PauseReason { get; set; }

    /// <summary>The named nodes of the scenario, in start order, with the queue each claims.</summary>
    public Dictionary<string, string> Nodes { get; } = [];
}

/// <summary>
/// OPS: changing a pending job, waiting for a job, pause reasons, nodes and their queues (ExecutionAndReliability, Scheduling, JobDiagnosis,
/// MCPServer, HttpApi).
/// </summary>
[Binding]
public sealed class OpsSteps(CronlynTestContext context, OpsState ops)
{
    // ------------------------------------------------------------ change a pending job

    [Given(@"^""([^""]+)"" is scheduled for (\S+) with the payload (\{.*\})$")]
    public async Task GivenIsScheduledWithThePayload(string name, string time, string payload)
    {
        context.EnsureJobRegistered(name);
        var scheduler = (await context.EnsureStartedAsync()).Scheduler;
        context.LastJobId = await scheduler.ScheduleAsync(name, JsonSerializer.SerializeToElement(JsonNode.Parse(payload)), CronlynTestContext.ParseTime(time));
    }

    [When(@"^I update ""([^""]+)"" to run at (\S+) through IJobScheduler$")]
    public Task WhenIUpdate(string name, string time) => WhenIUpdateWithThePayload(name, time, null);

    [When(@"^I update ""([^""]+)"" to run at (\S+) with the payload (\{.*\}) through IJobScheduler$")]
    public async Task WhenIUpdateWithThePayload(string name, string time, string? payload)
    {
        var id = context.LastJobId ?? (await context.FindLatestJobAsync(name))!.Id;
        context.LastResult = await context.Scheduler.UpdateAsync(
            id,
            CronlynTestContext.ParseTime(time),
            string.IsNullOrEmpty(payload) ? null : JsonSerializer.SerializeToElement(JsonNode.Parse(payload)));
        context.ExpectedAudit = ("update", id.ToString());
    }

    [Then(@"^""([^""]+)"" is due at (\S+) with the payload (\{.*\})$")]
    public async Task ThenIsDueAtWithThePayload(string name, string time, string payload)
    {
        var job = (await context.FindLatestJobAsync(name)).ShouldNotBeNull();
        job.DueAt.ShouldBe(CronlynTestContext.ParseTime(time));
        JsonNode.DeepEquals(JsonNode.Parse(job.Payload!), JsonNode.Parse(payload)).ShouldBeTrue($"The payload is {job.Payload}.");
    }

    [Then(@"^""([^""]+)"" is still due at (\S+)$")]
    public async Task ThenIsStillDueAt(string name, string time)
        => (await context.FindLatestJobAsync(name)).ShouldNotBeNull().DueAt.ShouldBe(CronlynTestContext.ParseTime(time));

    // ------------------------------------------------------------ wait for a job

    [Given(@"^""([^""]+)"" is enqueued and takes (\d+) (seconds?|minutes?)$")]
    public async Task GivenIsEnqueuedAndTakes(string name, int amount, string unit)
    {
        var duration = CronlynTestContext.ParseDuration(amount, unit.TrimEnd('s'));
        context.Runs.SetBehaviour(name, run => run.BlockOn(Task.Delay(duration, context.Clock, run.CancellationToken)));
        var id = await context.EnqueueAsync(name);
        await context.Runs.WaitForRunAsync(r => r.JobId == id);
    }

    [Given(@"^""([^""]+)"" fails on its first attempt and succeeds on its second, (\d+) seconds later$")]
    public async Task GivenFailsThenSucceeds(string name, int seconds)
    {
        context.RegisterJob(name, job => job.Retry = RetryPolicy.Exponential(2, TimeSpan.FromSeconds(seconds)));
        context.Runs.SetBehaviour(name, run => run.Attempt == 1 ? Task.FromException(new InvalidOperationException("First attempt fails.")) : Task.CompletedTask);
        await context.EnqueueAsync(name);
    }

    [When(@"^I wait for ""([^""]+)"" with a timeout of (\d+) (seconds?|minutes?)$")]
    public async Task WhenIWaitFor(string name, int amount, string unit)
    {
        var id = context.LastJobId ?? (await context.FindLatestJobAsync(name))!.Id;
        var timeout = CronlynTestContext.ParseDuration(amount, unit.TrimEnd('s'));
        await WaitAsync(context, ops, timeout, () => context.Scheduler.WaitForCompletionAsync(id, timeout));
    }

    /// <summary>
    /// Runs <paramref name="wait"/> while moving the clock one second at a time, until it returns; records what it returned and when.
    /// With <paramref name="host"/> (a wait in a web host that runs no job), the clock moves only once the wait sleeps on it: it sees a job
    /// another node runs at its next read. Without it, the wait runs on the first node, which wakes it as soon as the job's attempt ends.
    /// </summary>
    internal static async Task WaitAsync(CronlynTestContext context, OpsState ops, TimeSpan timeout, Func<Task<JobExecution?>> wait, HostClock? host = null)
    {
        ops.WaitStartedAt = context.Clock.GetUtcNow();
        var id = context.LastJobId!.Value;
        var waiting = wait();
        // A wait that returns pulses the clock, so the loop below sees it at once.
        _ = waiting.ContinueWith(_ => context.Clock.Pulse(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        while (!waiting.IsCompleted)
        {
            if (host is not null)
            {
                await context.Clock.UntilAsync(() => Task.FromResult(waiting.IsCompleted || host.IsWaiting), "the wait sleeps on the clock or returns");
                if (waiting.IsCompleted)
                {
                    break;
                }
            }
            else
            {
                var job = await context.JobStorage.GetJobAsync(id);
                if (job is null or { State: JobState.Succeeded or JobState.Skipped or JobState.Expired or JobState.Cancelled or JobState.DeadLettered }
                    || context.Clock.GetUtcNow() >= ops.WaitStartedAt + timeout)
                {
                    // The wait has what it waits for: it returns without the clock moving again.
                    await waiting.WaitAsync(TimeSpan.FromSeconds(10));
                    break;
                }
            }

            context.Clock.Advance(TimeSpan.FromSeconds(1));
            await context.WaitUntilIdleAsync();
        }

        ops.WaitResult = await waiting;
        ops.WaitEndedAt = context.Clock.GetUtcNow();
    }

    [Then(@"^the (?:wait returns|response arrives) after (\d+) (seconds?|minutes?) with the state ""([^""]+)""$")]
    public void ThenTheWaitReturnsAfter(int amount, string unit, string state)
    {
        (ops.WaitEndedAt - ops.WaitStartedAt).ShouldBe(CronlynTestContext.ParseDuration(amount, unit.TrimEnd('s')));
        ops.WaitResult.ShouldNotBeNull().State.ShouldBe(Enum.Parse<JobState>(state));
    }

    [Then(@"^the wait returns with the state ""([^""]+)"" and (\d+) attempts$")]
    public void ThenTheWaitReturnsWithAttempts(string state, int attempts)
    {
        var job = ops.WaitResult.ShouldNotBeNull();
        (job.State, job.Attempt).ShouldBe((Enum.Parse<JobState>(state), attempts));
    }

    // ------------------------------------------------------------ pause reasons

    [When(@"^I pause ""([^""]+)"" with the reason ""([^""]+)""$")]
    public async Task WhenIPauseWithTheReason(string name, string reason)
    {
        ops.PauseReason = reason;
        await (await context.EnsureStartedAsync()).Scheduler.PauseRecurringAsync(name, reason);
    }

    [When(@"^I pause ""([^""]+)"" with a reason of (\d+) characters$")]
    public async Task WhenIPauseWithALongReason(string name, int length)
    {
        var scheduler = (await context.EnsureStartedAsync()).Scheduler;
        try
        {
            await scheduler.PauseRecurringAsync(name, new string('x', length));
        }
        catch (CronlynException exception)
        {
            context.LastException = exception;
        }
    }

    [Then(@"^the recurring job ""([^""]+)"" is paused with the reason ""([^""]+)""$")]
    public async Task ThenTheRecurringJobIsPausedWithTheReason(string name, string reason)
    {
        var recurring = (await context.JobStorage.GetRecurringJobAsync(name)).ShouldNotBeNull();
        (recurring.IsPaused, recurring.PauseReason, recurring.PausedBy, recurring.PausedAt).ShouldBe((true, reason, "code", context.Clock.GetUtcNow()));
    }

    [Then(@"^the recurring job ""([^""]+)"" has no pause reason$")]
    public async Task ThenTheRecurringJobHasNoPauseReason(string name)
    {
        var recurring = (await context.JobStorage.GetRecurringJobAsync(name)).ShouldNotBeNull();
        (recurring.IsPaused, recurring.PauseReason, recurring.PausedBy, recurring.PausedAt).ShouldBe((false, (string?)null, (string?)null, (DateTimeOffset?)null));
    }

    [Then(@"^the diagnosis of ""([^""]+)"" says it is paused, with that reason$")]
    public async Task ThenTheDiagnosisSaysItIsPausedWithThatReason(string name)
    {
        var diagnosis = await context.Scheduler.DiagnoseAsync(name);
        diagnosis.Findings.ShouldContain(f => f.Check == DiagnosisCheck.Paused && f.Message.Contains(ops.PauseReason!, StringComparison.Ordinal));
    }

    [When(@"^""([^""]+)"" pauses the queue ""([^""]+)"" with the reason ""([^""]+)""$")]
    public async Task WhenUserPausesTheQueueWithTheReason(string user, string queue, string reason)
    {
        KnowQueue(context, queue);
        var node = await context.EnsureStartedAsync();
        await using var scope = node.Host.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<CronlynActor>().Name = user;
        await scope.ServiceProvider.GetRequiredService<IJobScheduler>().PauseQueueAsync(queue, reason);
        ops.PauseReason = reason;
    }

    [Given(@"^the queue ""([^""]+)"" is paused with the reason ""([^""]+)""$")]
    public async Task GivenTheQueueIsPausedWithTheReason(string queue, string reason)
    {
        // Stored as a pause through IJobScheduler stores it, without starting the nodes: later Given steps may still register jobs.
        KnowQueue(context, queue);
        await Cronlyn.Engine.QueuePauses.PauseAsync(ReplaySteps.StorageOf(context), queue, reason, "code", context.Clock.GetUtcNow());
        ops.PauseReason = reason;
    }

    /// <summary>Makes <paramref name="queue"/> one the nodes and the MCP host know (<see cref="CronlynBuilder.Queues"/>), so they list it.</summary>
    internal static void KnowQueue(CronlynTestContext context, string queue)
    {
        void Add(CronlynBuilder cronlyn) => cronlyn.Queues = cronlyn.Queues.Contains(queue) ? cronlyn.Queues : [.. cronlyn.Queues, queue]; // a declared queue keeps its priority
        context.CronlynConfiguration.Add(Add);
        context.McpCronlynConfiguration.Add(Add);
    }

    [Then(@"^the queues list ""([^""]+)"" as paused by ""([^""]+)"" at (\S+) with the reason ""([^""]+)""$")]
    public async Task ThenTheQueuesListAsPausedBy(string queue, string user, string time, string reason)
        => (await context.Scheduler.GetQueuesAsync()).ShouldContain(new QueueStatus(queue, true, reason, user, CronlynTestContext.ParseTime(time)));

    [Then(@"^the queues list ""([^""]+)"" as not paused, with no reason$")]
    public async Task ThenTheQueuesListAsNotPaused(string queue)
        => (await context.Scheduler.GetQueuesAsync()).ShouldContain(new QueueStatus(queue, false));

    [Then(@"^the audit log records the reason with the pause$")]
    public async Task ThenTheAuditLogRecordsTheReason()
    {
        var entries = (await context.JobStorage.QueryAuditAsync(new AuditQuery())).Items;
        var pause = entries.Where(e => e.Action is "pause" or "pause-queue").ShouldHaveSingleItem();
        JsonNode.Parse(pause.Arguments!)!["reason"]!.GetValue<string>().ShouldBe(ops.PauseReason);
    }

    // ------------------------------------------------------------ nodes and their queues

    [Given(@"^the only live node claims the queue ""([^""]+)""$")]
    public void GivenTheOnlyLiveNodeClaimsTheQueue(string queue) => context.CronlynConfiguration.Add(cronlyn => cronlyn.Node.Queues = [queue]);

    [Given(@"^node ""([^""]+)"" has role ""([^""]+)"" and claims the queues ""([^""]+)""$")]
    public void GivenNodeHasRoleAndClaimsTheQueues(string node, string role, string queue)
    {
        var index = ops.Nodes.Count;
        ops.Nodes[node] = queue;
        context.NodeCount = ops.Nodes.Count;
        KnowQueue(context, queue);
        context.NodeConfiguration.Add((i, cronlyn) =>
        {
            if (i == index)
            {
                cronlyn.Node.Name = node;
                cronlyn.Node.Roles = [role];
                cronlyn.Node.Queues = [queue];
                cronlyn.Services.AddSingleton(new TestNodeInfo(node));
            }
        });
    }

    [Given(@"^""([^""]+)"" is running on ""([^""]+)""$")]
    public async Task GivenIsRunningOn(string name, string node)
    {
        context.RegisterJob(name, job => job.Queue = ops.Nodes[node]);
        context.Runs.SetBehaviour(name, run => run.BlockUntilCancelled());
        var id = await context.EnqueueAsync(name);
        // The enqueue wakes only the node that made it; the others poll on the fake clock, which does not move here. A cycle on every node
        // lets the node that claims the queue pick the job up (its blocked run does not keep the wait busy).
        await context.WaitUntilIdleAsync();
        await context.Runs.WaitForRunAsync(r => r.JobId == id && r.Node == node);
    }

    // ------------------------------------------------------------ delegate jobs

    [Given(@"^the code registers the delegate job ""([^""]+)"" with a lambda taking the JobContext and the CancellationToken, on cron ""([^""]+)""$")]
    public void GivenTheCodeRegistersTheDelegateJobOnCron(string name, string cron)
        => context.CronlynConfiguration.Add(cronlyn => cronlyn.AddJob(name, (job, cancellationToken) => RecordRunAsync(job), job => job.RunOn(cron)));

    [Given(@"^the delegate job ""([^""]+)"" resolves ITempStore from context\.Services$")]
    public void GivenTheDelegateJobResolvesITempStore(string name)
    {
        context.ServiceConfiguration.Add(services => services.AddSingleton<TempStoreLog>());
        context.CronlynConfiguration.Add(cronlyn => cronlyn.AddJob(name, async (job, cancellationToken) =>
        {
            job.Services.GetRequiredService<TempStoreLog>().Used.Enqueue(job.Services.GetRequiredService<ITempStore>());
            await RecordRunAsync(job);
        }));
    }

    [Given(@"^ITempStore is registered as scoped$")]
    public void GivenITempStoreIsRegisteredAsScoped() => context.ServiceConfiguration.Add(services => services.AddScoped<ITempStore, TempStore>());

    [When(@"^""([^""]+)"" is enqueued by name twice$")]
    public async Task WhenIsEnqueuedByNameTwice(string name)
    {
        var scheduler = (await context.EnsureStartedAsync()).Scheduler;
        for (var i = 0; i < 2; i++)
        {
            context.LastJobId = await scheduler.EnqueueAsync(name);
            await context.WaitUntilIdleAsync();
        }
    }

    [Then(@"^each execution receives its own ITempStore instance$")]
    public void ThenEachExecutionReceivesItsOwnITempStore()
    {
        var used = context.Nodes[0].Host.Services.GetRequiredService<TempStoreLog>().Used.ToList();
        used.Count.ShouldBe(2);
        used[1].ShouldNotBeSameAs(used[0]);
    }

    [Given(@"^a job class registered as ""([^""]+)""$")]
    public void GivenAJobClassRegisteredAs(string name) => context.EnsureJobRegistered(name);

    [When(@"^the code registers the delegate job ""([^""]+)""$")]
    public async Task WhenTheCodeRegistersTheDelegateJob(string name)
    {
        context.CronlynConfiguration.Add(cronlyn => cronlyn.AddJob(name, (_, _) => Task.CompletedTask));
        try
        {
            await context.EnsureStartedAsync();
        }
        catch (InvalidOperationException exception)
        {
            context.LastException = exception;
        }
    }

    /// <summary>Records a run of a delegate job with the test jobs' runs, so the run assertions count it.</summary>
    private Task RecordRunAsync(JobContext job)
    {
        var (run, _) = context.Runs.Start(job, job.Services.GetRequiredService<TestNodeInfo>().Name, null, context.Clock.GetUtcNow(), CancellationToken.None);
        run.End(context.Clock.GetUtcNow(), null);
        return Task.CompletedTask;
    }
}

/// <summary>A scoped service a delegate job resolves from its execution's scope.</summary>
public interface ITempStore
{
    /// <summary>Deletes the temporary files.</summary>
    Task PurgeAsync(CancellationToken cancellationToken);
}

/// <summary>The scoped <see cref="ITempStore"/>.</summary>
public sealed class TempStore : ITempStore
{
    public Task PurgeAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>Every <see cref="ITempStore"/> a delegate job resolved, in order.</summary>
public sealed class TempStoreLog
{
    public System.Collections.Concurrent.ConcurrentQueue<ITempStore> Used { get; } = new();
}
