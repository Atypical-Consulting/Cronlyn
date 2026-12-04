using BenchmarkDotNet.Attributes;
using Cronlyn.Specs.Steps.Storage;
using Cronlyn.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Benchmarks;

/// <summary>
/// The storage hot paths, one provider at a time, against a real server in a container (one per server for the whole run).
/// Every case starts on a fresh database holding <see cref="Backlog"/> enqueued jobs, so the claim query works on a real queue.
/// Each invocation does <see cref="Ops"/> operations one after another; the reported time is per operation.
/// </summary>
[Config(typeof(StorageConfig))]
public class StorageBenchmarks
{
    public const int Ops = 50;
    private const int Backlog = 1000;
    private static readonly string[] Names = ["bench"];
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private ServiceProvider? _root;
    private AsyncServiceScope _scope;
    private IJobStorage _storage = null!;
    private readonly List<JobLease> _leases = [];
    private int _sequence;

    [ParamsSource(nameof(Providers))]
    public string Provider { get; set; } = "";

    /// <summary><c>CRONLYN_BENCH_PROVIDERS</c> (comma-separated) restricts the providers.</summary>
    public static IEnumerable<string> Providers
        => Environment.GetEnvironmentVariable("CRONLYN_BENCH_PROVIDERS")?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
           ?? ["InMemory", "SQLite", "PostgreSQL", "SQL Server", "MySQL", "Redis"];

    [GlobalSetup]
    public void Setup()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        switch (Provider)
        {
            case "InMemory":
                services.AddCronlyn(c => c.UseInMemory());
                break;
            case "Redis":
                var redis = TestDatabases.RedisAsync().GetAwaiter().GetResult();
                services.AddCronlyn(c => c.UseRedis(redis));
                break;
            default:
                var configure = TestDatabases.ConfigureAsync(Provider).GetAwaiter().GetResult();
                TestDatabases.CreateTablesAsync(configure).GetAwaiter().GetResult();
                services.AddDbContext<CronlynTestDbContext>(configure);
                services.AddCronlyn(c => c.UseEntityFrameworkCore<CronlynTestDbContext>());
                break;
        }

        _root = services.BuildServiceProvider();
        _scope = _root.CreateAsyncScope();
        _storage = _scope.ServiceProvider.GetRequiredService<IJobStorage>();
        EnqueueMany(Backlog);
        EnqueueMany(Backlog, tenants: true);
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _scope.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _root?.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    [IterationSetup(Targets = [nameof(Claim), nameof(ClaimBatch), nameof(ClaimAndComplete)])]
    public void RefillQueue() => EnqueueMany(Ops);

    [IterationSetup(Target = nameof(ClaimBatchTenants))]
    public void RefillTenantQueue() => EnqueueMany(Ops, tenants: true);

    [IterationSetup(Target = nameof(Complete))]
    public void ClaimForComplete()
    {
        EnqueueMany(Ops);
        _leases.Clear();
        for (var i = 0; i < Ops; i++)
        {
            _leases.Add(_storage.TryAcquireAsync(Request()).GetAwaiter().GetResult()!);
        }
    }

    /// <summary>One job enqueued (a client's <c>EnqueueAsync</c> minus serialization).</summary>
    [Benchmark(OperationsPerInvoke = Ops)]
    public async Task Enqueue()
    {
        for (var i = 0; i < Ops; i++)
        {
            await _storage.EnqueueAsync(NewJob());
        }
    }

    /// <summary>One job claimed with <see cref="IJobStorage.TryAcquireAsync"/>: how a node claimed jobs before batch claims.</summary>
    [Benchmark(OperationsPerInvoke = Ops)]
    public async Task Claim()
    {
        for (var i = 0; i < Ops; i++)
        {
            _ = await _storage.TryAcquireAsync(Request()) ?? throw new InvalidOperationException("Nothing to claim.");
        }
    }

    /// <summary>Jobs claimed 20 at a time with <see cref="IJobStorage.AcquireBatchAsync"/>, as a node with 20 free workers does.</summary>
    [Benchmark(OperationsPerInvoke = Ops)]
    public async Task ClaimBatch()
    {
        for (var claimed = 0; claimed < Ops;)
        {
            var batch = await _storage.AcquireBatchAsync(Request(), Math.Min(20, Ops - claimed));
            claimed += batch.Count > 0 ? batch.Count : throw new InvalidOperationException("Nothing to claim.");
        }
    }

    /// <summary>As <see cref="ClaimBatch"/>, in a queue whose jobs belong to 10 tenants: the claims go round-robin between them.</summary>
    [Benchmark(OperationsPerInvoke = Ops)]
    public async Task ClaimBatchTenants()
    {
        for (var claimed = 0; claimed < Ops;)
        {
            var batch = await _storage.AcquireBatchAsync(Request("tenants"), Math.Min(20, Ops - claimed));
            claimed += batch.Count > 0 ? batch.Count : throw new InvalidOperationException("Nothing to claim.");
        }
    }

    /// <summary>One attempt completed as succeeded (fenced update of the job and its attempt).</summary>
    [Benchmark(OperationsPerInvoke = Ops)]
    public async Task Complete()
    {
        foreach (var lease in _leases)
        {
            await _storage.CompleteAttemptAsync(lease, Succeeded);
        }
    }

    /// <summary>A job's whole storage life on a node: claimed alone, then completed.</summary>
    [Benchmark(OperationsPerInvoke = Ops)]
    public async Task ClaimAndComplete()
    {
        for (var i = 0; i < Ops; i++)
        {
            var lease = await _storage.TryAcquireAsync(Request()) ?? throw new InvalidOperationException("Nothing to claim.");
            await _storage.CompleteAttemptAsync(lease, Succeeded);
        }
    }

    private static readonly AttemptCompletion Succeeded = new() { Outcome = AttemptOutcome.Succeeded, NewState = JobState.Succeeded, FinishedAt = T0.AddMinutes(1) };

    private static AcquireRequest Request(string queue = "default") => new() { NodeId = "bench-node", Queues = [queue], JobNames = Names, Now = T0.AddMinutes(1) };

    private NewJob NewJob(bool tenant = false)
    {
        var created = T0.AddTicks(Interlocked.Increment(ref _sequence));
        return new NewJob
        {
            Id = new JobId(Guid.CreateVersion7(created)),
            JobName = "bench",
            State = JobState.Enqueued,
            CreatedAt = created,
            DueAt = created,
            Payload = """{"orderId":12345,"customer":"ACME"}""",
            Queue = tenant ? "tenants" : "default",
            Tenant = tenant ? $"tenant-{_sequence % 10}" : null,
        };
    }

    private void EnqueueMany(int count, bool tenants = false)
    {
        for (var i = 0; i < count; i++)
        {
            _storage.EnqueueAsync(NewJob(tenants)).GetAwaiter().GetResult();
        }
    }
}
