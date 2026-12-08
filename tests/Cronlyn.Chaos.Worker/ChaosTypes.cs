using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.ExceptionServices;
using Cronlyn.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Chaos.Worker;

public sealed class ChaosDbContext(DbContextOptions<ChaosDbContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.ApplyCronlynConfiguration();
}

public sealed record ChaosPayload(int DurationMs, string? Key = null);

[CronlynJob("chaos-short")]
public sealed class ChaosShort : IJob<ChaosPayload>
{
    public Task ExecuteAsync(ChaosPayload payload, JobContext context, CancellationToken cancellationToken)
        => Ledger.RunAsync(context, payload.DurationMs, cancellationToken);
}

[CronlynJob("chaos-limited")]
public sealed class ChaosLimited : IJob<ChaosPayload>
{
    public Task ExecuteAsync(ChaosPayload payload, JobContext context, CancellationToken cancellationToken)
        => Ledger.RunAsync(context, payload.DurationMs, cancellationToken);
}

[CronlynJob("chaos-keyed")]
public sealed class ChaosKeyed : IJob<ChaosPayload>
{
    public Task ExecuteAsync(ChaosPayload payload, JobContext context, CancellationToken cancellationToken)
        => Ledger.RunAsync(context, payload.DurationMs, cancellationToken, payload.Key);
}

/// <summary>The merge job of the load harness's fan-out (mode=fanout): writes <c>M</c> to the ledger with the counts.</summary>
[CronlynJob("chaos-merge")]
public sealed class ChaosMerge : IJob<FanOutCounts>
{
    public Task ExecuteAsync(FanOutCounts payload, JobContext context, CancellationToken cancellationToken)
    {
        Ledger.Write('M', context, $"{payload.Succeeded}/{payload.Failed}");
        return Task.CompletedTask;
    }
}

/// <summary>Counts the executions of the fan-in check, and marks their async flow so that <see cref="TimedStorage"/> counts the job rows they read.</summary>
public sealed class FanInCounter : IJobMiddleware
{
    public async Task InvokeAsync(JobContext context, JobDelegate next)
    {
        TimedStorage.InFanIn.Value = context.JobName == "cronlyn-fan-in";
        if (TimedStorage.InFanIn.Value)
        {
            TimedStorage.FanInCheck();
        }

        await next(context);
    }
}

[CronlynJob("chaos-tick")]
public sealed class ChaosTick : IJob
{
    public Task ExecuteAsync(JobContext context, CancellationToken cancellationToken) => Ledger.RunAsync(context, 0, cancellationToken);
}

/// <summary>
/// One line per event, in a file of this node (outside the storage under test, so faults cannot touch it):
/// <c>S|E|C jobId attempt node unixMs jobName key</c> for start, end and cancelled. Flushed on every line: a SIGKILL loses nothing written.
/// </summary>
public static class Ledger
{
    private static readonly Lock Gate = new();
    private static StreamWriter? _writer;
    private static string _node = "";

