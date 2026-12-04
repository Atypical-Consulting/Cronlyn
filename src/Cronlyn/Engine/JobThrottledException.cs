namespace Cronlyn.Engine;

/// <summary>
/// Thrown by a job (in practice <c>Cronlyn.AI</c>'s LLM jobs) when it was held back by a provider rate limit (HTTP 429) or a Cronlyn limit
/// such as a queue's daily cost limit. The attempt is recorded as <see cref="AttemptOutcome.Throttled"/>, does not count toward the retry
/// policy, and the job is scheduled again at <see cref="RetryAt"/>. Internal: visible to <c>Cronlyn.AI</c> only.
/// </summary>
internal sealed class JobThrottledException(DateTimeOffset retryAt, string message, Exception? innerException = null)
    : Exception(message, innerException)
{
    public DateTimeOffset RetryAt { get; } = retryAt;

    /// <summary>Why the job was held back, stored in the attempt's metadata (<see cref="RateLimiter.ThrottledKey"/>): <c>rate-limit</c>, <c>cost-limit</c>...</summary>
    public string Reason { get; init; } = "throttled";
}
