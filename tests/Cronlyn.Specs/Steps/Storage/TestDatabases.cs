using System.Data.Common;
using DotNet.Testcontainers.Containers;
using Microsoft.EntityFrameworkCore;
using StackExchange.Redis;
using Testcontainers.MsSql;
using Testcontainers.MySql;
using Testcontainers.PostgreSql;
using Testcontainers.Redis;

namespace Cronlyn.Specs.Steps.Storage;

/// <summary>
/// Database servers for storage tests: one container per server for the whole test run (started on first use, removed by Testcontainers
/// when the process exits), and a fresh database for every caller. Shared by Cronlyn.Specs and Cronlyn.Storage.Tests (linked source).
/// </summary>
public static class TestDatabases
{
    private static readonly Lazy<Task<PostgreSqlContainer>> Postgres = new(() => StartAsync(new PostgreSqlBuilder("postgres:17").Build()));
    private static readonly Lazy<Task<MsSqlContainer>> SqlServer = new(() => StartAsync(new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build()));
    private static readonly Lazy<Task<MySqlContainer>> MySql = new(() => StartAsync(new MySqlBuilder("mysql:8.4").WithUsername("root").Build()));
    private static readonly Lazy<Task<RedisContainer>> Redis = new(() => StartAsync(new RedisBuilder("redis:7.4-alpine").Build()));
    private static int _redisDatabase = -1;

    /// <summary>The providers <see cref="ConfigureAsync"/> knows, by the names the features use.</summary>
    public static readonly IReadOnlyList<string> EntityFrameworkProviders = ["SQLite", "PostgreSQL", "SQL Server", "MySQL"];

    /// <summary>Configures a DbContext on a new, empty database of <paramref name="provider"/>.</summary>
    public static async Task<Action<DbContextOptionsBuilder>> ConfigureAsync(string provider)
    {
        switch (provider)
        {
            case "SQLite":
                var file = Path.Combine(Path.GetTempPath(), $"cronlyn-{Guid.NewGuid():N}.db");
                return o => o.UseSqlite($"Data Source={file}");
            case "PostgreSQL":
                var postgres = WithDatabase((await Postgres.Value).GetConnectionString());
                return o => o.UseNpgsql(postgres);
            case "SQL Server":
                var sqlServer = WithDatabase((await SqlServer.Value).GetConnectionString());
                return o => o.UseSqlServer(sqlServer);
            case "MySQL":
                var mySql = WithDatabase((await MySql.Value).GetConnectionString());
                return o => o.UseMySQL(mySql);
            default:
                throw new ArgumentOutOfRangeException(nameof(provider), provider, "Unknown EF Core provider.");
        }
    }

    /// <summary>A Redis configuration string on an emptied logical database (16 in rotation: callers must not run more than 16 at a time).</summary>
    public static async Task<string> RedisAsync()
    {
        var server = (await Redis.Value).GetConnectionString();
        var database = Interlocked.Increment(ref _redisDatabase) % 16;
        await using var connection = await ConnectionMultiplexer.ConnectAsync($"{server},allowAdmin=true");
        await connection.GetDatabase(database).ExecuteAsync("FLUSHDB");
        return $"{server},defaultDatabase={database}";
    }

    /// <summary>Creates the Cronlyn tables (and the test tables) in the context's database.</summary>
    public static async Task CreateTablesAsync(Action<DbContextOptionsBuilder> configure)
    {
        var options = new DbContextOptionsBuilder<CronlynTestDbContext>();
        configure(options);
        await using var db = new CronlynTestDbContext(options.Options);
        await db.Database.EnsureCreatedAsync();
    }

    private static string WithDatabase(string connectionString)
    {
        var builder = new DbConnectionStringBuilder { ConnectionString = connectionString };
        builder["Database"] = "cronlyn_" + Guid.NewGuid().ToString("N")[..12];
        return builder.ConnectionString;
    }

    private static async Task<T> StartAsync<T>(T container) where T : IContainer
    {
        await container.StartAsync();
        return container;
    }
}

/// <summary>An application DbContext with the Cronlyn tables and an orders table.</summary>
public sealed class CronlynTestDbContext(DbContextOptions<CronlynTestDbContext> options) : DbContext(options)
{
    public DbSet<TestOrder> Orders => Set<TestOrder>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyCronlynConfiguration();
        modelBuilder.Entity<TestOrder>().Property(o => o.Customer).HasMaxLength(100);
    }
}

public sealed class TestOrder
{
    public int Id { get; set; }
    public string Customer { get; set; } = "";
}
