using Cronlyn.EntityFrameworkCore;
using Cronlyn.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Cronlyn;

/// <summary>Stores Cronlyn's jobs in your own DbContext (<c>UseEntityFrameworkCore</c>).</summary>
public static class CronlynEntityFrameworkCoreExtensions
{
    /// <summary>
    /// Stores jobs in <typeparamref name="TContext"/> (its model must call <c>modelBuilder.ApplyCronlynConfiguration()</c>).
    /// The storage is scoped: an <see cref="IJobScheduler"/> resolved from the same scope as the DbContext joins its current transaction.
    /// </summary>
    public static CronlynBuilder UseEntityFrameworkCore<TContext>(this CronlynBuilder cronlyn)
        where TContext : DbContext
    {
        cronlyn.Services.RemoveAll<IJobStorage>();
        cronlyn.Services.AddScoped<IJobStorage, EntityFrameworkCoreJobStorage<TContext>>();
        return cronlyn;
    }
}
