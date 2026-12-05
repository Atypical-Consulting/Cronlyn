using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;

namespace Cronlyn.Benchmarks;

// The library-agnostic part of the comparison, compiled into Cronlyn.Benchmarks and into Cronlyn.Benchmarks.TickerQ
// (which runs TickerQ in its own process, on EF Core 10), so that every library is measured by the same code.

/// <summary>
/// The two scenarios of the comparison: <c>enqueue</c> stores <see cref="Jobs"/> no-op jobs from <see cref="Callers"/> concurrent
/// callers with no worker running and reports jobs per second; <c>latency</c> runs one node with <see cref="Workers"/> workers in
/// the same process, enqueues one no-op job at a time and reports the median time from the enqueue call to the start of the job.
/// </summary>
internal static class CompareScenarios
{
    public const int Workers = 20;
    public const int Jobs = 10_000;
    private const int Callers = 8;
    private const int EnqueueWarmup = 500;
    private const int Samples = 200;
    private const int LatencyWarmup = 20;

    /// <summary>Starts <paramref name="contender"/> on <paramref name="connection"/> and measures <paramref name="scenario"/>.</summary>
    public static async Task<Measurement> MeasureAsync(Contender contender, string connection, string scenario)
    {
        if (scenario == "enqueue")
        {
            await contender.StartAsync(connection, server: false);
            await EnqueueManyAsync(contender, EnqueueWarmup, -EnqueueWarmup);
            var watch = Stopwatch.StartNew();
            await EnqueueManyAsync(contender, Jobs, 0);
            return new Measurement(Math.Round(Jobs / watch.Elapsed.TotalSeconds), 0, Jobs, contender.Version, Environment.Version.ToString());
        }

        await contender.StartAsync(connection, server: true);
        await MeasureLatencyAsync(contender, LatencyWarmup, -LatencyWarmup);
        var latencies = (await MeasureLatencyAsync(contender, Samples, 0)).Order().ToArray();
        return new Measurement(Percentile(latencies, 0.50), Percentile(latencies, 0.95), Samples, contender.Version, Environment.Version.ToString());
    }

    /// <summary>Enqueues <paramref name="count"/> jobs from <see cref="Callers"/> concurrent callers, one job per call.</summary>
    private static Task EnqueueManyAsync(Contender contender, int count, int firstId)
        => Parallel.ForAsync(0, count, new ParallelOptions { MaxDegreeOfParallelism = Callers }, async (i, _) => await contender.EnqueueAsync(firstId + i));

    /// <summary>One job at a time: enqueue, wait for its start, let the node go idle again (50 ms), next.</summary>
    private static async Task<List<double>> MeasureLatencyAsync(Contender contender, int count, int firstId)
    {
        var latencies = new List<double>(count);
        for (var i = 0; i < count; i++)
        {
            var started = Probe.Expect(firstId + i);
            var before = Stopwatch.GetTimestamp();
            await contender.EnqueueAsync(firstId + i);
            var at = await started.WaitAsync(TimeSpan.FromSeconds(60));
            latencies.Add(Math.Round(Stopwatch.GetElapsedTime(before, at).TotalMilliseconds, 2));
            await Task.Delay(50);
        }

        return latencies;
    }

    private static double Percentile(double[] sorted, double p) => sorted.Length == 0 ? 0 : sorted[Math.Min(sorted.Length - 1, (int)Math.Ceiling(p * sorted.Length) - 1)];
}

/// <summary>
/// What a scenario measured: jobs per second (enqueue) or the median and 95th percentile in ms (latency), with the library's version
/// and the .NET runtime the measurement ran on (TickerQ's child process runs on .NET 10).
/// </summary>
internal sealed record Measurement(double Value, double P95, int Count, string Version, string Runtime);

/// <summary>Where every library's no-op job reports that it started, stamped with <see cref="Stopwatch.GetTimestamp"/>.</summary>
public static class Probe
{
    private static readonly ConcurrentDictionary<int, TaskCompletionSource<long>> Waiting = new();

    public static Task<long> Expect(int id) => Waiting.GetOrAdd(id, _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

    public static void Started(int id)
    {
        var at = Stopwatch.GetTimestamp();
        if (Waiting.TryRemove(id, out var started))
        {
            started.TrySetResult(at);
        }
    }
}

/// <summary>One scheduler, used as its documentation shows, with only the settings benchmarks/README.md lists.</summary>
internal abstract class Contender : IAsyncDisposable
{
    public abstract string Version { get; }

    /// <summary>Creates the schema; with <paramref name="server"/>, also starts a node with <see cref="CompareScenarios.Workers"/> workers.</summary>
    public abstract Task StartAsync(string connection, bool server);

    public abstract Task EnqueueAsync(int id);

    public abstract ValueTask DisposeAsync();

    protected static string VersionOf(Type type)
        => type.Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
            ?? type.Assembly.GetName().Version?.ToString(3) ?? "?";
}
