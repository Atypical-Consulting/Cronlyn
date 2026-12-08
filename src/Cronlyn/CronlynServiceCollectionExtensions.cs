using Cronlyn;
using Cronlyn.Engine;
using Cronlyn.Storage;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers Cronlyn in a service collection.</summary>
public static class CronlynServiceCollectionExtensions
{
    /// <summary>Adds the Cronlyn scheduler: it stores jobs and runs them on this node.</summary>
    public static IServiceCollection AddCronlyn(this IServiceCollection services, Action<CronlynBuilder> configure)
        => services.AddCronlynCore(configure, isClient: false);

    /// <summary>Adds Cronlyn in client mode: the application stores jobs and never runs them, and never removes recurring jobs.</summary>
    public static IServiceCollection AddCronlynClient(this IServiceCollection services, Action<CronlynBuilder> configure)
        => services.AddCronlynCore(configure, isClient: true);

    private static IServiceCollection AddCronlynCore(this IServiceCollection services, Action<CronlynBuilder> configure, bool isClient)
    {
        var builder = new CronlynBuilder(services, isClient);
        configure(builder);
        ResultDelivery.Register(builder);
        PollTriggers.Register(builder);
        FileTriggers.Register(builder);
        WebhookTrigger.Validate(builder);

        services.AddSingleton(builder);
        services.AddSingleton(new JobRegistry(builder.Jobs));
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddScoped<CronlynActor>();
        services.TryAddSingleton(builder.Authorization);
        services.TryAddSingleton<IScheduleParser, RuleBasedScheduleParser>();
        services.TryAddSingleton(new SecretRedactor(builder.Redaction));

        if (builder.RemoteApi is not null)
        {
            // Over HTTP (UseApi), IJobScheduler is the API client: no storage, no engine, nothing that reads a storage.
            return isClient ? services : throw new InvalidOperationException(
                "UseApi is for client mode only: call it in AddCronlynClient. A node of AddCronlyn runs jobs, so it needs a storage (UseInMemory, UseEntityFrameworkCore, UseRedis).");
        }

        services.TryAddScoped<IJobScheduler, JobScheduler>();
        services.TryAddScoped(ApprovalService.Create);
        services.TryAddScoped<Cronlyn.Remote.RemoteOperations>();
        services.TryAddScoped<IFailureExplainer, RuleBasedFailureExplainer>(); // Scoped: it reads IJobStorage, which is scoped with EF Core.
        services.TryAddSingleton<IJobStorage, InMemoryJobStorage>();
        InstrumentedJobStorage.Decorate(services);
        AlertMonitor.Validate(builder);
        services.TryAddSingleton<JobEvents>();
        services.TryAddSingleton<Throughput>();
        services.TryAddSingleton<AlertTransport>();
        services.TryAddSingleton<AlertSender>();
        services.TryAddSingleton<AlertMonitor>();
        services.TryAddScoped(sp => new AlertService(
            builder, sp.GetRequiredService<AlertSender>(), sp.GetRequiredService<IJobStorage>(), sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<CronlynActor>()));
        services.TryAddSingleton<RecurringEngine>();
        services.TryAddSingleton<CronlynHostedService>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ILoggerProvider, ExecutionLoggerProvider>());
        services.AddHttpClient(); // IHttpClientFactory, for the named clients of job.SendResultTo

        if (!isClient)
        {
            services.AddHostedService(sp => sp.GetRequiredService<CronlynHostedService>());
            services.TryAddSingleton<ICronlynNode>(sp => sp.GetRequiredService<CronlynHostedService>());
        }

        return services;
    }

    /// <summary>
    /// Registers the <c>cronlyn-storage</c> health check, <c>Unhealthy</c> when the storage provider is unreachable, and a
    /// <c>cronlyn-job:&lt;name&gt;</c> check per job declared with <see cref="JobBuilderExtensions.RequireSuccessWithin{T}"/>. All carry the tag <c>cronlyn</c>.
    /// </summary>
    public static IHealthChecksBuilder AddCronlyn(this IHealthChecksBuilder builder)
    {
        // The jobs are read when the health check options are built, so AddCronlyn and AddHealthChecks can come in any order.
        builder.Services.AddSingleton<IConfigureOptions<HealthCheckServiceOptions>>(services => new ConfigureOptions<HealthCheckServiceOptions>(options =>
        {
            foreach (var job in services.GetService<JobRegistry>()?.All ?? [])
            {
                if (job.Options.SuccessWindow is not null || job.Options.Deadline is not null)
                {
                    var definition = job;
                    options.Registrations.Add(new HealthCheckRegistration(
                        CronlynTelemetry.JobHealthCheckPrefix + job.Name,
                        sp => new CronlynJobHealthCheck(
                            sp.GetRequiredService<IJobStorage>(), sp.GetRequiredService<TimeProvider>(), definition, sp.GetRequiredService<CronlynBuilder>().MisfireThreshold),
                        HealthStatus.Unhealthy,
                        [CronlynTelemetry.HealthCheckTag]));
                }
            }
        }));
        return builder.AddCheck<CronlynStorageHealthCheck>(CronlynTelemetry.HealthCheckName, HealthStatus.Unhealthy, [CronlynTelemetry.HealthCheckTag]);
    }
}
