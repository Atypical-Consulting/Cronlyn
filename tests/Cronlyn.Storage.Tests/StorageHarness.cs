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

    /// <summary>Writes a recurring job as 0.1 stored it (after the 0.2 migration, for EF Core); null for a provider with nothing to upgrade.</summary>
    internal Func<LegacyRecurringJob, Task>? WriteLegacyRecurringJobAsync { get; private init; }

    /// <summary>Turns the stored waiting jobs of a recurring job into what 0.1 wrote; null for a provider whose layout 0.2 did not change.</summary>
    internal Func<string, Task>? WriteLegacyWaitingJobsAsync { get; private init; }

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
            WriteLegacyRecurringJobAsync = async legacy =>
            {
                var options = new DbContextOptionsBuilder<CronlynTestDbContext>();
                configure(options);
                await using var db = new CronlynTestDbContext(options.Options);
                await InsertLegacyRowAsync(db, legacy);
            },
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

    /// <summary>
    /// The row of a 0.1 recurring job once the 0.2 migration has added its columns: the 0.1 columns set, the new ones null, or 0 for the
    /// columns that cannot be null (as a migration adds them). Names come from the model, as the provider reads them.
    /// </summary>
    private static Task InsertLegacyRowAsync(CronlynTestDbContext db, LegacyRecurringJob legacy)
    {
        var values = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["Name"] = legacy.Name, ["Cron"] = legacy.Cron, ["TimeZone"] = legacy.TimeZone, ["CodeCron"] = legacy.CodeCron, ["CodeTimeZone"] = legacy.CodeTimeZone,
            ["Payload"] = legacy.Payload, ["IsPaused"] = legacy.IsPaused, ["CreatedAt"] = legacy.CreatedAt.UtcTicks, ["UpdatedAt"] = legacy.CreatedAt.UtcTicks,
            ["LastOccurrence"] = legacy.LastOccurrence?.UtcTicks, ["UpdatedBy"] = legacy.UpdatedBy,
        };
        var entity = db.Model.GetEntityTypes().Single(e => e.ClrType.Name == "RecurringJobRow");
        var store = Microsoft.EntityFrameworkCore.Metadata.StoreObjectIdentifier.Table(entity.GetTableName()!, entity.GetSchema());
        var sql = db.GetService<ISqlGenerationHelper>();
        var properties = entity.GetProperties().ToList();
        var args = properties.Select(p => values.TryGetValue(p.Name, out var v) ? v
            : Nullable.GetUnderlyingType(p.ClrType) is null && p.ClrType.IsValueType ? Convert.ChangeType(0, p.ClrType.IsEnum ? typeof(int) : p.ClrType, System.Globalization.CultureInfo.InvariantCulture) : null).ToArray();
        var text = $"INSERT INTO {sql.DelimitIdentifier(store.Name, store.Schema)} ({string.Join(", ", properties.Select(p => sql.DelimitIdentifier(p.GetColumnName(store)!)))}) "
                   + $"VALUES ({string.Join(", ", properties.Select((_, i) => "{" + i + "}"))})";
        return db.Database.ExecuteSqlRawAsync(text, args!);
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
        // The 0.1 layout: a hash per recurring job and the set of their names.
        WriteLegacyRecurringJobAsync = async legacy =>
        {
            await using var connection = await connect();
            var redis = connection.GetDatabase();
            var fields = new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["name"] = legacy.Name, ["cron"] = legacy.Cron, ["tz"] = legacy.TimeZone, ["codeCron"] = legacy.CodeCron, ["codeTz"] = legacy.CodeTimeZone,
                ["payload"] = legacy.Payload, ["paused"] = legacy.IsPaused ? "1" : "0", ["created"] = Ticks(legacy.CreatedAt), ["updated"] = Ticks(legacy.CreatedAt),
                ["last"] = legacy.LastOccurrence is { } last ? Ticks(last) : null, ["by"] = legacy.UpdatedBy,
            };
            await redis.HashSetAsync("{cronlyn}:rec:" + legacy.Name, [.. fields.Where(f => f.Value is not null).Select(f => new HashEntry(f.Key, f.Value))]);
            await redis.SetAddAsync("{cronlyn}:recs", legacy.Name);
        },
        // 0.1 kept no set of the waiting jobs of a recurring job.
        WriteLegacyWaitingJobsAsync = async recurringJobName =>
        {
            await using var connection = await connect();
            await connection.GetDatabase().KeyDeleteAsync("{cronlyn}:recwait:" + recurringJobName);
        },
        CounterStoredAsync = async key =>
        {
            await using var connection = await connect();
            return await connection.GetDatabase().KeyExistsAsync("{cronlyn}:counter:" + key);
        },
    };

    private static string Ticks(DateTimeOffset time) => time.UtcTicks.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public async ValueTask DisposeAsync()
    {
        // Scopes before their root provider.
        for (var i = _owned.Count - 1; i >= 0; i--)
        {
            await _owned[i].DisposeAsync();
        }
    }
}

/// <summary>A recurring job as 0.1 stored it.</summary>
internal sealed record LegacyRecurringJob(string Name, string Cron, string? TimeZone, string? CodeCron, string? CodeTimeZone, DateTimeOffset CreatedAt)
{
    public string? Payload { get; init; }
    public bool IsPaused { get; init; }
    public DateTimeOffset? LastOccurrence { get; init; }
    public string? UpdatedBy { get; init; }
}
