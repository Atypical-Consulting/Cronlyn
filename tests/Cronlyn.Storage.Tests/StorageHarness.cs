using Cronlyn.Specs.Steps.Storage;
using Microsoft.Extensions.DependencyInjection;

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
        });
    }

    public static async Task<StorageHarness> RedisAsync() => Redis(await TestDatabases.RedisAsync());

    public static StorageHarness Redis(string configuration) => Redis(c => c.UseRedis(configuration));

    public static StorageHarness Redis(StackExchange.Redis.ConfigurationOptions options) => Redis(c => c.UseRedis(options));

    private static StorageHarness Redis(Action<CronlynBuilder> useRedis) => new(h =>
    {
        var services = new ServiceCollection();
        services.AddCronlyn(useRedis);
        return h.Own(services.BuildServiceProvider()).GetRequiredService<IJobStorage>();
    });

    public async ValueTask DisposeAsync()
    {
        // Scopes before their root provider.
        for (var i = _owned.Count - 1; i >= 0; i--)
        {
            await _owned[i].DisposeAsync();
        }
    }
}
