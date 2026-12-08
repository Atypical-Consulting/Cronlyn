namespace Cronlyn;

/// <summary>How a failing job is retried. <see cref="Attempts"/> counts every attempt, the first included.</summary>
public sealed class RetryPolicy
{
    private RetryPolicy(int attempts, TimeSpan initialDelay, double jitter, IReadOnlyList<Type> doNotRetry, IReadOnlyList<TimeSpan>? delays = null)
    {
        Attempts = attempts;
        InitialDelay = initialDelay;
        Jitter = jitter;
        NonRetryableExceptions = doNotRetry;
        Delays = delays;
    }

    /// <summary>5 attempts, exponential from 2 seconds, 20% jitter, every exception retried.</summary>
    public static RetryPolicy Default { get; } = Exponential(5, TimeSpan.FromSeconds(2), 0.2);

    /// <summary>The maximum number of attempts, the first included, before the job is dead-lettered.</summary>
    public int Attempts { get; }

    /// <summary>The delay before the first retry; each next delay doubles, unless the policy follows a list of <see cref="Delays"/>.</summary>
    public TimeSpan InitialDelay { get; }

    /// <summary>Each delay varies randomly by up to this fraction either way (0.2 = ±20%); 0 for a list of <see cref="Delays"/>.</summary>
    public double Jitter { get; }

    /// <summary>The delays of a policy made by <see cref="Intervals"/>, the last one repeating; <see langword="null"/> for an exponential policy.</summary>
    public IReadOnlyList<TimeSpan>? Delays { get; }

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

    /// <summary>Retries after each delay of the list in turn, the last one repeating, with no jitter.</summary>
    /// <param name="attempts">Every attempt, the first included; at least 1.</param>
    /// <param name="delays">The delay after the first failed attempt, then after the second, and so on; at least one, none negative.</param>
    public static RetryPolicy Intervals(int attempts, params TimeSpan[] delays)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(attempts, 1);
        ArgumentNullException.ThrowIfNull(delays);
        if (delays.Length == 0 || Array.Exists(delays, d => d < TimeSpan.Zero))
        {
            throw new ArgumentOutOfRangeException(nameof(delays), "A list of delays needs at least one delay, and none negative.");
        }

        return new RetryPolicy(attempts, delays[0], 0, [], Array.AsReadOnly([.. delays]));
    }

    /// <summary>An exception of this type (or a derived one) sends the job to <see cref="JobState.DeadLettered"/> at once.</summary>
    public RetryPolicy DoNotRetry<TException>() where TException : Exception
        => new(Attempts, InitialDelay, Jitter, [.. NonRetryableExceptions, typeof(TException)], Delays);

    /// <summary>The same attempts and delays, every exception retried.</summary>
    internal RetryPolicy WithoutDoNotRetry() => new(Attempts, InitialDelay, Jitter, [], Delays);

    internal bool ShouldRetry(Exception exception) => !NonRetryableExceptions.Any(t => t.IsInstanceOfType(exception));

    /// <summary>The delay after the failed attempt number <paramref name="failedAttempt"/> (1-based) of the current budget.</summary>
    /// <param name="failedAttempt">1 for the first attempt.</param>
    /// <param name="random">A value in [0, 1), for example <see cref="Random.NextDouble"/>.</param>
    internal TimeSpan GetDelay(int failedAttempt, double random)
    {
        if (Delays is { } delays)
        {
            return delays[Math.Clamp(failedAttempt, 1, delays.Count) - 1];
        }

        var baseDelay = InitialDelay * Math.Pow(2, failedAttempt - 1);
        return baseDelay * (1 + Jitter * (2 * random - 1));
    }
}
