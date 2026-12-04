using System.Reflection;
using Cronlyn.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Cronlyn.Specs.Steps.Core;

/// <summary>
/// ExecutionAndReliability.feature, "An outcome is recorded after the storage comes back": a node retries recording an outcome, with
/// backoff (1, 2, 4... up to 30 seconds), until the storage answers. On the fake clock; never waits for idle while the storage is down,
/// since the node is not idle until the outcome is recorded.
/// </summary>
[Binding]
public sealed class OutageSteps(CronlynTestContext context)
{
    private FailingCompletions? _storage;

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
        await CronlynTestContext.EventuallyAsync(() => Task.FromResult(_storage!.FailedCompletions >= 1), "the node tried to record the outcome");
        context.Runs.Of(name).ShouldContain(r => r.JobId == context.LastJobId && r.Exception == null && !r.IsRunning);
    }

    [When(@"^(\d+) seconds pass on the node's clock$")]
    public async Task WhenSecondsPass(int seconds)
    {
        var failed = _storage!.FailedCompletions;
        for (var i = 0; i < seconds; i++)
        {
            context.Clock.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(10); // let the node's retry run
        }

        // 1 + 2 + 4 seconds of backoff fit in 10 seconds: at least 2 more tries.
        await CronlynTestContext.EventuallyAsync(() => Task.FromResult(_storage.FailedCompletions >= failed + 2), "the node retried");
    }

    [Then(@"^""([^""]+)"" is still running in the storage, and its node keeps trying to record the outcome$")]
    public async Task ThenTheJobIsStillRunning(string name)
    {
        var job = (await context.SharedInMemoryStorage.GetJobAsync(context.LastJobId!.Value)).ShouldNotBeNull();
        (job.JobName, job.State).ShouldBe((name, JobState.Running));
        _storage!.FailedCompletions.ShouldBeGreaterThanOrEqualTo(3);
    }

    [When(@"^the storage comes back$")]
    public void WhenTheStorageComesBack() => _storage!.Down = false;

    [Then(@"^""([^""]+)"" is recorded as succeeded within (\d+) seconds$")]
    public async Task ThenTheJobIsRecorded(string name, int seconds)
    {
        var id = context.LastJobId!.Value;
        for (var i = 0; i < seconds && (await context.SharedInMemoryStorage.GetJobAsync(id))!.State == JobState.Running; i++)
        {
            context.Clock.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(10);
        }

        await CronlynTestContext.EventuallyAsync(
            async () => (await context.SharedInMemoryStorage.GetJobAsync(id))!.State == JobState.Succeeded, $"'{name}' is recorded as succeeded");
        (await context.SharedInMemoryStorage.GetAttemptsAsync(id)).Count.ShouldBe(1);
    }
}

/// <summary>Forwards to the inner storage, except <see cref="IJobStorage.CompleteAttemptAsync"/>, which fails while <see cref="Down"/> is set.</summary>
public class FailingCompletions : DispatchProxy
{
    private IJobStorage _inner = null!;
    private int _failed;

    private volatile bool _down;

    public bool Down { get => _down; set => _down = value; }

    public int FailedCompletions => Volatile.Read(ref _failed);

    public static IJobStorage Wrap(IJobStorage inner)
    {
        var proxy = Create<IJobStorage, FailingCompletions>();
        ((FailingCompletions)(object)proxy)._inner = inner;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod!.Name == nameof(IJobStorage.CompleteAttemptAsync) && Down)
        {
            Interlocked.Increment(ref _failed);
            return Task.FromException<bool>(new IOException("The storage is unreachable (simulated outage)."));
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
