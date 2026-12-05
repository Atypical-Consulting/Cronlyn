using System.Reflection;
using System.Threading.Channels;
using Cronlyn.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Cronlyn.Specs.Steps.Core;

/// <summary>
/// ExecutionAndReliability.feature, "An outcome is recorded after the storage comes back": a node retries recording an outcome, with
/// backoff (docs/execution.md: 1, 2, 4, 8, 16 seconds, then every 30), until the storage answers. On the fake clock, without real waits:
/// the storage holds each attempt to record the outcome until the step fails it, and failing it runs the node's catch block inline, so
/// its backoff timer is armed when the step moves the clock to the next try. Never waits for idle while the storage is down, since the
/// node is not idle until the outcome is recorded.
/// </summary>
[Binding]
public sealed class OutageSteps(CronlynTestContext context)
{
    private FailingCompletions? _storage;
    private DateTimeOffset _lastFailureAt;

    /// <summary>When the node tries again after its <paramref name="failures"/>-th failed attempt (docs/execution.md, reference.md).</summary>
    private DateTimeOffset NextTry(int failures) => _lastFailureAt + TimeSpan.FromSeconds(Math.Min(1 << Math.Min(failures - 1, 5), 30));

    [Given(@"^the storage fails every attempt to record a job's outcome$")]
    public void GivenTheStorageFailsToRecordOutcomes()
    {
        var storage = FailingCompletions.Wrap(context.SharedInMemoryStorage);
        _storage = (FailingCompletions)(object)storage;
        _storage.Down = true;
        context.Storage = cronlyn =>
        {
            cronlyn.Services.RemoveAll<IJobStorage>();
            cronlyn.Services.AddSingleton(storage);
        };
    }

    [When(@"^""([^""]+)"" runs and succeeds during the outage$")]
    public async Task WhenTheJobRunsDuringTheOutage(string name)
    {
        await context.EnqueueAsync(name);
        await _storage!.FailNextAsync();
        _lastFailureAt = context.Clock.GetUtcNow();
        context.Runs.Of(name).ShouldContain(r => r.JobId == context.LastJobId && r.Exception == null && !r.IsRunning);
    }

    [When(@"^(\d+) seconds pass on the node's clock$")]
    public async Task WhenSecondsPass(int seconds)
    {
        var end = context.Clock.GetUtcNow().AddSeconds(seconds);
        while (NextTry(_storage!.FailedCompletions) is var next && next <= end)
        {
            context.Clock.SetUtcNow(next);
            await _storage.FailNextAsync();
            _lastFailureAt = next;
        }

        context.Clock.SetUtcNow(end);
    }

    [Then(@"^""([^""]+)"" is still running in the storage, and its node keeps trying to record the outcome$")]
    public async Task ThenTheJobIsStillRunning(string name)
    {
        var job = (await context.SharedInMemoryStorage.GetJobAsync(context.LastJobId!.Value)).ShouldNotBeNull();
        (job.JobName, job.State).ShouldBe((name, JobState.Running));
        _storage!.FailedCompletions.ShouldBe(4); // at 0, 1, 3 and 7 seconds
    }

    [When(@"^the storage comes back$")]
    public void WhenTheStorageComesBack() => _storage!.Down = false;

    [Then(@"^""([^""]+)"" is recorded as succeeded within (\d+) seconds$")]
    public async Task ThenTheJobIsRecorded(string name, int seconds)
    {
        var id = context.LastJobId!.Value;
        var next = NextTry(_storage!.FailedCompletions);
        next.ShouldBeLessThanOrEqualTo(context.Clock.GetUtcNow().AddSeconds(seconds), "the node's next try");
        context.Clock.SetUtcNow(next);
        await context.WaitUntilIdleAsync(); // the try reaches the storage, which is back: the job's execution ends

        var job = (await context.SharedInMemoryStorage.GetJobAsync(id)).ShouldNotBeNull();
        (job.JobName, job.State).ShouldBe((name, JobState.Succeeded));
        (await context.SharedInMemoryStorage.GetAttemptsAsync(id)).Count.ShouldBe(1);
    }
}

/// <summary>
/// Forwards to the inner storage, except <see cref="IJobStorage.CompleteAttemptAsync"/> while <see cref="Down"/> is set: that call waits until
/// <see cref="FailNextAsync"/> fails it.
/// </summary>
public class FailingCompletions : DispatchProxy
{
    private readonly Channel<TaskCompletionSource<bool>> _calls = Channel.CreateUnbounded<TaskCompletionSource<bool>>();
    private IJobStorage _inner = null!;
    private int _failed;

    private volatile bool _down;

    public bool Down { get => _down; set => _down = value; }

    public int FailedCompletions => Volatile.Read(ref _failed);

    internal static IJobStorage Wrap(IJobStorage inner)
    {
        var proxy = Create<IJobStorage, FailingCompletions>();
        ((FailingCompletions)(object)proxy)._inner = inner;
        return proxy;
    }

    /// <summary>
    /// Waits for the node's next attempt to record an outcome and fails it. The node awaits that call, so its catch block (log, then arm the
    /// backoff timer on the fake clock) runs inline, before this method returns.
    /// </summary>
    public async Task FailNextAsync()
    {
        var call = await _calls.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        Interlocked.Increment(ref _failed);
        call.SetException(new IOException("The storage is unreachable (simulated outage)."));
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod!.Name == nameof(IJobStorage.CompleteAttemptAsync) && Down)
        {
            // Without RunContinuationsAsynchronously: FailNextAsync runs the node's continuation on its own thread.
            var call = new TaskCompletionSource<bool>();
            _calls.Writer.TryWrite(call);
            return call.Task;
        }

        try
        {
            return targetMethod.Invoke(_inner, args);
        }
        catch (TargetInvocationException exception) when (exception.InnerException is not null)
        {
            throw exception.InnerException;
        }
    }
}
