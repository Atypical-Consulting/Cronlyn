using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Cronlyn.Chaos;
using Cronlyn.Specs.Steps.Storage;
using Hangfire;
using Hangfire.PostgreSql;
using Hangfire.PostgreSql.Factories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Quartz;

namespace Cronlyn.Benchmarks;

/// <summary>
/// One run of one scheduler on one scenario, in its own process, on a fresh database of the chaos suite's PostgreSQL container:
/// <c>enqueue</c> stores <see cref="Jobs"/> no-op jobs from 8 concurrent callers with no worker running and reports jobs per second;
/// <c>latency</c> runs one node with <see cref="Workers"/> workers in the same process, enqueues one no-op job at a time and reports the
/// median time from the enqueue call to the start of the job. Each run appends one line to <c>benchmarks/results/compare.jsonl</c> and
/// one row to <c>compare.md</c>, with the 1-minute load average it ran under. See benchmarks/README.md.
/// </summary>
internal static class CompareHarness
{
    public const int Workers = 20;
    public const int Jobs = 10_000;
    private const int Callers = 8;
    private const int EnqueueWarmup = 500;
    private const int Samples = 200;
    private const int LatencyWarmup = 20;
    private const double MaxLoad = 8;

    public static async Task<int> RunAsync(string[] args)
    {
        var o = args.Select(a => a.Split('=', 2)).ToDictionary(a => a[0], a => a.Length > 1 ? a[1] : "");
        var library = o.GetValueOrDefault("lib", "Cronlyn");
        var scenario = o.GetValueOrDefault("scenario", "enqueue");
        Func<Contender> create = library switch
        {
            "Cronlyn" => () => new CronlynContender(),
            "Hangfire" => () => new HangfireContender(),
            "Quartz.NET" => () => new QuartzContender(),
            _ => throw new ArgumentOutOfRangeException(nameof(args), library, "lib is Cronlyn, Hangfire or Quartz.NET"),
        };

        // Never measure a busy machine: wait until the 1-minute load average is under MaxLoad.
        while (LoadAverage() >= MaxLoad)
        {
            Console.WriteLine($"compare: load average {LoadAverage():0.00} >= {MaxLoad}, waiting");
            await Task.Delay(TimeSpan.FromSeconds(15));
        }

        var connection = await FreshDatabaseAsync();
        var loads = new ConcurrentBag<double> { LoadAverage() };
        using var sampling = new CancellationTokenSource();
        var sampler = SampleLoadAsync(loads, sampling.Token);
        Console.WriteLine($"compare: {library} {scenario}, load {loads.Single():0.00}");

        await using var contender = create();
        double value, p95;
        int count;
        if (scenario == "enqueue")
        {
            await contender.StartAsync(connection, server: false);
            await EnqueueManyAsync(contender, EnqueueWarmup, -EnqueueWarmup);
            var watch = Stopwatch.StartNew();
            await EnqueueManyAsync(contender, Jobs, 0);
            value = Math.Round(Jobs / watch.Elapsed.TotalSeconds);
            (p95, count) = (0, Jobs);
        }
        else
        {
            await contender.StartAsync(connection, server: true);
            await MeasureLatencyAsync(contender, LatencyWarmup, -LatencyWarmup);
            var latencies = (await MeasureLatencyAsync(contender, Samples, 0)).Order().ToArray();
            (value, p95, count) = (Percentile(latencies, 0.50), Percentile(latencies, 0.95), Samples);
        }

        await sampling.CancelAsync();
        await sampler;
        loads.Add(LoadAverage());

        var result = new CompareResult
        {
            At = DateTimeOffset.UtcNow,
            Library = library,
            Version = contender.Version,
            Scenario = scenario,
            Value = value,
            Unit = scenario == "enqueue" ? "jobs/s" : "ms",
            P95 = p95,
            Count = count,
            Workers = Workers,
            LoadMin = Math.Round(loads.Min(), 2),
            LoadMax = Math.Round(loads.Max(), 2),
            PostgreSql = await ServerVersionAsync(connection),
            Machine = $"{RuntimeInformation.OSDescription} {RuntimeInformation.OSArchitecture}, {Environment.ProcessorCount} cores, .NET {Environment.Version}",
        };
        var json = JsonSerializer.Serialize(result);
        Console.WriteLine(json);
        var results = Directory.CreateDirectory(BenchConfigs.Results).FullName;
        await File.AppendAllTextAsync(Path.Combine(results, "compare.jsonl"), json + "\n");
        var markdown = Path.Combine(results, "compare.md");
        if (!File.Exists(markdown))
        {
            await File.WriteAllTextAsync(markdown,
                "| when (UTC) | library | version | scenario | value | p95 | jobs or samples | workers | load avg (1 min) |\n"
                + "| --- | --- | --- | --- | --- | --- | --- | --- | --- |\n");
        }

        await File.AppendAllTextAsync(markdown, string.Create(CultureInfo.InvariantCulture,
            $"| {result.At:yyyy-MM-dd HH:mm} | {library} | {result.Version} | {scenario} | {value} {result.Unit} | {(scenario == "enqueue" ? "-" : $"{p95} ms")} | {count} | {Workers} | {result.LoadMin}-{result.LoadMax} |\n"));
        return 0;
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

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100", Justification = "The database name is a generated Guid, not input.")]
    private static async Task<string> FreshDatabaseAsync()
    {
        var server = await Infrastructure.ServerAsync("PostgreSQL");
        var name = "compare_" + Guid.NewGuid().ToString("N")[..12];
        await using (var admin = new NpgsqlConnection(server.ConnectionString))
        {
            await admin.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE DATABASE {name}", admin);
            await create.ExecuteNonQueryAsync();
        }

        return new NpgsqlConnectionStringBuilder(server.ConnectionString) { Database = name }.ConnectionString;
    }

    private static async Task<string> ServerVersionAsync(string connection)
    {
        await using var db = new NpgsqlConnection(connection);
        await db.OpenAsync();
        return "PostgreSQL " + db.PostgreSqlVersion.ToString();
    }

    private static async Task SampleLoadAsync(ConcurrentBag<double> loads, CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                loads.Add(LoadAverage());
            }
        }
        catch (OperationCanceledException)
        {
            // The run is over.
        }
    }

    private static double LoadAverage()
    {
        var averages = new double[3];
        return getloadavg(averages, 3) > 0 ? averages[0] : double.NaN;
    }

    private static double Percentile(double[] sorted, double p) => sorted.Length == 0 ? 0 : sorted[Math.Min(sorted.Length - 1, (int)Math.Ceiling(p * sorted.Length) - 1)];

    [DllImport("libc")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int getloadavg([Out] double[] loadavg, int nelem);
}

