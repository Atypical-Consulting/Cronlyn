using BenchmarkDotNet.Attributes;
using Cronlyn.Engine;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Benchmarks;

/// <summary>CPU-only hot paths: cron occurrences (every node, every cycle, per recurring job) and the client's enqueue with payload serialization.</summary>
[Config(typeof(CpuConfig))]
[MemoryDiagnoser]
public class CoreBenchmarks
{
    private static readonly DateTimeOffset From = new(2026, 3, 29, 0, 0, 0, TimeSpan.Zero); // a DST change in Europe/Brussels
    private CronSchedule _everyFiveMinutes = null!;
    private CronSchedule _weekdaysBrussels = null!;
    private ServiceProvider _services = null!;
    private IJobScheduler _scheduler = null!;
    private readonly OrderPayload _payload = new(12345, "ACME", [new("SKU-1", 2), new("SKU-2", 1)]);

    [GlobalSetup]
    public void Setup()
    {
        _everyFiveMinutes = CronSchedule.Parse("*/5 * * * *", null);
        _weekdaysBrussels = CronSchedule.Parse("30 8 * * 1-5", "Europe/Brussels");
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddCronlynClient(c => c.UseInMemory().AddBenchOrderJob());
        _services = services.BuildServiceProvider();
        _scheduler = _services.GetRequiredService<IJobScheduler>();
    }

    [GlobalCleanup]
    public void Cleanup() => _services.Dispose();

    [Benchmark]
    public object CronParse() => CronSchedule.Parse("0 */2 * * 1-5", "Europe/Brussels");

    [Benchmark]
    public DateTimeOffset? CronNextUtc() => _everyFiveMinutes.Next(From);

    [Benchmark]
    public DateTimeOffset? CronNextTimeZone() => _weekdaysBrussels.Next(From);

    /// <summary>What the scheduler loop asks on every cycle: the occurrences since the last one (here one minute, none due).</summary>
    [Benchmark]
    public int CronBetweenOneCycle() => _everyFiveMinutes.Between(From.AddMinutes(1), From.AddMinutes(2), 1000).Count;

    /// <summary>The client's enqueue on in-memory storage: options, payload serialization (source-generated JSON), metadata, storage insert.</summary>
    [Benchmark]
    public Task<JobId> EnqueueWithPayload() => _scheduler.EnqueueAsync<BenchOrder>(_payload);
}

public sealed record OrderLine(string Sku, int Quantity);

public sealed record OrderPayload(int OrderId, string Customer, IReadOnlyList<OrderLine> Lines);

[CronlynJob("bench-order")]
public sealed class BenchOrder : IJob<OrderPayload>
{
    public Task ExecuteAsync(OrderPayload payload, JobContext context, CancellationToken cancellationToken) => Task.CompletedTask;
}
