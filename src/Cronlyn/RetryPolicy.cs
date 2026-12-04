namespace Cronlyn;

/// <summary>How a failing job is retried. <see cref="Attempts"/> counts every attempt, the first included.</summary>
public sealed class RetryPolicy
{
    private RetryPolicy(int attempts, TimeSpan initialDelay, double jitter, IReadOnlyList<Type> doNotRetry)
    {
        Attempts = attempts;
        InitialDelay = initialDelay;
        Jitter = jitter;
        NonRetryableExceptions = doNotRetry;
    }

    /// <summary>5 attempts, exponential from 2 seconds, 20% jitter, every exception retried.</summary>
    public static RetryPolicy Default { get; } = Exponential(5, TimeSpan.FromSeconds(2), 0.2);

    /// <summary>The maximum number of attempts, the first included, before the job is dead-lettered.</summary>
    public int Attempts { get; }

    /// <summary>The delay before the first retry; each next delay doubles.</summary>
    public TimeSpan InitialDelay { get; }

    /// <summary>Each delay varies randomly by up to this fraction either way (0.2 = ±20%).</summary>
    public double Jitter { get; }

    internal IReadOnlyList<Type> NonRetryableExceptions { get; }

    /// <summary>Retries with exponential backoff: <paramref name="initialDelay"/>, then doubling, each delay varied by <paramref name="jitter"/>.</summary>
    /// <param name="attempts">Every attempt, the first included; at least 1.</param>
    /// <param name="initialDelay">The delay before the first retry.</param>
    /// <param name="jitter">The random variation of each delay, as a fraction either way (0.2 = ±20%); 0 by default.</param>
    public static RetryPolicy Exponential(int attempts, TimeSpan initialDelay, double jitter = 0)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(attempts, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(jitter);
        return new RetryPolicy(attempts, initialDelay, jitter, []);
    }

    /// <summary>An exception of this type (or a derived one) sends the job to <see cref="JobState.DeadLettered"/> at once.</summary>
    public RetryPolicy DoNotRetry<TException>() where TException : Exception
        => new(Attempts, InitialDelay, Jitter, [.. NonRetryableExceptions, typeof(TException)]);

    internal bool ShouldRetry(Exception exception) => !NonRetryableExceptions.Any(t => t.IsInstanceOfType(exception));

    /// <summary>The delay after the failed attempt number <paramref name="failedAttempt"/> (1-based) of the current budget.</summary>
    /// <param name="failedAttempt">1 for the first attempt.</param>
    /// <param name="random">A value in [0, 1), for example <see cref="Random.NextDouble"/>.</param>
    internal TimeSpan GetDelay(int failedAttempt, double random)
    {
        var baseDelay = InitialDelay * Math.Pow(2, failedAttempt - 1);
        return baseDelay * (1 + Jitter * (2 * random - 1));
    }
}
