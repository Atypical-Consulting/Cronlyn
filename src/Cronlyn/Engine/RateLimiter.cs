using Cronlyn.Storage;

namespace Cronlyn.Engine;

/// <summary>
/// Fixed-window counters shared by all nodes, for every per-window limit: a job's <see cref="JobBuilderExtensions.RateLimit{T}"/>, the MCP server's changes
/// per caller and <c>Cronlyn.AI</c>'s tokens per minute. Windows are aligned on the UTC clock (a one-minute window starts at second 0).
/// Internal: visible to <c>Cronlyn.AI</c>, <c>Cronlyn.Mcp</c> and the dashboard.
/// </summary>
internal static class RateLimiter
{
    /// <summary>The attempt metadata key of a throttled attempt's reason (<see cref="JobThrottledException.Reason"/>).</summary>
    public const string ThrottledKey = "cronlyn.throttled";

    /// <summary>The reason of an attempt held back by its job's <see cref="JobBuilderExtensions.RateLimit{T}"/>.</summary>
    public const string RateLimitReason = "rate-limit";

    /// <summary>The reasons of throttled LLM attempts (<c>Cronlyn.AI</c>), named here so a diagnosis can read them.</summary>
    public const string CostLimitReason = "cost-limit", TokensPerMinuteReason = "tokens-per-minute", ProviderRateLimitReason = "provider-rate-limit", BatchReason = "batch";

    public static DateTimeOffset WindowStart(DateTimeOffset now, TimeSpan window) => new(now.UtcTicks - now.UtcTicks % window.Ticks, TimeSpan.Zero);

    /// <summary>The counter of one limit, one key and one window.</summary>
    public static string Counter(string limit, string key, DateTimeOffset windowStart) => $"cronlyn:rate:{limit}:{key}:{windowStart.UtcTicks}";

    /// <summary>The rate-limit key of a payload: the job's <c>RateLimitKey</c>, or <c>*</c> without one.</summary>
    public static string KeyOf(JobDefinition job, string? payload)
        => job.Options.RateLimitKeySelector is { } selector
            ? selector(payload is null || job.PayloadTypeInfo is null ? null : System.Text.Json.JsonSerializer.Deserialize(payload, job.PayloadTypeInfo))
            : "*";

    /// <summary>Adds <paramref name="amount"/> to a window's counter (0 reads it) and returns its new value.</summary>
    public static Task<long> AddAsync(IJobStorage storage, string counter, long amount, DateTimeOffset windowStart, TimeSpan window, CancellationToken cancellationToken = default)
        => storage.IncrementCounterAsync(counter, amount, windowStart + window + window, cancellationToken);

    /// <summary>
    /// Takes one unit of the window, in one atomic increment: when the counter goes over <paramref name="limit"/>, the unit is given back and
    /// the caller is throttled until the window ends. So at most <paramref name="limit"/> units per window, across all nodes.
    /// </summary>
    public static async Task TakeAsync(IJobStorage storage, string counter, int limit, DateTimeOffset windowStart, TimeSpan window, string message, CancellationToken cancellationToken = default)
    {
        if (await AddAsync(storage, counter, 1, windowStart, window, cancellationToken) <= limit)
        {
            return;
        }

        await AddAsync(storage, counter, -1, windowStart, window, CancellationToken.None);
        throw new JobThrottledException(windowStart + window, message) { Reason = RateLimitReason };
    }

    /// <summary>The counter of a job's <see cref="JobBuilderExtensions.RateLimit{T}"/> for this payload's key, in the window of <paramref name="now"/>.</summary>
    public static (string Counter, DateTimeOffset WindowStart, string Key) OfJob(JobDefinition job, (int Executions, TimeSpan Per) limit, string? payload, DateTimeOffset now)
    {
        var key = KeyOf(job, payload);
        var start = WindowStart(now, limit.Per);
        return (Counter($"job:{job.Name}", key, start), start, key);
    }
}
