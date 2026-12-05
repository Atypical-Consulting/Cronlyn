using System.Collections.Concurrent;
using Cronlyn.Specs.Steps.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Cronlyn.Storage.Tests;

/// <summary>Skipped while the engine work package has not implemented <see cref="InMemoryJobStorage"/> yet.</summary>
public sealed class InMemoryStorageTests : StorageContractTests
{
    protected override async Task<StorageHarness> CreateAsync()
    {
        var harness = StorageHarness.InMemory();
        try
        {
            await harness.Storage.GetNodesAsync(TestContext.Current.CancellationToken);
        }
        catch (NotImplementedException)
        {
            throw SkipException.ForSkip("InMemoryJobStorage is not implemented yet (CORE work package).");
        }

        return harness;
    }
}

public sealed class SqliteStorageTests : EntityFrameworkCoreStorageTests
{
    protected override string Provider => "SQLite";
}

[Trait("Category", "infra")]
public sealed class PostgreSqlStorageTests : EntityFrameworkCoreStorageTests
{
    protected override string Provider => "PostgreSQL";
}

[Trait("Category", "infra")]
public sealed class SqlServerStorageTests : EntityFrameworkCoreStorageTests
{
    protected override string Provider => "SQL Server";
}

[Trait("Category", "infra")]
public sealed class MySqlStorageTests : EntityFrameworkCoreStorageTests
{
    protected override string Provider => "MySQL";
}

/// <summary>The same contract with the DbContext pooled (<c>AddDbContextPool</c>), the registration the docs show.</summary>
public sealed class SqlitePooledStorageTests : EntityFrameworkCoreStorageTests
{
    protected override string Provider => "SQLite";

    protected override bool Pooled => true;
}

[Trait("Category", "infra")]
public sealed class PostgreSqlPooledStorageTests : EntityFrameworkCoreStorageTests
{
    protected override string Provider => "PostgreSQL";

    protected override bool Pooled => true;
}

[Trait("Category", "infra")]
public sealed class SqlServerPooledStorageTests : EntityFrameworkCoreStorageTests
{
    protected override string Provider => "SQL Server";

    protected override bool Pooled => true;
}

[Trait("Category", "infra")]
public sealed class MySqlPooledStorageTests : EntityFrameworkCoreStorageTests
{
    protected override string Provider => "MySQL";

    protected override bool Pooled => true;
}

[Trait("Category", "infra")]
public sealed class RedisStorageTests : StorageContractTests
{
    protected override Task<StorageHarness> CreateAsync() => StorageHarness.RedisAsync();

    /// <summary>
    /// Jobs held back by a saturated job-wide limit leave their queue's ready set, as jobs held by their key do: otherwise every acquire of
    /// every node rereads all of them inside one Lua script, blocking Redis.
    /// </summary>
    [Fact]
    public async Task An_acquire_takes_the_jobs_of_a_saturated_job_wide_limit_out_of_the_ready_set_and_a_later_acquire_claims_them()
    {
        var configuration = await TestDatabases.RedisAsync();
        await using var h = StorageHarness.Redis(configuration);
        await using var connection = await StackExchange.Redis.ConnectionMultiplexer.ConnectAsync(configuration);
        var redis = connection.GetDatabase();
        var ct = TestContext.Current.CancellationToken;
        for (var i = 0; i < 300; i++)
        {
            await h.Storage.EnqueueAsync(Job("pdf"), ct);
        }

        var limits = new Dictionary<string, ConcurrencyLimit>(StringComparer.Ordinal) { ["pdf"] = new(1, null) };
        var first = await h.Storage.TryAcquireAsync(Acquire(limits: limits), ct);
        first.ShouldNotBeNull();
        (await h.Storage.TryAcquireAsync(Acquire(limits: limits), ct)).ShouldBeNull();
        (await redis.SortedSetLengthAsync("{cronlyn}:ready:default")).ShouldBe(0);

        var succeeded = new AttemptCompletion { Outcome = AttemptOutcome.Succeeded, NewState = JobState.Succeeded, FinishedAt = T0 };
        (await h.Storage.CompleteAttemptAsync(first, succeeded, ct)).ShouldBeTrue();
        var second = await h.Storage.TryAcquireAsync(Acquire(limits: limits), ct);
        (second?.Job.JobName).ShouldBe("pdf");
        (await h.Storage.TryAcquireAsync(Acquire(limits: limits), ct)).ShouldBeNull();
        (await h.Storage.CountJobsAsync(new JobQuery { JobName = "pdf", States = [JobState.Enqueued] }, ct)).ShouldBe(298);
    }
}

