using Cronlyn.Redis;
using Cronlyn.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Cronlyn;

/// <summary>Stores Cronlyn's jobs in Redis (<c>UseRedis</c>).</summary>
public static class CronlynRedisExtensions
{
    /// <summary>Stores jobs in Redis, for example <c>cronlyn.UseRedis("localhost:6379")</c>.</summary>
    public static CronlynBuilder UseRedis(this CronlynBuilder cronlyn, string configuration)
    {
        cronlyn.Services.RemoveAll<IJobStorage>();
        cronlyn.Services.AddSingleton<IJobStorage>(_ => new RedisJobStorage(configuration));
        return cronlyn;
    }
}
