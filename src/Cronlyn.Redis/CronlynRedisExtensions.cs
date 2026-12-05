using Cronlyn.Redis;
using Cronlyn.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using StackExchange.Redis;

namespace Cronlyn;

/// <summary>Stores Cronlyn's jobs in Redis (<c>UseRedis</c>).</summary>
public static class CronlynRedisExtensions
{
    /// <summary>
    /// Stores jobs in Redis from a StackExchange.Redis configuration string: one server (<c>"localhost:6379"</c>), the nodes of a Redis Cluster,
    /// or Sentinels with <c>serviceName=</c>, plus options such as <c>ssl=true</c> and <c>password=</c>.
    /// </summary>
    public static CronlynBuilder UseRedis(this CronlynBuilder cronlyn, string configuration)
        => cronlyn.UseRedis(ConfigurationOptions.Parse(configuration));

    /// <summary>Stores jobs in Redis with StackExchange.Redis options built in code, for what a configuration string cannot hold, such as the certificate authority that signed the server's TLS certificate.</summary>
    public static CronlynBuilder UseRedis(this CronlynBuilder cronlyn, ConfigurationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        cronlyn.Services.RemoveAll<IJobStorage>();
        cronlyn.Services.AddSingleton<IJobStorage>(_ => new RedisJobStorage(options));
        return cronlyn;
    }
}
