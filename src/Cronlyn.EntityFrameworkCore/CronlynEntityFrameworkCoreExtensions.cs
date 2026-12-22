using Cronlyn.Engine;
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

    /// <summary>
    /// Adds a job to the DbContext of this scope without storing it: your <c>SaveChanges</c> stores it with your data, or neither. The options
    /// <see cref="EnqueueOptions.IdempotencyKey"/> and <see cref="EnqueueOptions.Tenant"/> are refused with <c>CRN-INVALID-REQUEST</c>.
    /// </summary>
    /// <param name="jobs">The scheduler resolved from the same scope as the DbContext.</param>
    /// <param name="payload">The job's payload, serialized now: a key the database generates at <c>SaveChanges</c> is not known yet.</param>
    /// <param name="options">The options of this job.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The id the job has once it is stored.</returns>
    public static Task<JobId> AddToDbContextAsync<TJob>(
        this IJobScheduler jobs, object payload, EnqueueOptions? options = null, CancellationToken cancellationToken = default)
        where TJob : class
    {
        var scheduler = Local(jobs);
        var definition = scheduler.Registry.Get<TJob>();
        return scheduler.AddAsync(definition, definition.SerializePayload(payload), options, cancellationToken);
    }

    /// <summary>
    /// Adds a job with no payload to the DbContext of this scope, as
    /// <see cref="AddToDbContextAsync{TJob}(IJobScheduler, object, EnqueueOptions?, CancellationToken)"/> does.
    /// </summary>
    /// <param name="jobs">The scheduler resolved from the same scope as the DbContext.</param>
    /// <param name="options">The options of this job.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The id the job has once it is stored.</returns>
    public static Task<JobId> AddToDbContextAsync<TJob>(this IJobScheduler jobs, EnqueueOptions? options = null, CancellationToken cancellationToken = default)
        where TJob : class, IJob
    {
        var scheduler = Local(jobs);
        return scheduler.AddAsync(scheduler.Registry.Get<TJob>(), null, options, cancellationToken);
    }

    private static JobScheduler Local(IJobScheduler jobs)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        return jobs as JobScheduler ?? throw new NotSupportedException("Only the scheduler AddCronlyn or AddCronlynClient registers can add a job to a DbContext.");
    }
}