    public static void Open(string directory, string node)
    {
        _node = node;
        _writer = new StreamWriter(new FileStream(Path.Combine(directory, node + ".log"), FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
    }

    public static async Task RunAsync(JobContext context, int ms, CancellationToken cancellationToken, string? key = null)
    {
        Write('S', context, key);
        try
        {
            if (ms > 0)
            {
                await Task.Delay(ms, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            Write('C', context, key);
            throw;
        }

        Write('E', context, key);
    }

    public static void Write(char kind, JobContext context, string? key)
    {
        lock (Gate)
        {
            _writer?.WriteLine($"{kind} {context.JobId} {context.Attempt} {_node} {DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()} {context.JobName} {key ?? "-"}");
        }
    }
}

/// <summary>
/// Times <see cref="IJobStorage.TryAcquireAsync"/> and <see cref="IJobStorage.AcquireBatchAsync"/> (lock contention, held-back scans) without
/// touching the providers: a hit is a call that claimed at least one job, <c>claimed</c> the jobs those calls claimed. Also counts the job rows
/// read by the executions of the fan-in check (<see cref="FanInCounter"/>).
/// </summary>
public class TimedStorage : DispatchProxy
{
    private static readonly ConcurrentBag<double> Hits = [];
    private static readonly ConcurrentBag<double> Misses = [];
    private static int _errors;
    private static int _claimed;
    private static long _fanInChecks;
    private static long _fanInRows;

    public static AsyncLocal<bool> InFanIn { get; } = new();

    public static void FanInCheck() => Interlocked.Increment(ref _fanInChecks);
    private IJobStorage _inner = null!;

    public static void Decorate(IServiceCollection services)
    {
        var descriptor = services.Last(d => d.ServiceType == typeof(IJobStorage));
        services.Remove(descriptor);
        Func<IServiceProvider, object> inner;
        if (descriptor.ImplementationType is { } type)
        {
            services.Add(new ServiceDescriptor(type, type, descriptor.Lifetime));
            inner = sp => sp.GetRequiredService(type);
        }
        else
        {
            inner = descriptor.ImplementationFactory!;
        }

        services.Add(new ServiceDescriptor(typeof(IJobStorage), sp =>
        {
            var proxy = Create<IJobStorage, TimedStorage>();
            ((TimedStorage)(object)proxy)._inner = (IJobStorage)inner(sp);
            return proxy;
        }, descriptor.Lifetime));
    }

    public static string Report()
    {
        static string Stats(string name, double[] ms)
        {
            Array.Sort(ms);
            return ms.Length == 0
                ? $"{name}=0"
                : string.Create(CultureInfo.InvariantCulture, $"{name}={ms.Length} avg={ms.Average():F1} p50={ms[ms.Length / 2]:F1} p99={ms[(int)(ms.Length * 0.99)]:F1} max={ms[^1]:F1}");
        }

        return $"STATS acquire {Stats("hit", [.. Hits])} {Stats("miss", [.. Misses])} claimed={_claimed} errors={_errors} fanin checks={_fanInChecks} rows={_fanInRows}";
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        try
        {
            var started = Stopwatch.GetTimestamp();
            var result = targetMethod!.Invoke(_inner, args);
            return targetMethod.Name switch
            {
                nameof(IJobStorage.TryAcquireAsync) => TrackAsync((Task<JobLease?>)result!, started),
                nameof(IJobStorage.AcquireBatchAsync) => TrackBatchAsync((Task<IReadOnlyList<JobLease>>)result!, started),
                _ when !InFanIn.Value => result,
                _ => result switch
                {
                    Task<JobExecution?> one => RowsAsync(one, j => j is null ? 0 : 1),
                    Task<IReadOnlyList<JobExecution>> many => RowsAsync(many, l => l.Count),
                    Task<Page<JobExecution>> page => RowsAsync(page, p => p.Items.Count),
                    _ => result,
                },
            };
        }
        catch (TargetInvocationException exception)
        {
            ExceptionDispatchInfo.Throw(exception.InnerException!);
            throw;
        }
    }

    private static async Task<T> RowsAsync<T>(Task<T> read, Func<T, int> rows)
    {
        var value = await read;
        Interlocked.Add(ref _fanInRows, rows(value));
        return value;
    }

    private static async Task<JobLease?> TrackAsync(Task<JobLease?> task, long started)
        => (await TrackBatchAsync(OneAsync(task), started)) is [var one] ? one : null;

    private static async Task<IReadOnlyList<JobLease>> OneAsync(Task<JobLease?> task) => await task is { } lease ? [lease] : [];

    private static async Task<IReadOnlyList<JobLease>> TrackBatchAsync(Task<IReadOnlyList<JobLease>> task, long started)
    {
        try
        {
            var leases = await task;
            (leases.Count == 0 ? Misses : Hits).Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            Interlocked.Add(ref _claimed, leases.Count);
            return leases;
        }
        catch
        {
            Interlocked.Increment(ref _errors);
            throw;
        }
    }
}
