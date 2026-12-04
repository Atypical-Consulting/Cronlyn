using Cronlyn;
using Cronlyn.Engine;
using Cronlyn.Storage;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;

namespace Microsoft.Extensions.DependencyInjection;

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

        services.AddSingleton(builder);
        services.AddSingleton(new JobRegistry(builder.Jobs));
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddScoped<CronlynActor>();
        services.TryAddScoped<IJobScheduler, JobScheduler>();
        services.TryAddSingleton<IScheduleParser, RuleBasedScheduleParser>();
        services.TryAddScoped<IFailureExplainer, RuleBasedFailureExplainer>(); // Scoped: it reads IJobStorage, which is scoped with EF Core.
        services.TryAddSingleton(new SecretRedactor(builder.Redaction));
        services.TryAddSingleton<IJobStorage, InMemoryJobStorage>();
        services.TryAddSingleton<CronlynHostedService>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ILoggerProvider, ExecutionLoggerProvider>());

        if (!isClient)
        {
            services.AddHostedService(sp => sp.GetRequiredService<CronlynHostedService>());
        }

        return services;
    }

    /// <summary>Registers the <c>cronlyn-storage</c> health check, <c>Unhealthy</c> when the storage provider is unreachable.</summary>
    public static IHealthChecksBuilder AddCronlyn(this IHealthChecksBuilder builder)
        => builder.AddCheck<CronlynStorageHealthCheck>(CronlynTelemetry.HealthCheckName, HealthStatus.Unhealthy);
}