/// <summary>The contract on a Redis Cluster of 3 masters: every script declares the hash-tagged prefix as its key, so it runs on the node of that slot.</summary>
[Trait("Category", "infra")]
public sealed class RedisClusterStorageTests : StorageContractTests
{
    protected override async Task<StorageHarness> CreateAsync() => StorageHarness.Redis(await TestDatabases.RedisClusterAsync());
}

/// <summary>The contract over TLS, with a password, through <c>UseRedis(ConfigurationOptions)</c>.</summary>
[Trait("Category", "infra")]
public sealed class RedisTlsStorageTests : StorageContractTests
{
    protected override async Task<StorageHarness> CreateAsync() => StorageHarness.Redis(await TestDatabases.RedisTlsAsync());
}

/// <summary>The contract, plus what only the EF Core provider promises: it joins the DbContext's transaction and never saves its pending changes.</summary>
public abstract partial class EntityFrameworkCoreStorageTests : StorageContractTests
{
    protected abstract string Provider { get; }

    /// <summary>The DbContext is registered with <c>AddDbContextPool</c> instead of <c>AddDbContext</c>.</summary>
    protected virtual bool Pooled => false;

    protected override Task<StorageHarness> CreateAsync() => StorageHarness.EntityFrameworkCoreAsync(Provider, Pooled);

    private async Task<ServiceProvider> ServicesAsync(int? poolSize = null, ILoggerProvider? logs = null)
    {
        var configure = await TestDatabases.ConfigureAsync(Provider);
        await TestDatabases.CreateTablesAsync(configure);
        var services = new ServiceCollection();
        if (logs is not null)
        {
            services.AddLogging(logging => logging.AddProvider(logs));
        }

        _ = (Pooled, poolSize) switch
        {
            (_, { } size) => services.AddDbContextPool<CronlynTestDbContext>(configure, size),
            (true, null) => services.AddDbContextPool<CronlynTestDbContext>(configure),
            _ => services.AddDbContext<CronlynTestDbContext>(configure),
        };
        services.AddCronlyn(c => c.UseEntityFrameworkCore<CronlynTestDbContext>());
        return services.BuildServiceProvider();
    }

    /// <summary>
    /// A pooled DbContext goes back to the pool when its scope ends and serves the next scope: nothing Cronlyn did with it (a transaction
    /// left open by the app, the rows it wrote) may reach the next request.
    /// </summary>
    [Fact]
    public async Task A_pooled_DbContext_carries_nothing_into_the_next_scope()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var services = await ServicesAsync(poolSize: 1);
        var abandoned = Job();
        var next = Job(created: T0.AddSeconds(1));
        CronlynTestDbContext first;
        await using (var scope = services.CreateAsyncScope())
        {
            first = scope.ServiceProvider.GetRequiredService<CronlynTestDbContext>();
            await first.Database.BeginTransactionAsync(ct); // never committed: the scope ends with it open
            await scope.ServiceProvider.GetRequiredService<IJobStorage>().EnqueueAsync(abandoned with { Tenant = "acme" }, ct);
            (await scope.ServiceProvider.GetRequiredService<IJobStorage>().AcquireBatchAsync(Acquire(), 1, ct)).ShouldHaveSingleItem();
        }

        await using (var scope = services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<CronlynTestDbContext>();
            db.ShouldBeSameAs(first); // the pool of one gave the same instance back
            db.Database.CurrentTransaction.ShouldBeNull();
            db.ChangeTracker.Entries().ShouldBeEmpty();
            await scope.ServiceProvider.GetRequiredService<IJobStorage>().EnqueueAsync(next, ct);
        }

