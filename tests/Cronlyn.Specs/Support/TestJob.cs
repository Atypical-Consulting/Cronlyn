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
        var run = registry.Start(context, node.Name, payload, time.GetUtcNow(), cancellationToken);
        try
        {
            await registry.BehaviourOf(context.JobName)(run);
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

    public IReadOnlyList<TestRun> All => [.. _runs];

    public IReadOnlyList<TestRun> Of(string jobName) => [.. _runs.Where(r => r.JobName == jobName)];

    /// <summary>What the job named <paramref name="jobName"/> does when it runs. Read at execution time, so it can change mid-scenario.</summary>
    public void SetBehaviour(string jobName, Func<TestRun, Task> behaviour) => _behaviours[jobName] = behaviour;

    /// <summary>Every run of the job throws the exception created by <paramref name="exception"/>.</summary>
    public void Throw(string jobName, Func<Exception> exception) => SetBehaviour(jobName, _ => Task.FromException(exception()));

    public Func<TestRun, Task> BehaviourOf(string jobName) => _behaviours.GetValueOrDefault(jobName, _ => Task.CompletedTask);

    internal TestRun Start(JobContext context, string node, JsonObject? payload, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var run = new TestRun(context, node, payload, now, cancellationToken);
        _runs.Enqueue(run);
        return run;
    }
}

/// <summary>One recorded execution attempt of a test job.</summary>
public sealed class TestRun(JobContext context, string node, JsonObject? payload, DateTimeOffset startedAt, CancellationToken cancellationToken)
{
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

    internal void End(DateTimeOffset now, Exception? exception)
    {
        EndedAt = now;
        Exception = exception;
    }
}
