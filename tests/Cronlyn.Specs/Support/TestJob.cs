using System.Collections.Concurrent;
using System.Text.Json.Nodes;

namespace Cronlyn.Specs.Support;

/// <summary>
/// The one job class behind every named test job ("send-welcome-email", "nightly-report", ...). It records each run in
/// <see cref="TestJobRegistry"/> and runs the behaviour set for its name (complete at once by default).
/// </summary>
public sealed class TestJob(TestJobRegistry registry, TestNodeInfo node, TimeProvider time) : IJob<JsonObject?>
{
    public async Task ExecuteAsync(JsonObject? payload, JobContext context, CancellationToken cancellationToken)
    {
        var (run, behaviour) = registry.Start(context, node.Name, payload, time.GetUtcNow(), cancellationToken, registry.BehaviourOf(context.JobName));
        try
        {
            await behaviour;
            run.End(time.GetUtcNow(), null);
        }
        catch (Exception exception)
        {
            run.End(time.GetUtcNow(), exception);
            throw;
        }
    }
}

public sealed class TestJobRegistry
{
    private readonly ConcurrentDictionary<string, Func<TestRun, Task>> _behaviours = new();
    private readonly ConcurrentQueue<TestRun> _runs = new();
    private readonly CancellationTokenSource _scenarioEnd = new();
    private TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Cancelled when the scenario ends: releases every run still blocked in <see cref="TestRun.BlockOn"/>.</summary>
    public CancellationToken ScenarioEnd => _scenarioEnd.Token;

    /// <summary>True while a run of this job waits in <see cref="TestRun.BlockOn"/> on something the scenario controls (a gate, the fake clock).</summary>
    public bool IsBlocked(JobId jobId) => (ExternallyBlocked?.Invoke(jobId) ?? false) || _runs.Any(r => r.JobId == jobId && r.IsBlocked);

    /// <summary>Jobs that are not test jobs but wait on a gate the scenario controls: the engine's idle wait does not wait for them either.</summary>
    public Func<JobId, bool>? ExternallyBlocked { get; set; }

    public void EndScenario() => _scenarioEnd.Cancel();

    /// <summary>Waits (up to 10 seconds of real time) until a run matching <paramref name="predicate"/> has started.</summary>
    public async Task<TestRun> WaitForRunAsync(Func<TestRun, bool> predicate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (true)
        {
            var started = Volatile.Read(ref _started).Task;
            if (_runs.FirstOrDefault(predicate) is { } run)
            {
                return run;
            }

            await started.WaitAsync(timeout.Token);
        }
    }

    public IReadOnlyList<TestRun> All => [.. _runs];

    public IReadOnlyList<TestRun> Of(string jobName) => [.. _runs.Where(r => r.JobName == jobName)];

    /// <summary>What the job named <paramref name="jobName"/> does when it runs. Read at execution time, so it can change mid-scenario.</summary>
    public void SetBehaviour(string jobName, Func<TestRun, Task> behaviour) => _behaviours[jobName] = behaviour;

    /// <summary>Every run of the job throws the exception created by <paramref name="exception"/>.</summary>
    public void Throw(string jobName, Func<Exception> exception) => SetBehaviour(jobName, _ => Task.FromException(exception()));

    public Func<TestRun, Task> BehaviourOf(string jobName) => _behaviours.GetValueOrDefault(jobName, _ => Task.CompletedTask);

    /// <summary>
    /// Records a run and starts <paramref name="behaviour"/>. <see cref="WaitForRunAsync"/> sees the run only once the behaviour has run up to
    /// its first wait, so a delay it arms on the fake clock is armed before the scenario moves the clock.
    /// </summary>
    internal (TestRun Run, Task Behaviour) Start(
        JobContext context, string node, JsonObject? payload, DateTimeOffset now, CancellationToken cancellationToken, Func<TestRun, Task>? behaviour = null)
    {
        var run = new TestRun(context, node, payload, now, cancellationToken, ScenarioEnd);
        _runs.Enqueue(run);
        Task running;
        try
        {
            running = behaviour?.Invoke(run) ?? Task.CompletedTask;
        }
        catch (Exception exception)
        {
            running = Task.FromException(exception);
        }

        Interlocked.Exchange(ref _started, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
        return (run, running);
    }
}

/// <summary>One recorded execution attempt of a test job.</summary>
public sealed class TestRun(JobContext context, string node, JsonObject? payload, DateTimeOffset startedAt, CancellationToken cancellationToken, CancellationToken scenarioEnd)
{
    private Task? _blocking;

    public JobContext Context { get; } = context;
    public string JobName => Context.JobName;
    public JobId JobId => Context.JobId;
    public int Attempt => Context.Attempt;
    public string Node { get; } = node;
    public JsonObject? Payload { get; } = payload;
    public DateTimeOffset StartedAt { get; } = startedAt;
    public CancellationToken CancellationToken { get; } = cancellationToken;
    public DateTimeOffset? EndedAt { get; private set; }
    public Exception? Exception { get; private set; }
    public bool IsRunning => EndedAt is null;

    /// <summary>True while the run waits in <see cref="BlockOn"/>: the engine's idle wait does not wait for it.</summary>
    public bool IsBlocked => IsRunning && _blocking is { IsCompleted: false };

    /// <summary>
    /// Waits for <paramref name="task"/> (a gate, a delay on the fake clock), which the scenario completes later. While it waits, the run does
    /// not keep <see cref="CronlynTestContext.WaitUntilIdleAsync"/> busy. Released when the scenario ends.
    /// </summary>
    public Task BlockOn(Task task)
    {
        _blocking = task;
        return task.WaitAsync(scenarioEnd);
    }

    /// <summary>Blocks until the job's token is cancelled (cancellation, timeout or shutdown).</summary>
    public Task BlockUntilCancelled() => BlockOn(Task.Delay(Timeout.Infinite, CancellationToken));

    internal void End(DateTimeOffset now, Exception? exception)
    {
        EndedAt = now;
        Exception = exception;
    }
}
