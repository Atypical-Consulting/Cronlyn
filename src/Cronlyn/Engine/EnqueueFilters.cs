using Cronlyn.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Engine;

/// <summary>Runs the registered <see cref="IEnqueueFilter"/>s on a job about to be stored.</summary>
internal static class EnqueueFilters
{
    internal const string VetoPrefix = "vetoed: ";

    /// <summary>Runs every filter in registration order and returns the job with the tags and tenant they set; a filter's exception propagates.</summary>
    internal static async Task<NewJob> ApplyAsync(IServiceProvider services, NewJob job, CancellationToken cancellationToken)
    {
        var filters = services.GetServices<IEnqueueFilter>().ToList();
        if (filters.Count == 0)
        {
            return job;
        }

        var context = new EnqueueContext(job.JobName, job.Payload, job.Queue, job.DueAt, job.RecurringJobName, job.Tenant, job.Tags);
        foreach (var filter in filters)
        {
            await filter.OnEnqueueAsync(context, cancellationToken);
        }

        return job with
        {
            Tenant = string.IsNullOrWhiteSpace(context.Tenant) ? null : context.Tenant,
            Tags = context.Tags.Count == 0 ? NewJob.Empty : new Dictionary<string, string>(context.Tags, StringComparer.Ordinal),
        };
    }

    /// <summary>Like <see cref="ApplyAsync"/> for a recurring occurrence: a refused occurrence is stored as skipped, with the reason.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Whatever a filter throws refuses the occurrence, which is recorded as skipped with the message.")]
    internal static async Task<NewJob> ApplyToOccurrenceAsync(IServiceProvider services, NewJob job, CancellationToken cancellationToken)
    {
        if (job.State == JobState.Skipped)
        {
            return job;
        }

        try
        {
            return await ApplyAsync(services, job, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return job with
            {
                State = JobState.Skipped,
                Metadata = new Dictionary<string, string>(job.Metadata, StringComparer.Ordinal) { [Calendars.SkipReasonKey] = VetoPrefix + exception.Message },
            };
        }
    }
}
