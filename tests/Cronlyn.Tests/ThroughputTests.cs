using Cronlyn.Engine;
using Cronlyn.Storage;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cronlyn.Tests;

/// <summary>docs/observability.md, "Read cost": the storage calls of a throughput read.</summary>
public class ThroughputTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 13, 40, 30, TimeSpan.Zero);

    [Fact]
    public async Task A_first_read_only_reads_one_counter_per_series_and_bucket_and_a_second_read_only_the_open_buckets()
    {
        var calls = new List<(string Method, long Delta)>();
        var storage = StorageProxy.Create(new InMemoryJobStorage(), (method, args) =>
        {
            calls.Add((method.Name, method.Name == nameof(IJobStorage.IncrementCounterAsync) ? (long)args[1]! : 0));
            return null;
        });
        var throughput = new Throughput(new SecretRedactor([]), NullLogger<Throughput>.Instance);

        await throughput.ReadAsync(storage, ThroughputRange.LastHour, Now, TestContext.Current.CancellationToken);

        calls.Count.ShouldBe(60 * 6);
        calls.ShouldAllBe(c => c.Method == nameof(IJobStorage.IncrementCounterAsync) && c.Delta == 0);

        calls.Clear();
        await throughput.ReadAsync(storage, ThroughputRange.LastHour, Now, TestContext.Current.CancellationToken);

        calls.Count.ShouldBe(2 * 6); // 13:39 and 13:40 can still change; 13:38 ended more than a minute ago
    }
}
