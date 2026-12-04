// The chaos worker, started by Cronlyn.Chaos as separate OS processes on one shared storage, on the real clock.
//   init     creates the Cronlyn tables (EF Core providers) or empties the Redis database (rcsi=1: SQL Server read committed snapshot)
//   enqueue  enqueues jobs in client mode (count, job, ms, keys, idem, idemkeys, parallel, startat)
//   run      runs a node until SIGTERM or SIGKILL (node, workers, nodetimeout, shutdown, recurring, ledger)
//   report   prints every job, the attempts of jobs attempted more than once, and the nodes
// Every option is key=value; provider and conn are always required.
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.ExceptionServices;
using Cronlyn;
using Cronlyn.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

var command = args[0];
var o = args.Skip(1).Select(a => a.Split('=', 2)).ToDictionary(a => a[0], a => a[1]);
var provider = o["provider"];
var conn = o["conn"];
string Opt(string key, string fallback) => o.GetValueOrDefault(key, fallback);
int Int(string key, int fallback) => int.Parse(Opt(key, fallback.ToString(CultureInfo.InvariantCulture)), CultureInfo.InvariantCulture);

void ConfigureDb(DbContextOptionsBuilder b)
{
    _ = provider switch
    {
        "PostgreSQL" => b.UseNpgsql(conn),
        "SQL Server" => b.UseSqlServer(conn),
        "MySQL" => b.UseMySQL(conn),
        _ => throw new ArgumentOutOfRangeException(nameof(provider), provider, null),
    };
}

void Configure(CronlynBuilder c, bool recurring)
{
    if (provider == "Redis")
    {
        c.UseRedis(conn);
    }
    else
    {
        c.Services.AddDbContext<ChaosDbContext>(ConfigureDb);
        c.UseEntityFrameworkCore<ChaosDbContext>();
    }

    c.AddChaosShortJob();
    c.AddChaosLimitedJob(j => j.MaxConcurrency = Int("limit", 3));
    c.AddChaosKeyedJob(j => j.LimitConcurrency(1, perKey: p => p.Key ?? ""));
    if (recurring)
    {
        // Every node must declare it: a node removes the recurring jobs its code does not declare.
        c.AddChaosTickJob(j =>
        {
            j.RunOn("* * * * * *");
            j.Overlap = OverlapPolicy.Allow;
        });
    }
}

