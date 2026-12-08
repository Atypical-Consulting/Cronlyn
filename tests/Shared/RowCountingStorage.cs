using System.Reflection;
using System.Runtime.ExceptionServices;
using Cronlyn.Storage;

namespace Cronlyn.Testing;

/// <summary>
/// Forwards every call to the inner storage and counts the job rows its reads return (<see cref="IJobStorage.GetJobAsync"/>,
/// <see cref="IJobStorage.GetJobsAsync"/>, <see cref="IJobStorage.QueryJobsAsync"/>) while <see cref="Counting"/> is set in the caller's
/// async flow. A count, a value or a counter reads no job row.
/// </summary>
public class RowCountingStorage : DispatchProxy
{
    private long _rows;

    /// <summary>Set it in an async flow (a middleware around one kind of job) to count the rows read in that flow only.</summary>
    public static AsyncLocal<bool> Counting { get; } = new();

    /// <summary>The job rows read while <see cref="Counting"/> was set.</summary>
    public long Rows => Interlocked.Read(ref _rows);

    internal IJobStorage Inner { get; private set; } = null!;

    internal static RowCountingStorage Wrap(IJobStorage inner, out IJobStorage storage)
    {
        storage = Create<IJobStorage, RowCountingStorage>();
        var counter = (RowCountingStorage)storage;
        counter.Inner = inner;
        return counter;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        object? result;
        try
        {
            result = targetMethod!.Invoke(Inner, args);
        }
        catch (TargetInvocationException e) when (e.InnerException is { } inner)
        {
            ExceptionDispatchInfo.Throw(inner);
            throw;
        }

        return !Counting.Value ? result : result switch
        {
            Task<JobExecution?> one => CountAsync(one, j => j is null ? 0 : 1),
            Task<IReadOnlyList<JobExecution>> many => CountAsync(many, l => l.Count),
            Task<Page<JobExecution>> page => CountAsync(page, p => p.Items.Count),
            _ => result,
        };
    }

    private async Task<T> CountAsync<T>(Task<T> read, Func<T, int> rows)
    {
        var value = await read;
        Interlocked.Add(ref _rows, rows(value));
        return value;
    }
}
