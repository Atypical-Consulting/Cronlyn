using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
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
/// One run of one scheduler on one scenario (<see cref="CompareScenarios"/>), in its own process, on a fresh database of the chaos
/// suite's PostgreSQL container. TickerQ, which needs EF Core 10, is measured by the same scenario code in a child process
/// (Cronlyn.Benchmarks.TickerQ). Each run appends one line to <c>benchmarks/results/compare.jsonl</c> and one row to
/// <c>compare.md</c>, with the 1-minute load average it ran under. See benchmarks/README.md.
/// </summary>
internal static class CompareHarness
{
    private const double MaxLoad = 8;

    public static async Task<int> RunAsync(string[] args)
    {
        var o = args.Select(a => a.Split('=', 2)).ToDictionary(a => a[0], a => a.Length > 1 ? a[1] : "");
        var library = o.GetValueOrDefault("lib", "Cronlyn");
        var scenario = o.GetValueOrDefault("scenario", "enqueue");
        Func<Contender>? create = library switch
        {
            "Cronlyn" => () => new CronlynContender(),
            "Hangfire" => () => new HangfireContender(),
            "Quartz.NET" => () => new QuartzContender(),
            "TickerQ" => null,
            _ => throw new ArgumentOutOfRangeException(nameof(args), library, "lib is Cronlyn, Hangfire, Quartz.NET or TickerQ"),
        };
        if (create is null && !File.Exists(TickerQChild))
        {
            Console.Error.WriteLine($"compare: {TickerQChild} not found: build benchmarks/Cronlyn.Benchmarks.TickerQ in the same configuration.");
            return 1;
        }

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

        Measurement measured;
        if (create is null)
        {
            measured = await MeasureTickerQAsync(connection, scenario);
        }
        else
        {
            await using var contender = create();
            measured = await CompareScenarios.MeasureAsync(contender, connection, scenario);
        }

        await sampling.CancelAsync();
        await sampler;
        loads.Add(LoadAverage());

        var (value, p95, count) = (measured.Value, measured.P95, measured.Count);
        var result = new CompareResult
        {
            At = DateTimeOffset.UtcNow,
            Library = library,
            Version = measured.Version,
            Scenario = scenario,
            Value = value,
            Unit = scenario == "enqueue" ? "jobs/s" : "ms",
            P95 = p95,
            Count = count,
            Workers = CompareScenarios.Workers,
            LoadMin = Math.Round(loads.Min(), 2),
            LoadMax = Math.Round(loads.Max(), 2),
            PostgreSql = await ServerVersionAsync(connection),
            Machine = $"{RuntimeInformation.OSDescription} {RuntimeInformation.OSArchitecture}, {Environment.ProcessorCount} cores, .NET {measured.Runtime}",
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
            $"| {result.At:yyyy-MM-dd HH:mm} | {library} | {result.Version} | {scenario} | {value} {result.Unit} | {(scenario == "enqueue" ? "-" : $"{p95} ms")} | {count} | {CompareScenarios.Workers} | {result.LoadMin}-{result.LoadMax} |\n"));
        return 0;
    }

    /// <summary>Cronlyn.Benchmarks.TickerQ, built next to this project in the same configuration (net10.0).</summary>
    private static string TickerQChild
    {
        get
        {
            var separator = Path.DirectorySeparatorChar;
            var directory = AppContext.BaseDirectory
                .Replace($"{separator}Cronlyn.Benchmarks{separator}bin", $"{separator}Cronlyn.Benchmarks.TickerQ{separator}bin", StringComparison.Ordinal)
                .Replace($"{separator}net11.0", $"{separator}net10.0", StringComparison.Ordinal);
            return Path.Combine(directory, "Cronlyn.Benchmarks.TickerQ.dll");
        }
    }

    /// <summary>
    /// Runs the scenario in the TickerQ child process, which prints its log and, last, the <see cref="Measurement"/> as one JSON line.
    /// The load wait, the database, the load sampling and the recording stay here, as for the other libraries.
    /// </summary>
    private static async Task<Measurement> MeasureTickerQAsync(string connection, string scenario)
    {
        var info = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, UseShellExecute = false };
        info.ArgumentList.Add(TickerQChild);
        info.ArgumentList.Add(scenario);
        info.Environment["CRONLYN_COMPARE_CONNECTION"] = connection;
        using var child = Process.Start(info) ?? throw new InvalidOperationException("Could not start the TickerQ child process.");
        string? line, last = null;
        while ((line = await child.StandardOutput.ReadLineAsync()) is not null)
        {
            Console.WriteLine($"  tickerq: {line}");
            last = line;
        }

        await child.WaitForExitAsync();
        return child.ExitCode == 0 && last is not null
            ? JsonSerializer.Deserialize<Measurement>(last) ?? throw new InvalidOperationException("The TickerQ child printed no result.")
            : throw new InvalidOperationException($"The TickerQ child exited with code {child.ExitCode}.");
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
            builder.Services.AddDbContextPool<CronlynTestDbContext>(Db);
            builder.Services.AddCronlyn(c =>
            {
                c.UseEntityFrameworkCore<CronlynTestDbContext>();
                c.AddBenchNoOpJob();
                c.Node.Workers = CompareScenarios.Workers;
            });
            _host = builder.Build();
            await _host.StartAsync();
            _services = _host.Services;
        }
        else
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDbContextPool<CronlynTestDbContext>(Db);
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
            _server = new BackgroundJobServer(new BackgroundJobServerOptions { WorkerCount = CompareScenarios.Workers }, storage);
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
            q.UseDefaultThreadPool(CompareScenarios.Workers);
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
