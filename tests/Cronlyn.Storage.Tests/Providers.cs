using Cronlyn.Specs.Steps.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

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

[Trait("Category", "infra")]
public sealed class RedisStorageTests : StorageContractTests
{
    protected override Task<StorageHarness> CreateAsync() => StorageHarness.RedisAsync();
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

    protected override Task<StorageHarness> CreateAsync() => StorageHarness.EntityFrameworkCoreAsync(Provider);

    private async Task<ServiceProvider> ServicesAsync()
    {
        var configure = await TestDatabases.ConfigureAsync(Provider);
        await TestDatabases.CreateTablesAsync(configure);
        var services = new ServiceCollection();
        services.AddDbContext<CronlynTestDbContext>(configure);
        services.AddCronlyn(c => c.UseEntityFrameworkCore<CronlynTestDbContext>());
        return services.BuildServiceProvider();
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
}
