using System.Collections.Concurrent;
using System.Reflection;
using Cronlyn.Storage;

namespace Cronlyn.Specs.Support;

/// <summary>
/// Forwards every call to the inner storage and calls <c>onCall</c> once each call has completed: what the engine wrote is then visible, so
/// <see cref="CronlynTestContext.UntilAsync"/> checks its condition again at that point instead of polling in real time. It also records the
/// counter calls (<see cref="Counters"/>) and can refuse counter writes (<see cref="RefuseCounterWrites"/>).
/// </summary>
public class StorageProbe : DispatchProxy
{
    private IJobStorage _inner = null!;
    private Action _onCall = null!;

    /// <summary>Every <see cref="IJobStorage.IncrementCounterAsync"/> call (key, delta, expiry), in call order.</summary>
    public ConcurrentQueue<(string Key, long Delta, DateTimeOffset ExpiresAt)> Counters { get; } = new();

    /// <summary>The node id of every <see cref="IJobStorage.StopNodeAsync"/> call, in call order.</summary>
    public ConcurrentQueue<string> StoppedNodes { get; } = new();

    /// <summary>While true, a counter write (a delta other than 0) throws <see cref="InvalidOperationException"/>; a read (adding 0) still answers.</summary>
    public bool RefuseCounterWrites { get; set; }

    /// <summary>
    /// Awaited before each <see cref="IJobStorage.QueryJobsAsync"/> call reaches the storage: a step can hold a query (a page boundary of a
    /// bulk run) until it has acted. Null forwards at once.
    /// </summary>
    internal Func<JobQuery, Task>? BeforeQueryJobs { get; set; }

    internal static IJobStorage Wrap(IJobStorage inner, Action onCall)
    {
        var proxy = Create<IJobStorage, StorageProbe>();
        var probe = (StorageProbe)(object)proxy;
        (probe._inner, probe._onCall) = (inner, onCall);
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod!.Name == nameof(IJobStorage.IncrementCounterAsync))
        {
            var (key, delta, expiresAt) = ((string)args![0]!, (long)args[1]!, (DateTimeOffset)args[2]!);
            Counters.Enqueue((key, delta, expiresAt));
            if (RefuseCounterWrites && delta != 0)
            {
                _onCall();
                return Task.FromException<long>(new InvalidOperationException($"The storage refused the write of the counter '{key}'."));
            }
        }

        if (targetMethod.Name == nameof(IJobStorage.StopNodeAsync))
        {
            StoppedNodes.Enqueue((string)args![0]!);
        }

        if (targetMethod.Name == nameof(IJobStorage.QueryJobsAsync) && BeforeQueryJobs is { } before)
        {
            return QueryAfterAsync(before((JobQuery)args![0]!), targetMethod, args);
        }

        object? result;
        try
        {
            result = targetMethod!.Invoke(_inner, args);
        }
        catch (TargetInvocationException exception) when (exception.InnerException is not null)
        {
            _onCall();
            throw exception.InnerException;
        }

        if (result is Task task)
        {
            _ = task.ContinueWith(_ => _onCall(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        else
        {
            _onCall();
        }

        return result;
    }

    private async Task<Page<JobExecution>> QueryAfterAsync(Task before, MethodInfo query, object?[] args)
    {
        await before;
        try
        {
            return await (Task<Page<JobExecution>>)query.Invoke(_inner, args)!;
        }
        finally
        {
            _onCall();
        }
    }
}
