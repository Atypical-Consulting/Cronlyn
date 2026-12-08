namespace Cronlyn;

/// <summary>
/// Chooses the retry policy of a failed attempt at the moment it fails, in place of the job's own <see cref="JobBuilder.Retry"/>, for
/// example from settings the application's users change at run time. Registered with
/// <see cref="CronlynBuilder.AddRetryPolicyProvider{TProvider}"/>, resolved in a new DI scope at each failure.
/// </summary>
public interface IRetryPolicyProvider
{
    /// <summary>The policy for this failure only: its attempts, delay and non-retryable exceptions; <see langword="null"/> keeps the job's own policy.</summary>
    /// <param name="context">The job and the attempt that failed.</param>
    /// <param name="cancellationToken">Signalled when the host stops; the job's own policy then applies.</param>
    /// <returns>The policy to apply, or <see langword="null"/> for the job's own <see cref="JobBuilder.Retry"/>.</returns>
    ValueTask<RetryPolicy?> GetPolicyAsync(RetryPolicyContext context, CancellationToken cancellationToken);
}

/// <summary>The failed attempt an <see cref="IRetryPolicyProvider"/> is asked about.</summary>
/// <param name="JobName">The registered name of the job type.</param>
/// <param name="RecurringJobName">The recurring job that created the execution; <see langword="null"/> for a one-off job.</param>
/// <param name="Attempt">The number of the attempt that failed, as <see cref="JobContext.Attempt"/> counts it: 1 for the first, still counting after a replay.</param>
/// <param name="Exception">The exception the attempt threw.</param>
public sealed record RetryPolicyContext(string JobName, string? RecurringJobName, int Attempt, Exception Exception);
