using System.Text.Json;
using Cronlyn.Storage;

namespace Cronlyn.Engine;

/// <summary>The scoped <see cref="IJobScheduler"/>. Skeleton: the engine work package implements it.</summary>
internal sealed class JobScheduler(
    JobRegistry registry,
    CronlynBuilder options,
    IJobStorage storage,
    TimeProvider timeProvider,
    CronlynActor actor) : IJobScheduler
{
    public JobRegistry Registry { get; } = registry;

    internal CronlynBuilder Options { get; } = options;
    internal IJobStorage Storage { get; } = storage;
    internal TimeProvider TimeProvider { get; } = timeProvider;
    internal CronlynActor Actor { get; } = actor;

    public Task<JobId> EnqueueAsync<TJob>(object payload, EnqueueOptions? options = null, CancellationToken cancellationToken = default)
        where TJob : class => throw new NotImplementedException();

    public Task<JobId> EnqueueAsync<TJob>(EnqueueOptions? options = null, CancellationToken cancellationToken = default)
        where TJob : class, IJob => throw new NotImplementedException();

    public Task<JobId> EnqueueAsync(string jobName, JsonElement? payload = null, EnqueueOptions? options = null, CancellationToken cancellationToken = default)
        => throw new NotImplementedException();

    public Task<JobId> ScheduleAsync<TJob>(object payload, TimeSpan delay, EnqueueOptions? options = null, CancellationToken cancellationToken = default)
        where TJob : class => throw new NotImplementedException();

    public Task<JobId> ScheduleAsync<TJob>(object payload, DateTimeOffset runAt, EnqueueOptions? options = null, CancellationToken cancellationToken = default)
        where TJob : class => throw new NotImplementedException();

    public Task<JobId> ScheduleAsync(string jobName, JsonElement? payload, DateTimeOffset runAt, EnqueueOptions? options = null, CancellationToken cancellationToken = default)
        => throw new NotImplementedException();

    public Task ScheduleRecurringAsync(string jobName, string cron, string? timeZone = null, JsonElement? payload = null, CancellationToken cancellationToken = default)
        => throw new NotImplementedException();

    public Task PauseRecurringAsync(string name, CancellationToken cancellationToken = default) => throw new NotImplementedException();

    public Task ResumeRecurringAsync(string name, CancellationToken cancellationToken = default) => throw new NotImplementedException();

    public Task<JobId> TriggerRecurringAsync(string name, CancellationToken cancellationToken = default) => throw new NotImplementedException();

    public Task UpdateRecurringAsync(string name, string? cron = null, string? timeZone = null, CancellationToken cancellationToken = default)
        => throw new NotImplementedException();

    public Task<IReadOnlyList<DateTimeOffset>> GetNextOccurrencesAsync(string name, int count = 5, CancellationToken cancellationToken = default)
        => throw new NotImplementedException();

    public Task CancelAsync(JobId jobId, CancellationToken cancellationToken = default) => throw new NotImplementedException();

    public Task RetryAsync(JobId jobId, CancellationToken cancellationToken = default) => throw new NotImplementedException();

    public Task<bool> DeleteAsync(JobId jobId, CancellationToken cancellationToken = default) => throw new NotImplementedException();

    public Task<JobExecution?> GetJobAsync(JobId jobId, CancellationToken cancellationToken = default) => Storage.GetJobAsync(jobId, cancellationToken);

    public Task<IReadOnlyList<JobExecution>> GetExecutionsAsync(string jobName, CancellationToken cancellationToken = default)
        => throw new NotImplementedException();

    public Task WaitUntilIdleAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();

    public JobChain Chain() => new((chain, cancellationToken) => throw new NotImplementedException());
}