internal sealed record CompareResult
{
    public DateTimeOffset At { get; init; }
    public required string Library { get; init; }
    public required string Version { get; init; }
    public required string Scenario { get; init; }
    public double Value { get; init; }
    public required string Unit { get; init; }
    public double P95 { get; init; }
    public int Count { get; init; }
    public int Workers { get; init; }
    public double LoadMin { get; init; }
    public double LoadMax { get; init; }
    public required string PostgreSql { get; init; }
    public required string Machine { get; init; }
}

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

    /// <summary>Creates the schema; with <paramref name="server"/>, also starts a node with <see cref="CompareHarness.Workers"/> workers.</summary>
    public abstract Task StartAsync(string connection, bool server);

    public abstract Task EnqueueAsync(int id);

    public abstract ValueTask DisposeAsync();

    protected static string VersionOf(Type type)
        => type.Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
            ?? type.Assembly.GetName().Version?.ToString(3) ?? "?";
}

internal sealed class CronlynContender : Contender
{
    private IHost? _host;
    private ServiceProvider? _client;
    private IServiceProvider _services = null!;

    public override string Version => VersionOf(typeof(IJobScheduler));

    public override async Task StartAsync(string connection, bool server)
    {
        void Db(DbContextOptionsBuilder b) => b.UseNpgsql(connection);
        await TestDatabases.CreateTablesAsync(Db);
        if (server)
        {
            var builder = Host.CreateApplicationBuilder();
            builder.Logging.SetMinimumLevel(LogLevel.Warning);
            builder.Services.AddDbContext<CronlynTestDbContext>(Db);
            builder.Services.AddCronlyn(c =>
            {
                c.UseEntityFrameworkCore<CronlynTestDbContext>();
                c.AddBenchNoOpJob();
                c.Node.Workers = CompareHarness.Workers;
            });
            _host = builder.Build();
            await _host.StartAsync();
            _services = _host.Services;
        }
        else
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDbContext<CronlynTestDbContext>(Db);
            services.AddCronlynClient(c => c.UseEntityFrameworkCore<CronlynTestDbContext>().AddBenchNoOpJob());
            _client = services.BuildServiceProvider();
            _services = _client;
        }
    }

    public override async Task EnqueueAsync(int id)
    {
        await using var scope = _services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IJobScheduler>().EnqueueAsync<BenchNoOp>(new BenchProbe(id));
    }

    public override async ValueTask DisposeAsync()
    {
        if (_host is not null)
        {
            await _host.StopAsync();
            _host.Dispose();
        }

        if (_client is not null)
        {
            await _client.DisposeAsync();
        }
    }
}