        await using var check = services.CreateAsyncScope();
        var storage = check.ServiceProvider.GetRequiredService<IJobStorage>();
        (await storage.GetJobAsync(abandoned.Id, ct)).ShouldBeNull();
        (await storage.GetJobAsync(next.Id, ct)).ShouldNotBeNull().State.ShouldBe(JobState.Enqueued);
    }

    /// <summary>
    /// Two nodes that store the same occurrence or the same recurring job: the second insert hits the key and Cronlyn handles it, so EF Core
    /// must not log "Failed executing DbCommand" as an error for it. A command that fails for any other reason is still logged as one.
    /// </summary>
    [Fact]
    public async Task A_key_race_Cronlyn_handles_logs_no_error_but_any_other_failed_insert_still_does()
    {
        var ct = TestContext.Current.CancellationToken;
        var logs = new LogCapture();
        await using var services = await ServicesAsync(logs: logs);
        await using var scope = services.CreateAsyncScope();
        var storage = scope.ServiceProvider.GetRequiredService<IJobStorage>();
        var recurring = new RecurringJob
        {
            Name = "nightly", JobName = "job", Schedule = new RecurringSchedule { Cron = "0 1 * * *" }, Source = RecurringJobSource.Runtime, CreatedAt = T0, UpdatedAt = T0,
        };

        (await storage.EnqueueAsync(Job() with { OccurrenceKey = "nightly@2026-12-04T01:00Z" }, ct)).Created.ShouldBeTrue();
        (await storage.EnqueueAsync(Job() with { OccurrenceKey = "nightly@2026-12-04T01:00Z" }, ct)).Created.ShouldBeFalse();
        (await storage.SaveRecurringJobAsync(new RecurringJobWrite { Job = recurring, ExpectedRevision = 0 }, ct)).ShouldBeTrue();
        (await storage.SaveRecurringJobAsync(new RecurringJobWrite { Job = recurring, ExpectedRevision = 0 }, ct)).ShouldBeFalse();

        logs.Entries.Where(e => e.Level >= LogLevel.Error).Select(e => e.Message).ShouldBeEmpty();

        if (Provider != "SQLite") // SQLite does not enforce column lengths
        {
            // A name longer than the column (200): not a key race, so EF Core logs the failed INSERT as it logs any failed command.
            (await storage.SaveRecurringJobAsync(new RecurringJobWrite { Job = recurring with { Name = new string('x', 300) }, ExpectedRevision = 0 }, ct)).ShouldBeFalse();
            logs.Entries.ShouldContain(e => e.Level == LogLevel.Error && e.Category == DbLoggerCategory.Database.Command.Name && e.Message.Contains("INSERT", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task Enqueue_joins_the_current_transaction()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var services = await ServicesAsync();
        var rolledBack = Job();
        var committed = Job();
        await using (var scope = services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<CronlynTestDbContext>();
            var storage = scope.ServiceProvider.GetRequiredService<IJobStorage>();

            await using (var transaction = await db.Database.BeginTransactionAsync(ct))
            {
                db.Orders.Add(new TestOrder { Customer = "rolled-back" });
                await db.SaveChangesAsync(ct);
                await storage.EnqueueAsync(rolledBack with { IdempotencyKey = "k", IdempotencyWindowStart = T0.AddDays(-1) }, ct);
                await transaction.RollbackAsync(ct);
            }

            db.ChangeTracker.Clear();

            await using (var transaction = await db.Database.BeginTransactionAsync(ct))
            {
                db.Orders.Add(new TestOrder { Customer = "committed" });
                await db.SaveChangesAsync(ct);
                await storage.EnqueueAsync(committed with { IdempotencyKey = "k", IdempotencyWindowStart = T0.AddDays(-1) }, ct);
                await transaction.CommitAsync(ct);
            }
        }

        await using var check = services.CreateAsyncScope();
        var other = check.ServiceProvider.GetRequiredService<IJobStorage>();
        (await other.GetJobAsync(rolledBack.Id, ct)).ShouldBeNull();
        (await other.GetJobAsync(committed.Id, ct)).ShouldNotBeNull();
        (await check.ServiceProvider.GetRequiredService<CronlynTestDbContext>().Orders.Select(o => o.Customer).ToListAsync(ct)).ShouldBe(["committed"]);
    }

    /// <summary>
    /// The dashboard's sidebar and page load at once, in one scope, so through one DbContext, which runs one command at a time. On an
    /// asynchronous provider (PostgreSQL, SQL Server, MySQL), every page answered 500 with "A second operation was started on this context".
    /// </summary>
    [Fact]
    public async Task Calls_made_at_once_in_one_scope_take_turns_on_its_DbContext()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var services = await ServicesAsync();
        await using var scope = services.CreateAsyncScope();
        var storage = scope.ServiceProvider.GetRequiredService<IJobStorage>();
        await storage.EnqueueAsync(Job(), ct);

        var counts = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => storage.CountJobsAsync(new JobQuery { States = [JobState.Enqueued] }, ct)));

        counts.ShouldBe([1, 1, 1, 1, 1, 1, 1, 1]);
    }

    /// <summary>The candidates are read in derived tables joined by UNION ALL: their row locks must hold, or two nodes would claim one job.</summary>
    [Fact]
    public async Task A_claim_skips_the_jobs_another_open_claim_holds_without_waiting()
    {
        if (Provider == "SQLite")
        {
            throw SkipException.ForSkip("SQLite has one writer at a time: a second claim waits for the first by design.");
        }

        var ct = TestContext.Current.CancellationToken;
        await using var services = await ServicesAsync();
        var first = Job(due: T0, created: T0);
        var second = Job(due: T0.AddSeconds(1), created: T0.AddSeconds(1));
        var third = Job(due: T0.AddSeconds(2), created: T0.AddSeconds(2));
        await using var holder = services.CreateAsyncScope();
        var holderStorage = holder.ServiceProvider.GetRequiredService<IJobStorage>();
        foreach (var job in (NewJob[])[first, second, third])
        {
            await holderStorage.EnqueueAsync(job, ct);
        }

        await using var transaction = await holder.ServiceProvider.GetRequiredService<CronlynTestDbContext>().Database.BeginTransactionAsync(ct);
        (await holderStorage.AcquireBatchAsync(Acquire("node-1", T0.AddMinutes(1)), 1, ct)).Single().Job.Id.ShouldBe(first.Id);

        await using var other = services.CreateAsyncScope();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10)); // a claim that waited for the held row would run into it
        var leases = await other.ServiceProvider.GetRequiredService<IJobStorage>().AcquireBatchAsync(Acquire("node-2", T0.AddMinutes(1)), 2, timeout.Token);

        leases.Select(l => l.Job.Id).ShouldBe([second.Id, third.Id]);
        await transaction.CommitAsync(ct);
    }

    [Fact]
    public async Task Enqueue_never_saves_the_pending_changes_of_the_DbContext()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var services = await ServicesAsync();
        var job = Job();
        await using (var scope = services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<CronlynTestDbContext>();
            db.Orders.Add(new TestOrder { Customer = "pending" });

            await scope.ServiceProvider.GetRequiredService<IJobStorage>().EnqueueAsync(job, ct);

            db.ChangeTracker.Entries().Where(e => e.State == EntityState.Added).ShouldHaveSingleItem();
        }

        await using var check = services.CreateAsyncScope();
        (await check.ServiceProvider.GetRequiredService<IJobStorage>().GetJobAsync(job.Id, ct)).ShouldNotBeNull();
        (await check.ServiceProvider.GetRequiredService<CronlynTestDbContext>().Orders.ToListAsync(ct)).ShouldBeEmpty();
    }

    /// <summary>
    /// A claim locks only the jobs it takes, whatever plan the database would pick: a plan that found the jobs by name and sorted them by due
    /// time kept every job of those names locked until the claim committed, so another node got an empty batch while jobs were due (#48).
    /// Many waiting jobs of another name make that plan the cheaper one.
    /// </summary>
    [Fact]
    public async Task A_claim_locks_only_the_jobs_it_takes_when_jobs_of_other_names_fill_the_queue()
    {
        if (Provider == "SQLite")
        {
            throw SkipException.ForSkip("SQLite has one writer at a time: a second claim waits for the first by design.");
        }

        var ct = TestContext.Current.CancellationToken;
        await using var services = await ServicesAsync();
        var due = Enumerable.Range(0, 20).Select(i => Job(due: T0.AddMilliseconds(i))).ToList();
        var others = Enumerable.Range(0, 2000).Select(i => Job("bulk", due: T0.AddSeconds(1).AddMilliseconds(i))).ToList();
        await using var holder = services.CreateAsyncScope();
        var holderStorage = holder.ServiceProvider.GetRequiredService<IJobStorage>();
        await holderStorage.EnqueueBatchAsync([.. due, .. others], ct);

        await using var transaction = await holder.ServiceProvider.GetRequiredService<CronlynTestDbContext>().Database.BeginTransactionAsync(ct);
        (await holderStorage.AcquireBatchAsync(Acquire("node-1", T0.AddMinutes(1)), 1, ct)).Single().Job.Id.ShouldBe(due[0].Id);

        await using var other = services.CreateAsyncScope();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10)); // a claim that waited for the held row would run into it
        var leases = await other.ServiceProvider.GetRequiredService<IJobStorage>().AcquireBatchAsync(Acquire("node-2", T0.AddMinutes(1)), 20, timeout.Token);

        leases.Select(l => l.Job.Id).ShouldBe(due.Skip(1).Select(j => j.Id));
        await transaction.CommitAsync(ct);
    }
}

/// <summary>Captures every log entry (level, category, message).</summary>
internal sealed class LogCapture : ILoggerProvider, ILogger
{
    private string _category = "";

    public ConcurrentQueue<(LogLevel Level, string Category, string Message)> Entries { get; private init; } = new();

    public ILogger CreateLogger(string categoryName) => new LogCapture { _category = categoryName, Entries = Entries };

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        => Entries.Enqueue((logLevel, _category, formatter(state, exception)));

    public void Dispose()
    {
    }
}
