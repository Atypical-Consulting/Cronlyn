namespace Cronlyn.Engine;

/// <summary>
/// A failed attempt that may pass later, thrown by a result delivery: retried by the job's retry policy, at <see cref="RetryAt"/> instead of
/// the policy's delay when the target named a time (HTTP <c>Retry-After</c>). Unlike <see cref="JobThrottledException"/>, the attempt counts toward the retries.
/// </summary>
internal sealed class RetryAfterException(string message, DateTimeOffset? retryAt) : Exception(message)
{
    /// <summary>When the next attempt is due; null for the retry policy's delay.</summary>
    public DateTimeOffset? RetryAt { get; } = retryAt;
}
