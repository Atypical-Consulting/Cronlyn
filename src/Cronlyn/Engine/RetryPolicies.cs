using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Cronlyn.Engine;

/// <summary>Resolves the retry policy of one failed attempt: the <see cref="IRetryPolicyProvider"/>'s answer, else the job's own policy.</summary>
internal static partial class RetryPolicies
{
    /// <summary>
    /// Asks the registered provider, if any, in a new DI scope; <see langword="null"/>, or a provider that cannot be created or throws (logged
    /// without its message, which may hold business data), keeps <see cref="JobBuilder.Retry"/>. Cronlyn's own delivery and poll jobs keep
    /// their policies and are never passed to the provider.
    /// </summary>
    /// <param name="scopes">Creates the DI scope of this failure.</param>
    /// <param name="definition">The job type that failed.</param>
    /// <param name="recurringJobName">The recurring job that created the execution, if any.</param>
    /// <param name="attempt">The number of the attempt that failed, 1 for the first.</param>
    /// <param name="exception">What the attempt threw.</param>
    /// <param name="logger">Where a failing provider is reported.</param>
    /// <param name="cancellationToken">Signalled when the host stops.</param>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Whatever the provider throws, the job's own policy applies: a broken settings store never loses a failure.")]
    public static async ValueTask<RetryPolicy> ResolveAsync(
        IServiceScopeFactory scopes, JobDefinition definition, string? recurringJobName, int attempt, Exception exception, ILogger logger, CancellationToken cancellationToken)
    {
        if (definition.JobType == typeof(ResultDelivery.DeliveryJob) || definition.JobType == typeof(PollTriggers.PollJob))
        {
            return definition.Options.Retry;
        }

        try
        {
            await using var scope = scopes.CreateAsyncScope();
            return scope.ServiceProvider.GetService<IRetryPolicyProvider>() is { } provider
                && await provider.GetPolicyAsync(new RetryPolicyContext(definition.Name, recurringJobName, attempt, exception), cancellationToken) is { } policy
                ? policy
                : definition.Options.Retry;
        }
        catch (Exception failure)
        {
            LogProviderFailed(logger, definition.Name, failure.GetType().FullName);
            return definition.Options.Retry;
        }
    }

    [LoggerMessage(EventName = "RetryPolicyProviderFailed", Level = LogLevel.Warning, Message = "The retry policy provider failed for job {JobName} ({ExceptionType}); the job's own retry policy applies.")]
    private static partial void LogProviderFailed(ILogger logger, string jobName, string? exceptionType);
}
