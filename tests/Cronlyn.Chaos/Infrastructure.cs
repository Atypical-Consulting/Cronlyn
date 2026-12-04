using System.Data.Common;
using System.Net.Http.Json;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Networks;
using Testcontainers.MsSql;
using Testcontainers.MySql;
using Testcontainers.PostgreSql;
using Testcontainers.Redis;

namespace Cronlyn.Chaos;

/// <summary>A database server reachable from the host, and from Toxiproxy inside the Docker network by <see cref="Alias"/>.</summary>
public sealed record Server(string ConnectionString, string Alias, int InternalPort);

/// <summary>
/// The servers, on one Docker network with a Toxiproxy container: one container per server for the whole run (started on first use,
/// removed by Testcontainers when the process exits).
/// </summary>
public static class Infrastructure
{
    public const int FirstProxyPort = 8666;
    public const int ProxyPorts = 4;

    private static readonly Lazy<Task<INetwork>> Network = new(async () =>
    {
        var network = new NetworkBuilder().Build();
        await network.CreateAsync();
        return network;
    });

    private static readonly Lazy<Task<PostgreSqlContainer>> Postgres = new(() => StartAsync(n => new PostgreSqlBuilder("postgres:17")
        .WithNetwork(n).WithNetworkAliases("postgres").WithCommand("-c", "max_connections=500").Build()));

    private static readonly Lazy<Task<MsSqlContainer>> SqlServer = new(() => StartAsync(n => new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest")
        .WithNetwork(n).WithNetworkAliases("mssql").Build()));

    private static readonly Lazy<Task<MySqlContainer>> MySql = new(() => StartAsync(n => new MySqlBuilder("mysql:8.4")
        .WithUsername("root").WithNetwork(n).WithNetworkAliases("mysql").WithCommand("--max-connections=500").Build()));

    private static readonly Lazy<Task<RedisContainer>> Redis = new(() => StartAsync(n => new RedisBuilder("redis:7.4-alpine")
        .WithNetwork(n).WithNetworkAliases("redis").Build()));

    private static readonly Lazy<Task<IContainer>> Toxiproxy = new(() => StartAsync(n =>
    {
        var builder = new ContainerBuilder("ghcr.io/shopify/toxiproxy:2.12.0").WithNetwork(n).WithPortBinding(8474, true);
        for (var i = 0; i < ProxyPorts; i++)
        {
            builder = builder.WithPortBinding(FirstProxyPort + i, true);
        }

        return builder.WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(8474).ForPath("/version"))).Build();
    }));

    public static async Task<Server> ServerAsync(string provider) => provider switch
    {
        "PostgreSQL" => new((await Postgres.Value).GetConnectionString(), "postgres", 5432),
        "SQL Server" => new((await SqlServer.Value).GetConnectionString(), "mssql", 1433),
        "MySQL" => new((await MySql.Value).GetConnectionString(), "mysql", 3306),
        "Redis" => new((await Redis.Value).GetConnectionString(), "redis", 6379),
        _ => throw new ArgumentOutOfRangeException(nameof(provider), provider, null),
    };

    public static async Task<Toxiproxy> ToxiproxyAsync()
    {
        var container = await Toxiproxy.Value;
        return new Toxiproxy(container, new HttpClient { BaseAddress = new Uri($"http://{container.Hostname}:{container.GetMappedPublicPort(8474)}") });
    }

    /// <summary>The same connection string, pointing at another port of the host (a Toxiproxy proxy).</summary>
    public static string WithPort(string provider, string connectionString, int port)
    {
        if (provider == "Redis")
        {
            var parts = connectionString.Split(',');
            parts[0] = $"{parts[0][..parts[0].LastIndexOf(':')]}:{port}";
            return string.Join(',', parts);
        }

        var builder = new DbConnectionStringBuilder { ConnectionString = connectionString };
        if (provider == "SQL Server")
        {
            builder["Server"] = $"{((string)builder["Server"]).Split(',')[0]},{port}";
        }
        else
        {
            builder["Port"] = port;
        }

        return builder.ConnectionString;
    }

    private static async Task<T> StartAsync<T>(Func<INetwork, T> build) where T : IContainer
    {
        var container = build(await Network.Value);
        await container.StartAsync();
        return container;
    }
}

/// <summary>The Toxiproxy HTTP API: one proxy per node, so a fault can hit every node or only one.</summary>
public sealed class Toxiproxy(IContainer container, HttpClient http)
{
    /// <summary>Creates (or recreates) proxy <paramref name="index"/> in front of <paramref name="upstream"/>; returns its port on the host.</summary>
    public async Task<int> CreateAsync(int index, Server upstream)
    {
        var name = Name(index);
        await http.DeleteAsync($"/proxies/{name}");
        var port = Infrastructure.FirstProxyPort + index;
        (await http.PostAsJsonAsync("/proxies", new { name, listen = $"0.0.0.0:{port}", upstream = $"{upstream.Alias}:{upstream.InternalPort}", enabled = true }))
            .EnsureSuccessStatusCode();
        return container.GetMappedPublicPort(port);
    }

    /// <summary>A disabled proxy closes its connections and refuses new ones: the node is cut off from the storage.</summary>
    public async Task SetEnabledAsync(int index, bool enabled)
        => (await http.PostAsJsonAsync($"/proxies/{Name(index)}", new { enabled })).EnsureSuccessStatusCode();

    public async Task AddLatencyAsync(int index, int latencyMs, int jitterMs)
    {
        foreach (var stream in new[] { "upstream", "downstream" })
        {
            (await http.PostAsJsonAsync($"/proxies/{Name(index)}/toxics", new
            {
                name = $"latency-{stream}",
                type = "latency",
                stream,
                toxicity = 1.0,
                attributes = new { latency = latencyMs, jitter = jitterMs },
            })).EnsureSuccessStatusCode();
        }
    }

    public async Task RemoveLatencyAsync(int index)
    {
        await http.DeleteAsync($"/proxies/{Name(index)}/toxics/latency-upstream");
        await http.DeleteAsync($"/proxies/{Name(index)}/toxics/latency-downstream");
    }

    private static string Name(int index) => $"node{index}";
}
