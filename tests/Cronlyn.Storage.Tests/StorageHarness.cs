using Cronlyn.Specs.Steps.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;

namespace Cronlyn.Storage.Tests;

/// <summary>
/// One empty storage, registered through the public API. <see cref="NewNode"/> returns another client of the same storage, as another
/// node would have (its own DI scope and DbContext, or its own Redis connection).
/// </summary>
public sealed class StorageHarness : IAsyncDisposable
{
    private readonly Func<IJobStorage> _newNode;
    private readonly List<IAsyncDisposable> _owned = [];

    private StorageHarness(Func<StorageHarness, IJobStorage> newNode)
    {
        _newNode = () => newNode(this);
        Storage = NewNode();
    }

    internal IJobStorage Storage { get; }

    /// <summary>Whether the storage holds a row (or key) for the counter <c>key</c>, read beside the SPI; null for the in-memory storage.</summary>
    internal Func<string, Task<bool>>? CounterStoredAsync { get; private init; }

    internal IJobStorage NewNode() => _newNode();

    private T Own<T>(T disposable) where T : IAsyncDisposable
    {
        lock (_owned)
        {
            _owned.Add(disposable);
        }

        return disposable;
    }

    public static StorageHarness InMemory()
    {
        var storage = new InMemoryJobStorage();
        return new StorageHarness(_ => storage);
    }

    /// <param name="provider">An EF Core provider of <see cref="TestDatabases.EntityFrameworkProviders"/>.</param>
    /// <param name="pooled">Registers the DbContext with <c>AddDbContextPool</c>, as the docs show, instead of <c>AddDbContext</c>.</param>
    public static async Task<StorageHarness> EntityFrameworkCoreAsync(string provider, bool pooled = false)
    {
        var configure = await TestDatabases.ConfigureAsync(provider);
        await TestDatabases.CreateTablesAsync(configure);
        var services = new ServiceCollection();
        _ = pooled ? services.AddDbContextPool<CronlynTestDbContext>(configure) : services.AddDbContext<CronlynTestDbContext>(configure);
        services.AddCronlyn(c => c.UseEntityFrameworkCore<CronlynTestDbContext>());
        ServiceProvider? root = null;
        return new StorageHarness(h =>
        {
            root ??= h.Own(services.BuildServiceProvider());
            return h.Own(root.CreateAsyncScope()).ServiceProvider.GetRequiredService<IJobStorage>();
        })
        {
            CounterStoredAsync = async key =>
            {
                var options = new DbContextOptionsBuilder<CronlynTestDbContext>();
                configure(options);
                await using var db = new CronlynTestDbContext(options.Options);
                var entity = db.Model.GetEntityTypes().Single(e => e.ClrType.Name == "CounterRow");
                var store = Microsoft.EntityFrameworkCore.Metadata.StoreObjectIdentifier.Table(entity.GetTableName()!, entity.GetSchema());
                var sql = db.GetService<ISqlGenerationHelper>();
                var text = $"SELECT COUNT(*) AS {sql.DelimitIdentifier("Value")} FROM {sql.DelimitIdentifier(store.Name, store.Schema)} "
                           + $"WHERE {sql.DelimitIdentifier(entity.FindProperty("Key")!.GetColumnName(store)!)} = {{0}}";
                return await db.Database.SqlQueryRaw<int>(text, key).SingleAsync() > 0;
            },
        };
    }

    public static async Task<StorageHarness> RedisAsync() => Redis(await TestDatabases.RedisAsync());

    public static StorageHarness Redis(string configuration) => Redis(c => c.UseRedis(configuration), () => ConnectionMultiplexer.ConnectAsync(configuration));

    public static StorageHarness Redis(ConfigurationOptions options) => Redis(c => c.UseRedis(options), () => ConnectionMultiplexer.ConnectAsync(options));

    private static StorageHarness Redis(Action<CronlynBuilder> useRedis, Func<Task<ConnectionMultiplexer>> connect) => new(h =>
    {
        var services = new ServiceCollection();
        services.AddCronlyn(useRedis);
        return h.Own(services.BuildServiceProvider()).GetRequiredService<IJobStorage>();
    })
    {
        CounterStoredAsync = async key =>
        {
            await using var connection = await connect();
            return await connection.GetDatabase().KeyExistsAsync("{cronlyn}:counter:" + key);
        },
    };

    public async ValueTask DisposeAsync()
    {
        // Scopes before their root provider.
        for (var i = _owned.Count - 1; i >= 0; i--)
        {
            await _owned[i].DisposeAsync();
        }
    }
}
