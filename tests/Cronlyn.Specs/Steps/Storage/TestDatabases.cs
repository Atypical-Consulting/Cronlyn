using System.Data.Common;
using DotNet.Testcontainers.Containers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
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
    // Every test gets a database, and every database its own connection pool, whose idle connections stay open for minutes: past about a
    // hundred tests of one server in one run they reach its default client limit (100 on PostgreSQL, 151 on MySQL).
    private static readonly Lazy<Task<PostgreSqlContainer>> Postgres = new(() => StartAsync(new PostgreSqlBuilder("postgres:17").WithCommand("-c", "max_connections=1000").Build()));
    private static readonly Lazy<Task<MsSqlContainer>> SqlServer = new(() => StartAsync(new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build()));
    private static readonly Lazy<Task<MySqlContainer>> MySql = new(() => StartAsync(new MySqlBuilder("mysql:8.4").WithUsername("root").WithCommand("--max-connections=1000").Build()));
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

    /// <summary>
    /// The configuration string of a Redis Cluster of 3 masters (no replicas), emptied. A cluster has one database only: callers must not use
    /// it at the same time (one scenario, one contract test class).
    /// </summary>
    public static async Task<string> RedisClusterAsync()
    {
        var configuration = await RedisCluster.Value;
        await using var connection = await ConnectionMultiplexer.ConnectAsync($"{configuration},allowAdmin=true");
        foreach (var server in connection.GetServers().Where(s => !s.IsReplica))
        {
            await server.FlushAllDatabasesAsync();
        }

        return configuration;
    }

    /// <summary>Options for a Redis server that only accepts TLS connections and requires a password, emptied; they trust the test CA that signed its certificate.</summary>
    public static async Task<ConfigurationOptions> RedisTlsAsync()
    {
        var (port, ca) = await RedisTls.Value;
        var options = ConfigurationOptions.Parse($"localhost:{port},ssl=true,sslHost=localhost,password={RedisTlsPassword},allowAdmin=true");
        options.TrustIssuer(ca);
        await using (var connection = await ConnectionMultiplexer.ConnectAsync(options))
        {
            await connection.GetServers()[0].FlushAllDatabasesAsync();
        }

        options.AllowAdmin = false;
        return options;
    }

    private const string RedisTlsPassword = "cronlyn-tls-test";
    private static readonly Lazy<Task<string>> RedisCluster = new(StartRedisClusterAsync);
    private static readonly Lazy<Task<(int Port, System.Security.Cryptography.X509Certificates.X509Certificate2 Ca)>> RedisTls = new(StartRedisTlsAsync);

    /// <summary>
    /// Three cluster nodes in one container. Each listens on a free host port published as the same port (its bus port stays inside), and announces 127.0.0.1: the
    /// addresses the cluster hands out (CLUSTER SLOTS, MOVED) then work both inside the container and from the tests.
    /// </summary>
    private static async Task<string> StartRedisClusterAsync()
    {
        int[] ports = [FreePort(), FreePort(), FreePort()];
        var nodes = string.Join(" ", ports.Select(p => $"127.0.0.1:{p}"));
        var script = string.Concat(ports.Select((p, i) => $"redis-server --port {p} --cluster-port {17000 + i} --cluster-enabled yes --cluster-config-file nodes-{p}.conf --cluster-announce-ip 127.0.0.1 --save '' --appendonly no & "))
            + $"until redis-cli -p {ports[2]} ping; do sleep 0.2; done; redis-cli --cluster create {nodes} --cluster-replicas 0 --cluster-yes; wait";
        var builder = new DotNet.Testcontainers.Builders.ContainerBuilder("redis:7.4-alpine")
            .WithEntrypoint("sh", "-c")
            .WithCommand(script)
            .WithWaitStrategy(DotNet.Testcontainers.Builders.Wait.ForUnixContainer()
                .UntilCommandIsCompleted("sh", "-c", string.Join(" && ", ports.Select(p => $"redis-cli -p {p} cluster info | grep -q cluster_state:ok"))));
        foreach (var port in ports)
        {
            builder = builder.WithPortBinding(port, port);
        }

        await StartAsync(builder.Build());
        return string.Join(",", ports.Select(p => $"127.0.0.1:{p}"));
    }

    /// <summary>A Redis server with TLS only (no plain port) and a password, its certificate signed by a CA made for the test run.</summary>
    private static async Task<(int, System.Security.Cryptography.X509Certificates.X509Certificate2)> StartRedisTlsAsync()
    {
        using var caKey = System.Security.Cryptography.RSA.Create(2048);
        using var serverKey = System.Security.Cryptography.RSA.Create(2048);
        var now = TimeProvider.System.GetUtcNow();
        var caRequest = new System.Security.Cryptography.X509Certificates.CertificateRequest(
            "CN=Cronlyn test CA", caKey, System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1);
        caRequest.CertificateExtensions.Add(new System.Security.Cryptography.X509Certificates.X509BasicConstraintsExtension(true, false, 0, true));
        caRequest.CertificateExtensions.Add(new System.Security.Cryptography.X509Certificates.X509KeyUsageExtension(
            System.Security.Cryptography.X509Certificates.X509KeyUsageFlags.KeyCertSign, true));
        using var ca = caRequest.CreateSelfSigned(now.AddDays(-1), now.AddDays(7));
        var serverRequest = new System.Security.Cryptography.X509Certificates.CertificateRequest(
            "CN=localhost", serverKey, System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1);
        var names = new System.Security.Cryptography.X509Certificates.SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        names.AddIpAddress(System.Net.IPAddress.Loopback);
        serverRequest.CertificateExtensions.Add(names.Build());
        serverRequest.CertificateExtensions.Add(new System.Security.Cryptography.X509Certificates.X509EnhancedKeyUsageExtension(
            [new System.Security.Cryptography.Oid("1.3.6.1.5.5.7.3.1")], false));
        using var server = serverRequest.Create(ca, now.AddDays(-1), now.AddDays(7), System.Security.Cryptography.RandomNumberGenerator.GetBytes(8));

        var container = new DotNet.Testcontainers.Builders.ContainerBuilder("redis:7.4-alpine")
            .WithResourceMapping(System.Text.Encoding.ASCII.GetBytes(ca.ExportCertificatePem()), DotNet.Testcontainers.Builders.FilePath.Of("/tls/ca.crt"))
            .WithResourceMapping(System.Text.Encoding.ASCII.GetBytes(server.ExportCertificatePem()), DotNet.Testcontainers.Builders.FilePath.Of("/tls/server.crt"))
            .WithResourceMapping(System.Text.Encoding.ASCII.GetBytes(serverKey.ExportPkcs8PrivateKeyPem()), DotNet.Testcontainers.Builders.FilePath.Of("/tls/server.key"))
            .WithCommand("redis-server", "--port", "0", "--tls-port", "6379", "--tls-cert-file", "/tls/server.crt", "--tls-key-file", "/tls/server.key",
                "--tls-ca-cert-file", "/tls/ca.crt", "--tls-auth-clients", "no", "--requirepass", RedisTlsPassword, "--save", "", "--appendonly", "no")
            .WithPortBinding(6379, true)
            // Redis is ready a few milliseconds before Docker forwards the published port on macOS: the first connection was refused (#218).
            .WithWaitStrategy(DotNet.Testcontainers.Builders.Wait.ForUnixContainer()
                .UntilMessageIsLogged("Ready to accept connections").UntilExternalTcpPortIsAvailable(6379))
            .Build();
        await StartAsync(container);
        return (container.GetMappedPublicPort(6379), System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadCertificate(ca.RawData));
    }

    private static int FreePort()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        return ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
    }

    /// <summary>Creates the Cronlyn tables (and the test tables) in the context's database.</summary>
    public static async Task CreateTablesAsync(Action<DbContextOptionsBuilder> configure, bool inOpsSchema = false)
    {
        if (inOpsSchema)
        {
            var ops = new DbContextOptionsBuilder<CronlynOpsTestDbContext>();
            configure(ops);
            await using var opsDb = new CronlynOpsTestDbContext(ops.Options);
            await opsDb.Database.EnsureCreatedAsync();
            return;
        }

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
        modelBuilder.Entity<TestOrder>().Property(o => o.Number).HasMaxLength(20);
        modelBuilder.Entity<TestOrder>().HasIndex(o => o.Number).IsUnique();
    }
}

/// <summary>An application DbContext whose model puts the Cronlyn tables in a schema of the test's choice.</summary>
public class CronlynSchemaTestDbContext(DbContextOptions options, string schema) : DbContext(options)
{
    public string Schema { get; } = schema;

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
        => optionsBuilder.ReplaceService<IModelCacheKeyFactory, SchemaModelCacheKeyFactory>(); // one model per schema, not per context type

    protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.ApplyCronlynConfiguration(Schema);
}

/// <summary>The schema <c>ops</c>, for the scenarios that run jobs on the moved tables.</summary>
public sealed class CronlynOpsTestDbContext(DbContextOptions<CronlynOpsTestDbContext> options) : CronlynSchemaTestDbContext(options, "ops");

internal sealed class SchemaModelCacheKeyFactory : IModelCacheKeyFactory
{
    public object Create(DbContext context, bool designTime) => (context.GetType(), (context as CronlynSchemaTestDbContext)?.Schema, designTime);
}

public sealed class TestOrder
{
    public int Id { get; set; }
    public string Customer { get; set; } = "";
    public string? Number { get; set; }
}