switch (command)
{
    case "init":
    {
        if (provider == "Redis")
        {
            await using var redis = await StackExchange.Redis.ConnectionMultiplexer.ConnectAsync(conn + ",allowAdmin=true");
            await redis.GetDatabase().ExecuteAsync("FLUSHDB");
        }
        else
        {
            var options = new DbContextOptionsBuilder<ChaosDbContext>();
            ConfigureDb(options);
            await using var db = new ChaosDbContext(options.Options);
            await db.Database.EnsureCreatedAsync();
            if (provider == "SQL Server" && Opt("rcsi", "0") == "1")
            {
                // Read committed snapshot isolation, as storage-and-clustering.md recommends for several nodes.
                await db.Database.ExecuteSqlRawAsync("ALTER DATABASE CURRENT SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE");
            }
        }

        Console.WriteLine("INIT");
        break;
    }

    case "enqueue":
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddCronlynClient(c => Configure(c, recurring: false));
        await using var sp = services.BuildServiceProvider();
        var count = Int("count", 1);
        var ms = Int("ms", 10);
        var keys = Int("keys", 0);
        var idem = o.GetValueOrDefault("idem");
        var idemKeys = Int("idemkeys", count);
        var job = Opt("job", "short");
        if (o.TryGetValue("startat", out var startAt))
        {
            var wait = DateTimeOffset.FromUnixTimeMilliseconds(long.Parse(startAt, CultureInfo.InvariantCulture)) - DateTimeOffset.UtcNow;
            if (wait > TimeSpan.Zero)
            {
                await Task.Delay(wait);
            }
        }

        var errors = 0;
        var watch = Stopwatch.StartNew();
        await Parallel.ForAsync(0, count, new ParallelOptions { MaxDegreeOfParallelism = Int("parallel", 8) }, async (i, ct) =>
        {
            await using var scope = sp.CreateAsyncScope();
            var jobs = scope.ServiceProvider.GetRequiredService<IJobScheduler>();
            var payload = new ChaosPayload(ms, keys > 0 ? $"k{i % keys}" : null);
            var options = idem is null ? null : new EnqueueOptions { IdempotencyKey = $"{idem}{i % idemKeys}" };
            try
            {
                var id = job switch
                {
                    "limited" => await jobs.EnqueueAsync<ChaosLimited>(payload, options, ct),
                    "keyed" => await jobs.EnqueueAsync<ChaosKeyed>(payload, options, ct),
                    _ => await jobs.EnqueueAsync<ChaosShort>(payload, options, ct),
                };
                if (options is not null)
                {
                    Console.WriteLine($"IDEM {options.IdempotencyKey} {id}");
                }
            }
            catch (Exception exception)
            {
                Interlocked.Increment(ref errors);
                Console.WriteLine($"ERROR {exception.GetType().Name}: {exception.Message.ReplaceLineEndings(" ")}");
            }
        });
        Console.WriteLine($"ENQUEUED {count} {watch.ElapsedMilliseconds} {errors}");
        break;
    }

    case "run":
    {
        var node = o["node"];
        Ledger.Open(o["ledger"], node);
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole(c => c.SingleLine = true);
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Services.Configure<HostOptions>(h => h.ShutdownTimeout = TimeSpan.FromSeconds(Int("shutdown", 10)));
        builder.Services.AddCronlyn(c =>
        {
            Configure(c, recurring: Opt("recurring", "0") == "1");
            c.Node.Name = node;
            c.Node.Workers = Int("workers", c.Node.Workers);
            c.Cluster.NodeTimeout = TimeSpan.FromSeconds(Int("nodetimeout", 60));
        });
        TimedStorage.Decorate(builder.Services);
        using var host = builder.Build();
        await host.StartAsync();
        Console.WriteLine("READY");
        await host.WaitForShutdownAsync();
        Console.WriteLine(TimedStorage.Report());
        break;
    }

    case "report":
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddCronlynClient(c => Configure(c, recurring: false));
        await using var sp = services.BuildServiceProvider();
        await using var scope = sp.CreateAsyncScope();
        var storage = scope.ServiceProvider.GetRequiredService<IJobStorage>();
        string? cursor = null;
        do
        {
            var page = await storage.QueryJobsAsync(new JobQuery { Limit = 1000, Cursor = cursor, OldestFirst = true });
            foreach (var j in page.Items)
            {
                Console.WriteLine($"JOB {j.Id} {j.JobName} {j.State} {j.Attempt} {j.NodeId ?? "-"} {j.OccurrenceKey ?? "-"} {j.IdempotencyKey ?? "-"}");
                if (j.Attempt > 1 || j.State != JobState.Succeeded)
                {
                    foreach (var a in await storage.GetAttemptsAsync(j.Id))
                    {
                        Console.WriteLine($"ATT {j.Id} {a.Number} {a.NodeId} {a.Outcome?.ToString() ?? "-"} {a.CountsTowardRetries} {a.FinishedAt?.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture) ?? "-"}");
                    }
                }
            }

            cursor = page.NextCursor;
        }
        while (cursor is not null);

        foreach (var n in await storage.GetNodesAsync())
        {
            Console.WriteLine($"NODE {n.NodeId} {n.Status}");
        }

        break;
    }

    default:
        throw new ArgumentException($"Unknown command '{command}'.");
}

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

    private static void Write(char kind, JobContext context, string? key)
    {
        lock (Gate)
        {
            _writer?.WriteLine($"{kind} {context.JobId} {context.Attempt} {_node} {DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()} {context.JobName} {key ?? "-"}");
        }
    }
}

/// <summary>
/// Times <see cref="IJobStorage.TryAcquireAsync"/> and <see cref="IJobStorage.AcquireBatchAsync"/> (lock contention, held-back scans) without
/// touching the providers: a hit is a call that claimed at least one job, <c>claimed</c> the jobs those calls claimed.
/// </summary>
public class TimedStorage : DispatchProxy
{
    private static readonly ConcurrentBag<double> Hits = [];
    private static readonly ConcurrentBag<double> Misses = [];
    private static int _errors;
    private static int _claimed;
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

        return $"STATS acquire {Stats("hit", [.. Hits])} {Stats("miss", [.. Misses])} claimed={_claimed} errors={_errors}";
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
                _ => result,
            };
        }
        catch (TargetInvocationException exception)
        {
            ExceptionDispatchInfo.Throw(exception.InnerException!);
            throw;
        }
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
