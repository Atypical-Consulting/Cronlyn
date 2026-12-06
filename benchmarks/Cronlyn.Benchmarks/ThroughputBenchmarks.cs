using BenchmarkDotNet.Attributes;
using Cronlyn.Specs.Steps.Storage;
using Cronlyn.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Benchmarks;

/// <summary>
/// <see cref="IJobScheduler.GetThroughputAsync"/> over <see cref="ThroughputRange.LastHour"/>, one provider at a time, on the real clock.
/// <see cref="FirstRead"/> is the first read of a process (one counter read per series and minute, 360 in all); <see cref="NextRead"/>
/// follows it, when the closed minutes are kept in memory and only the open ones are read again. Each iteration starts a new service
/// provider, so a new scheduler, after one warm-up round trip to the storage.
/// </summary>
[Config(typeof(StorageConfig))]
public class ThroughputBenchmarks
{
    private Action<IServiceCollection> _register = null!;
    private ServiceProvider? _root;
    private AsyncServiceScope _scope;
    private IJobScheduler _scheduler = null!;

    [ParamsSource(nameof(Providers))]
    public string Provider { get; set; } = "";

    /// <summary><c>CRONLYN_BENCH_PROVIDERS</c> (comma-separated) restricts the providers.</summary>
    public static IEnumerable<string> Providers
        => Environment.GetEnvironmentVariable("CRONLYN_BENCH_PROVIDERS")?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
           ?? ["SQLite", "PostgreSQL", "SQL Server", "MySQL", "Redis"];

    [GlobalSetup]
    public void Setup()
    {
        if (Provider == "Redis")
        {
            var redis = TestDatabases.RedisAsync().GetAwaiter().GetResult();
            _register = s => s.AddCronlyn(c => c.UseRedis(redis));
            return;
        }

        var configure = TestDatabases.ConfigureAsync(Provider).GetAwaiter().GetResult();
        TestDatabases.CreateTablesAsync(configure).GetAwaiter().GetResult();
        _register = s =>
        {
            s.AddDbContext<CronlynTestDbContext>(configure);
            s.AddCronlyn(c => c.UseEntityFrameworkCore<CronlynTestDbContext>());
        };
    }

    [IterationSetup(Target = nameof(FirstRead))]
    public void NewScheduler()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        _register(services);
        _root = services.BuildServiceProvider();
        _scope = _root.CreateAsyncScope();
        _scheduler = _scope.ServiceProvider.GetRequiredService<IJobScheduler>();
        _ = _scope.ServiceProvider.GetRequiredService<IJobStorage>().IncrementCounterAsync("bench:warm-up", 0, DateTimeOffset.UtcNow.AddHours(1)).GetAwaiter().GetResult();
    }

    [IterationSetup(Target = nameof(NextRead))]
    public void NewSchedulerAfterFirstRead()
    {
        NewScheduler();
        _ = _scheduler.GetThroughputAsync(ThroughputRange.LastHour).GetAwaiter().GetResult();
    }

    [IterationCleanup]
    public void DisposeScheduler()
    {
        _scope.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _root?.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    /// <summary>The first <see cref="ThroughputRange.LastHour"/> read of a process.</summary>
    [Benchmark]
    public Task<IReadOnlyList<ThroughputBucket>> FirstRead() => _scheduler.GetThroughputAsync(ThroughputRange.LastHour);

    /// <summary>The read that follows it.</summary>
    [Benchmark]
    public Task<IReadOnlyList<ThroughputBucket>> NextRead() => _scheduler.GetThroughputAsync(ThroughputRange.LastHour);
}
