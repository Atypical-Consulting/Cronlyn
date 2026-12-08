// The chaos worker, started by Cronlyn.Chaos as separate OS processes on one shared storage, on the real clock.
//   init     creates the Cronlyn tables (EF Core providers) or empties the Redis database (rcsi=1: SQL Server read committed snapshot)
//   enqueue  enqueues jobs in client mode (count, job, ms, keys, idem, idemkeys, parallel, startat); fanout=1: one fan-out of count
//            chaos-short branches into chaos-merge, AllComplete, on counts
//   run      runs a node until SIGTERM or SIGKILL (node, workers, nodetimeout, shutdown, recurring, ledger); fanout=1: with the fan-out support
//   report   prints every job, the attempts of jobs attempted more than once, and the nodes
// Every option is key=value; provider and conn are always required.
using System.Diagnostics;
using System.Globalization;
using Cronlyn;
using Cronlyn.Chaos.Worker;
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
        "SQLite" => b.UseSqlite(conn),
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
        c.Services.AddDbContextPool<ChaosDbContext>(ConfigureDb); // as Cronlyn's docs show
        c.UseEntityFrameworkCore<ChaosDbContext>();
    }

    c.AddChaosShortJob();
    if (Opt("fanout", "0") == "1")
    {
        // Only for a fan-out: the fan-out middleware reads every finished job, which the other load runs must not pay.
        c.AddChaosMergeJob();
        c.AddFanOut().UseMiddleware<FanInCounter>();
    }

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
            if (provider == "SQLite")
            {
                // Several node processes on one file: readers do not block the writer.
                await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL");
            }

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

        if (Opt("fanout", "0") == "1")
        {
            await using var scope = sp.CreateAsyncScope();
            var fanOuts = scope.ServiceProvider.GetRequiredService<FanOutScheduler>();
            var started = Stopwatch.StartNew();
            var fanOut = await fanOuts.FanOut<ChaosShort>(Enumerable.Range(0, count).Select(_ => (object)new ChaosPayload(ms)))
                .FanIn<ChaosMerge>(FanInPolicy.AllComplete, FanInOutputs.Counts)
                .EnqueueAsync();
            Console.WriteLine($"ENQUEUED {count} {started.ElapsedMilliseconds} 0");
            Console.WriteLine($"FANOUT {fanOut:N}");
            break;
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
            c.NodeTimeout = TimeSpan.FromSeconds(Int("nodetimeout", 60));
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
