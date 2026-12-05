using System.Reflection;
using Cronlyn.Storage;

namespace Cronlyn.Specs.Support;

/// <summary>
/// Forwards every call to the inner storage and calls <c>onCall</c> once each call has completed: what the engine wrote is then visible, so
/// <see cref="CronlynTestContext.UntilAsync"/> checks its condition again at that point instead of polling in real time.
/// </summary>
public class StorageProbe : DispatchProxy
{
    private IJobStorage _inner = null!;
    private Action _onCall = null!;

    internal static IJobStorage Wrap(IJobStorage inner, Action onCall)
    {
        var proxy = Create<IJobStorage, StorageProbe>();
        var probe = (StorageProbe)(object)proxy;
        (probe._inner, probe._onCall) = (inner, onCall);
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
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
}