public sealed record BenchProbe(int Id);

[CronlynJob("bench-noop")]
public sealed class BenchNoOp : IJob<BenchProbe>
{
    public Task ExecuteAsync(BenchProbe payload, JobContext context, CancellationToken cancellationToken)
    {
        Probe.Started(payload.Id);
        return Task.CompletedTask;
    }
}

internal sealed class HangfireContender : Contender
{
    private BackgroundJobServer? _server;
    private BackgroundJobClient _client = null!;

    public override string Version => VersionOf(typeof(BackgroundJobServer)) + ", Hangfire.PostgreSql " + VersionOf(typeof(PostgreSqlStorage));

    public override Task StartAsync(string connection, bool server)
    {
        var options = new PostgreSqlStorageOptions(); // defaults: creates its schema (PrepareSchemaIfNecessary)
        var storage = new PostgreSqlStorage(new NpgsqlConnectionFactory(connection, options), options);
        _client = new BackgroundJobClient(storage);
        if (server)
        {
            _server = new BackgroundJobServer(new BackgroundJobServerOptions { WorkerCount = CompareHarness.Workers }, storage);
        }

        return Task.CompletedTask;
    }

    public override Task EnqueueAsync(int id)
    {
        _client.Enqueue(() => HangfireNoOp.Run(id));
        return Task.CompletedTask;
    }

    public override ValueTask DisposeAsync()
    {
        _server?.Dispose();
        return ValueTask.CompletedTask;
    }
}

public static class HangfireNoOp
{
    public static void Run(int id) => Probe.Started(id);
}

internal sealed class QuartzContender : Contender
{
    private Quartz.IScheduler _scheduler = null!;

    public override string Version => VersionOf(typeof(Quartz.IScheduler));

    public override async Task StartAsync(string connection, bool server)
    {
        ValueTask<Quartz.IScheduler> BuildAsync() => QuartzSchedulerBuilder.Create(q =>
        {
            q.UsePersistentStore(s =>
            {
                s.UsePostgres(connection);
                s.ProvisionSchema();
            });
            q.UseDefaultThreadPool(CompareHarness.Workers);
        }).BuildScheduler();

        _scheduler = await BuildAsync();
        await _scheduler.Start(); // creates the schema
        if (!server)
        {
            // A client stores jobs without running them: a scheduler that is never started.
            await _scheduler.Shutdown();
            _scheduler = await BuildAsync();
        }
    }

    public override async Task EnqueueAsync(int id)
        => await _scheduler.ScheduleJob(
            Quartz.JobBuilder.Create<QuartzNoOp>().UsingJobData("id", id).Build(),
            TriggerBuilder.Create(TimeProvider.System).StartNow().Build());

    public override async ValueTask DisposeAsync() => await _scheduler.Shutdown();
}

public sealed class QuartzNoOp : Quartz.IJob
{
    public ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken = default)
    {
        Probe.Started(context.MergedJobDataMap.GetInt("id"));
        return ValueTask.CompletedTask;
    }
}
